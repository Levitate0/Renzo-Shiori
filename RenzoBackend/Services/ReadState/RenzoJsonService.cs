using RenzoBackend.Models;
using RenzoBackend.Services.Settings;
using RenzoBackend.Utils;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RenzoBackend.Services.ReadState;

/// <summary>
/// Singleton service providing atomic read-modify-write access to renzo.json files.
/// Uses a per-file KeyedAsyncLock to ensure that concurrent reads and writes from
/// different services (SeriesStateService, ReadStateService) do not interleave,
/// preventing the classic "lost update" race condition.
///
/// The modifyFunc receives the current on-disk snapshot (null if file doesn't exist)
/// and returns the new snapshot to persist. The entire read → modify → write cycle
/// is serialized per file path.
/// </summary>
public class RenzoJsonService
{
    private static readonly KeyedAsyncLock Lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SettingsService _settingsService;
    private readonly ILogger<RenzoJsonService> _logger;

    public RenzoJsonService(SettingsService settingsService, ILogger<RenzoJsonService> logger)
    {
        _settingsService = settingsService;
        _logger = logger;
    }

    /// <summary>
    /// Atomically reads, modifies, and writes renzo.json for the given series folder.
    /// Accepts either an absolute folder path or a partial storage path (e.g. "Manhwa/Series_Name").
    /// The modifyFunc is called under a per-file exclusive lock and receives the current
    /// snapshot (null if file doesn't exist or is unreadable).
    /// </summary>
    public async Task ModifyAsync(
        string seriesFolderOrStoragePath,
        Func<ImportSeriesSnapshot?, ImportSeriesSnapshot> modifyFunc,
        CancellationToken token = default)
    {
        string renzoJsonPath = ResolveRenzoJsonPath(seriesFolderOrStoragePath) ?? throw OutsideLibrary(seriesFolderOrStoragePath);
        string seriesFolder = System.IO.Path.GetDirectoryName(renzoJsonPath)!;

        using (await Lock.LockAsync(renzoJsonPath, token).ConfigureAwait(false))
        {
            // Read current state from disk
            ImportSeriesSnapshot? existingSnapshot = null;
            if (File.Exists(renzoJsonPath))
            {
                try
                {
                    string jsonContent = await File.ReadAllTextAsync(renzoJsonPath, token).ConfigureAwait(false);
                    existingSnapshot = JsonSerializer.Deserialize<ImportSeriesSnapshot>(jsonContent);
                }
                catch (JsonException ex)
                {
                    SetAside(renzoJsonPath, ex);
                }
                catch (Exception ex)
                {
                    // Previously this warned and carried on, which handed the caller
                    // a null snapshot — indistinguishable from "no file yet". Callers
                    // treat null as "nothing to preserve" and write a fresh snapshot,
                    // so an unreadable file was silently REPLACED and every user's
                    // read state in it destroyed. Refusing the write keeps the file
                    // intact and recoverable; the cost is that this one update is
                    // lost, which is the cheaper of the two.
                    throw new IOException(
                        $"renzo.json at {renzoJsonPath} exists but could not be read; refusing to overwrite it.", ex);
                }
            }

            // Apply the modification
            ImportSeriesSnapshot newSnapshot = modifyFunc(existingSnapshot);

            // Write atomically (temp file then rename)
            token.ThrowIfCancellationRequested();
            WriteAtomicallySync(seriesFolder, renzoJsonPath, newSnapshot);
        }
    }

    /// <summary>
    /// Synchronous version of ModifyAsync for callers in sync contexts (e.g. OPDS request path).
    /// </summary>
    public void Modify(
        string seriesStoragePath,
        Func<ImportSeriesSnapshot?, ImportSeriesSnapshot> modifyFunc)
    {
        string renzoJsonPath = ResolveRenzoJsonPath(seriesStoragePath) ?? throw OutsideLibrary(seriesStoragePath);
        string seriesFolder = System.IO.Path.GetDirectoryName(renzoJsonPath)!;

        using (Lock.LockAsync(renzoJsonPath).GetAwaiter().GetResult())
        {
            // Read current state from disk
            ImportSeriesSnapshot? existingSnapshot = null;
            if (File.Exists(renzoJsonPath))
            {
                try
                {
                    string jsonContent = File.ReadAllText(renzoJsonPath);
                    existingSnapshot = JsonSerializer.Deserialize<ImportSeriesSnapshot>(jsonContent);
                }
                catch (JsonException ex)
                {
                    SetAside(renzoJsonPath, ex);
                }
                catch (Exception ex)
                {
                    // See ModifyAsync — an unreadable file must never be replaced
                    // with a snapshot built as though it had never existed.
                    throw new IOException(
                        $"renzo.json at {renzoJsonPath} exists but could not be read; refusing to overwrite it.", ex);
                }
            }

            // Apply the modification
            ImportSeriesSnapshot newSnapshot = modifyFunc(existingSnapshot);

            // Write atomically (temp file then rename)
            WriteAtomicallySync(seriesFolder, renzoJsonPath, newSnapshot);
        }
    }

    /// <summary>Is the series' folder there to keep a renzo.json in (storage mounted, folder not moved away)?</summary>
    public bool SeriesFolderExists(string seriesFolderOrStoragePath) =>
        ResolveRenzoJsonPath(seriesFolderOrStoragePath) is { } p && Directory.Exists(System.IO.Path.GetDirectoryName(p));

    /// <summary>
    /// <see cref="SeriesFolderExists"/>, but a series with nothing downloaded yet has
    /// no folder, and its read state would be refused for good. So the folder is
    /// created when the library itself is clearly there: a storage path inside the
    /// configured library, whose root already holds something. An unmounted library
    /// (an empty mount point, or no root at all) still refuses, as before.
    /// </summary>
    public bool EnsureSeriesFolder(string storagePath)
    {
        if (SeriesFolderExists(storagePath))
            return true;
        if (System.IO.Path.IsPathRooted(storagePath))
            return false;
        string? folder = CreateInMountedLibrary(_settingsService.DirectSettings?.StorageFolder, storagePath);
        if (folder == null)
            return false;
        _logger.LogInformation("Created {Folder} to keep read state for a series with nothing downloaded yet.", folder);
        return true;
    }

    /// <summary>Creates root/storagePath when it stays inside root and root holds something; else null.</summary>
    internal static string? CreateInMountedLibrary(string? root, string storagePath)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(storagePath) || System.IO.Path.IsPathRooted(storagePath))
            return null;
        string? folder = Extensions.PathSafety.ContainedPath(root, storagePath);
        try
        {
            if (folder == null || !Directory.Exists(root) || !Directory.EnumerateFileSystemEntries(root).Any())
                return null;
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Loads renzo.json for a series folder WITHOUT locking.
    /// For read-only use (cache warmup, etc.). For read-modify-write, use ModifyAsync/Modify.
    /// Accepts either an absolute folder path or a partial storage path.
    /// </summary>
    public async Task<ImportSeriesSnapshot?> LoadAsync(string seriesFolderOrStoragePath, CancellationToken token = default)
    {
        string? renzoJsonPath = ResolveRenzoJsonPath(seriesFolderOrStoragePath);
        if (renzoJsonPath == null || !File.Exists(renzoJsonPath))
            return null;

        try
        {
            string jsonContent = await File.ReadAllTextAsync(renzoJsonPath, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ImportSeriesSnapshot>(jsonContent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error parsing renzo.json at {Path}", renzoJsonPath);
            return null;
        }
    }

    /// <summary>
    /// Synchronous read-only load. For use in sync contexts.
    /// </summary>
    public ImportSeriesSnapshot? Load(string seriesStoragePath)
    {
        string? renzoJsonPath = ResolveRenzoJsonPath(seriesStoragePath);
        if (renzoJsonPath == null || !File.Exists(renzoJsonPath))
            return null;

        try
        {
            string jsonContent = File.ReadAllText(renzoJsonPath);
            return JsonSerializer.Deserialize<ImportSeriesSnapshot>(jsonContent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error parsing renzo.json at {Path}", renzoJsonPath);
            return null;
        }
    }

    /// <summary>
    /// Returns the full path to renzo.json for a given series folder or storage path.
    /// If the input is an absolute path (contains drive letter or starts with / or \),
    /// it's used as-is. Otherwise it's resolved relative to the configured storage folder,
    /// and null when that relative path would leave the library: a stored StoragePath
    /// is only as safe as the add that wrote it, and this path is written to.
    /// </summary>
    private static IOException OutsideLibrary(string path) =>
        new($"Series folder '{path}' is outside the library; refusing to write renzo.json there.");

    private string? ResolveRenzoJsonPath(string seriesFolderOrStoragePath)
    {
        // If it's already an absolute path, use it directly
        if (System.IO.Path.IsPathRooted(seriesFolderOrStoragePath))
        {
            return System.IO.Path.Combine(seriesFolderOrStoragePath, "renzo.json");
        }

        // Otherwise treat as a partial storage path relative to configured StorageFolder
        var settings = _settingsService.DirectSettings;
        string? fullPath = settings != null && !string.IsNullOrWhiteSpace(settings.StorageFolder)
            ? Extensions.PathSafety.ContainedPath(settings.StorageFolder, seriesFolderOrStoragePath)
            : Extensions.PathSafety.IsSafeRelativePath(seriesFolderOrStoragePath) ? seriesFolderOrStoragePath : null;
        if (string.IsNullOrEmpty(fullPath))
            return null;

        // Handle kaizoku.json → renzo.json migration
        string renzoPath = System.IO.Path.Combine(fullPath, "renzo.json");
        string oldPath = System.IO.Path.Combine(fullPath, "kaizoku.json");
        if (File.Exists(oldPath) && !File.Exists(renzoPath))
        {
            try
            {
                File.Move(oldPath, renzoPath);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to rename {OldPath} to {NewPath}", oldPath, renzoPath);
            }
        }

        return renzoPath;
    }

    /// <summary>
    /// A file that reads fine but does not parse (truncated, garbled) would refuse every
    /// later write forever. Keep it beside the original for hand recovery and let the
    /// caller start fresh. A failed READ (I/O, mount gone) still refuses, as above.
    /// </summary>
    private void SetAside(string renzoJsonPath, JsonException ex)
    {
        string aside = $"{renzoJsonPath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
        File.Move(renzoJsonPath, aside); // throws (so the write is refused) if it cannot be kept
        _logger.LogError(ex, "renzo.json at {Path} is not valid JSON; kept it as {Aside} and starting a new one", renzoJsonPath, aside);
    }

    // Flushed to disk before the rename, so a crash cannot leave a renamed but empty file.
    private static void WriteDurably(string tempPath, string jsonContent)
    {
        using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using (var w = new StreamWriter(fs, leaveOpen: true)) w.Write(jsonContent);
        fs.Flush(flushToDisk: true);
    }

    private static void WriteAtomicallySync(string seriesFolder, string renzoJsonPath, ImportSeriesSnapshot snapshot)
    {
        if (!Directory.Exists(seriesFolder))
            Directory.CreateDirectory(seriesFolder);

        string tempPath = renzoJsonPath + ".tmp";
        string jsonContent = JsonSerializer.Serialize(snapshot, JsonOptions);
        WriteDurably(tempPath, jsonContent);
        File.Move(tempPath, renzoJsonPath, overwrite: true);
    }
}