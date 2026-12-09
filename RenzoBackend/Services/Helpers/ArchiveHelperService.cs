using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Import.KavitaParser;
using RenzoBackend.Services.Jobs.Report;
using RenzoBackend.Services.Settings;
using RenzoBackend.Services.Series;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using SharpCompress.Writers;
using SharpCompress.Writers.Zip;
using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Serialization;
using static System.Net.Mime.MediaTypeNames;
using RenzoBackend.Models.Enums;
using RenzoBackend.Models.Dto;
using RenzoBackend.Services.Images;
using RenzoBackend.Services.Opds;

namespace RenzoBackend.Services.Helpers
{
    public class ArchiveHelperService
    {
        private readonly AppDbContext _db;
        private readonly ILogger<ArchiveHelperService> _logger;
        private readonly SettingsService _settings;
        private readonly ThumbCacheService _thumbs;
        private readonly HashCacheService _hashCache;
        private readonly Series.SeriesStateService _stateService;
        public ArchiveHelperService(AppDbContext db, ILogger<ArchiveHelperService> logger, ThumbCacheService thumbs, SettingsService settings,
            HashCacheService hashCache,
            Series.SeriesStateService stateService)
        {
            _db = db;
            _logger = logger;
            _settings = settings;
            _thumbs = thumbs;
            _hashCache = hashCache;
            _stateService = stateService;
        }
        public async Task WriteComicThumbnailAsync(Models.Database.SeriesEntity series, CancellationToken token = default)
        {
            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(series.ThumbnailUrl) || series.ThumbnailUrl.Contains("unknown"))
                return;
            string? key = await _thumbs.AddUrlAsync(series.ThumbnailUrl, null, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(key)) 
                return;
            var cache = await _thumbs.GetEtagAsync(key, token).ConfigureAwait(false);
            if (cache == null)
                return;
            Stream? coverStream = await _thumbs.GetStreamAsync(cache, token).ConfigureAwait(false);
            if (coverStream == null)
                return;
            if (coverStream.Length == 0)
                return;
            // Contained: the folder comes from a stored StoragePath.
            string? folder = settings.ResolveSeriesAbsolutePath(series.StoragePath);
            if (folder == null)
                return;
            await coverStream.WriteCoverJpegAsync(folder, 85, token);
        }


        public async Task UpdateTitleAndAddComicInfoAsync(Models.Database.SeriesEntity series, bool onlyDownloadByRenzo = true, CancellationToken token = default)
        {
            SettingsDto settings = await _settings.GetSettingsAsync(token);
            foreach (var sp2 in series.Sources)
            {
                var sp = await _db.SeriesProviders
                    .FirstOrDefaultAsync(s => s.Id == sp2.Id, token).ConfigureAwait(false);
                if (sp?.Chapters == null)
                    continue;
                foreach (var chap in sp.Chapters)
                {
                    if (string.IsNullOrEmpty(chap.Filename))
                        continue;
                    // Contained: a stored StoragePath or Filename must never point outside the series folder.
                    string? archivePath = settings.ResolveChapterFilePath(series.StoragePath, chap.Filename);
                    if (archivePath == null || !File.Exists(archivePath))
                        continue;
                    // Now check if the filename should be changed
                    string prefix = $"[{sp.Provider}][{sp.Language}]";
                    string safeName = MakeFileNameSafe(sp.Provider, sp.Scanlator, sp.Title, sp.Language, chap.Number, chap.Name, sp.ChapterCount);
                    string extension = Path.GetExtension(chap.Filename) ?? ".cbz";
                    string newFileName = safeName + extension;
                    if (!chap.Filename.StartsWith(prefix))
                    {
                        //Not ours or renamed by us
                        continue;
                    }
                    if (!onlyDownloadByRenzo)
                        extension = ".cbz"; // Force .cbz, we don't write other formats.
                    if (!string.Equals(newFileName, chap.Filename, StringComparison.OrdinalIgnoreCase))
                    {
                        string? oldFullPath = settings.ResolveChapterFilePath(series.StoragePath, chap.Filename);
                        string? newFullPath = settings.ResolveChapterFilePath(series.StoragePath, newFileName);
                        if (oldFullPath == null || newFullPath == null)
                            continue;
                        try
                        {
                            // Clean up hash cache before renaming, since hashes are keyed by filename
                            if (!string.IsNullOrEmpty(chap.Filename))
                            {
                                _hashCache.DeleteChapterHash(series.StoragePath, chap.Filename);
                            }

                            //SharpCompress do not care if we call a rar a zip, so no issues to rename it first.
                            File.Move(oldFullPath, newFullPath);
                            chap.Filename = newFileName;
                            _db.Touch(sp, a => a.Chapters);
                            await _db.SaveChangesAsync(token).ConfigureAwait(false);
                            _logger.LogInformation("Renamed archive from {oldFullPath} to {newFullPath} and updated chapters filename.", oldFullPath, newFullPath);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to rename archive from {oldFullPath} to {newFullPath}", oldFullPath, newFullPath);
                        }

                        archivePath = newFullPath;
                    }

                    if (onlyDownloadByRenzo)
                    {
                        if (!chap.Filename.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    var fileNames = GetArchiveFileNames(archivePath);
                    var comicInfoName = fileNames.FirstOrDefault(f =>
                        f.Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase));
                    var imageFiles = fileNames.Where(f => ArchiveIsImage(f)).ToList();
                    if (imageFiles.Count == 0)
                        continue;
                    if (onlyDownloadByRenzo)
                    {
                        // Must contain ComicInfo.xml (case-insensitive)
                        if (comicInfoName == null)
                            continue;
                        // All image files must start with [Provider][Language]
                        if (!imageFiles.All(f =>
                                Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                            continue;
                    }
                    // All criteria matched, generate new ComicInfo.xml
                    ComicInfo newComicInfo = CreateComicInfo(series, sp, chap, imageFiles.Count);
                    if (comicInfoName != null)
                    {
                        ComicInfo? oldComicInfo = ArchiveHelperService.GetArchiveFile(archivePath, comicInfoName)
                            ?.ToComicInfo();
                        if (oldComicInfo != null)
                        {
                            if (oldComicInfo.Notes != null && oldComicInfo.Notes.Contains("Renzo"))
                            {
                                if (oldComicInfo.Series == newComicInfo.Series && oldComicInfo.LocalizedSeries == newComicInfo.LocalizedSeries)
                                {
                                    //Already fixed.
                                    continue;
                                }
                            }
                        }
                    }
                    // Replace ComicInfo.xml in archive
                    try
                    {
                        _logger.LogInformation("Updating ComicInfo.xml in {archivePath}", archivePath);
                        UpdateOrAddArchiveFile(archivePath, comicInfoName, newComicInfo.ToStream());
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to update ComicInfo.xml in {archivePath}", archivePath);
                    }
                }
            }

            string path = settings.ResolveSeriesAbsolutePath(series.StoragePath) ?? "(outside the library)";
            _logger.LogInformation("Writing Cover.jpg in {archivePath}", path);
            await WriteComicThumbnailAsync(series, token).ConfigureAwait(false);

            // Sync renzo.json after archive rename or ComicInfo.xml update
            await _stateService.SyncToRenzoJsonAsync(series.Id, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Recursively processes all series and chapters, and fixes ComicInfo.xml in .cbz archives that match criteria.
        /// </summary>
        public async Task UpdateAllTitlesAndAddComicInfoAsync(ProgressReporter reporter, bool onlyDownloadByRenzo = true, CancellationToken token = default)
        {
            _logger.LogInformation("Starting bulk update of all series titles and ComicInfo.xml...");
            reporter.Report(ProgressStatus.Started,0, "Updating all Series...");
            var allSeries = await _db.Series.Include(s => s.Sources).AsNoTracking().ToListAsync(token);
            float step = 100 / (float)allSeries.Count;
            float acum = 0;
            foreach (var series in allSeries)
            {
                reporter.Report(ProgressStatus.InProgress, (decimal)acum, $"Updating {series.Title}...");
                // Under the series lock, as every other chapter-list writer is: a
                // download finishing mid-rename lost its row (review finding 34).
                // The tracker is cleared so the chapter list is read fresh inside it.
                using (await Downloads.DownloadCommandService.SeriesLock.LockAsync(series.Id.ToString(), token).ConfigureAwait(false))
                {
                    _db.ChangeTracker.Clear();
                    await UpdateTitleAndAddComicInfoAsync(series, onlyDownloadByRenzo, token).ConfigureAwait(false);
                }
                acum += step;
            }
            _logger.LogInformation("Completed bulk update of all series titles and ComicInfo.xml.");
            reporter.Report(ProgressStatus.Completed, (decimal)acum, $"Update Complete.");
        }

        /// <summary>
        /// Gets a list of file names from an archive without knowing the archive type
        /// </summary>
        /// <param name="archivePath">Path to the archive file</param>
        /// <returns>List of file names in the archive, or empty list if archive is not supported</returns>
        public static List<string> GetArchiveFileNames(string archivePath) => GetArchiveFileNames(archivePath, out _);

        /// <summary>
        /// As above; <paramref name="unreadable"/> says the file could not be READ
        /// (an I/O or permission error), as opposed to read and found not to be
        /// an archive. Every failure used to come back as "not an archive", and
        /// Cleanup deletes those (review finding 91).
        /// </summary>
        public static List<string> GetArchiveFileNames(string archivePath, out bool unreadable)
        {
            unreadable = false;
            var fileNames = new List<string>();

            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
            {
                return fileNames;
            }

            try
            {
                // Try to open with IArchive first (supports most formats)
                using var stream = File.OpenRead(archivePath);
                using var archive = ArchiveFactory.OpenArchive(stream);

                foreach (var entry in archive.Entries)
                {
                    if (entry.Key == null)
                        continue;
                    if (!entry.IsDirectory)
                    {
                        fileNames.Add(entry.Key);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                unreadable = true;
                return new List<string>();
            }
            catch
            {
                // If ArchiveFactory fails, try with IReader (supports formats like TAR)
                try
                {
                    using var stream = File.OpenRead(archivePath);
                    using var reader = ReaderFactory.OpenReader(stream);

                    while (reader.MoveToNextEntry())
                    {
                        if (reader.Entry.Key == null)
                            continue;
                        if (!reader.Entry.IsDirectory)
                        {
                            fileNames.Add(reader.Entry.Key);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    unreadable = true;
                    return new List<string>();
                }
                catch
                {
                    // If both methods fail, return empty list
                    return new List<string>();
                }
            }

            return fileNames;
        }


        public static Stream? GetArchiveFile(string archivePath, string file)
        {
            try
            {
                // Try to open with IArchive first (supports most formats)
                using var stream = File.OpenRead(archivePath);
                using var archive = ArchiveFactory.OpenArchive(stream);

                foreach (var entry in archive.Entries)
                {
                    if (!entry.IsDirectory)
                    {
                        if (entry.Key == file)
                        {
                            MemoryStream ms = new MemoryStream();
                            entry.WriteTo(ms);
                            ms.Position = 0;
                            return ms;
                        }
                    }
                }

                return null;
            }
            catch
            {
                // If ArchiveFactory fails, try with IReader (supports formats like TAR)
                try
                {
                    using var stream = File.OpenRead(archivePath);
                    using var reader = ReaderFactory.OpenReader(stream);

                    while (reader.MoveToNextEntry())
                    {
                        if (!reader.Entry.IsDirectory)
                        {
                            if (reader.Entry.Key == file)
                            {
                                MemoryStream ms = new MemoryStream();
                                reader.WriteEntryTo(ms);
                                ms.Position = 0;
                                return ms;
                            }
                        }
                    }
                }
                catch
                {
                    // If both methods fail, return empty list
                    
                }
            }

            return null;

        }
        public static ArchiveResult CheckArchive(string archivePath)
        {
            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
                return ArchiveResult.NotFound;
            var fileNames = GetArchiveFileNames(archivePath, out bool unreadable);
            if (unreadable)
                return ArchiveResult.Unreadable;
            if (fileNames.Count == 0)
                return ArchiveResult.NotAnArchive;
            if (ArchiveItContainsImages(fileNames))
                return ArchiveResult.Fine;
            return ArchiveResult.NoImages;
        }

        private static readonly string[] imageExtensions = new[]
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp", ".tiff", ".jxl", ".jp2", ".heic",".heif"
        };
        public static bool ArchiveItContainsImages(List<string> fileNames)
        {
            return fileNames.Any(f =>
                !string.IsNullOrEmpty(f) &&
                imageExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            );
        }

        public static bool ArchiveIsImage(string filename)
        {
            return imageExtensions.Any(ext => filename.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Gets a list of image file names from an archive, ordered by natural sort
        /// </summary>
        /// <param name="archivePath">Path to the archive file</param>
        /// <returns>Ordered list of image file names, or empty list if archive is not found or has no images</returns>
        public static List<string> GetImageFiles(string archivePath)
        {
            var fileNames = GetArchiveFileNames(archivePath);
            return fileNames
                .Where(f => ArchiveIsImage(f))
                .OrderBy(f => f, new NaturalSortComparer())
                .ToList();
        }

        public static bool IsTitleChap(string str)
        {
            str = str.ToLowerInvariant();
            if (str.Contains("chapter") || str.Contains("chap") || str.Contains("ch."))
                return true;
            return false;
        }

        public static string MakeFileNameSafe(string provider, string? scanlator, string title, string language, decimal? chapter, string? chapterTitle = null, decimal? maxchap = null, int? page = null, int? maxpage = null)
        {
            provider = provider.Replace("-", "_");
            if (scanlator != null && provider != scanlator)
                provider += "-" + scanlator;
            provider = provider.Replace("[", "(").Replace("]", ")");

            string pageStr = "";
            string chapterStr = chapter.HasValue ? chapter.Value.FormatDecimal() : "";
            if (chapter.HasValue && maxchap.HasValue)
            {
                int length = ((int)maxchap.Value).ToString().Length;
                chapterStr = chapterStr.PadLeft(length, '0');
            }
            string lan = !string.IsNullOrEmpty(language) ? "[" + language.ToLowerInvariant() + "]" : "";
            string chapTit = !string.IsNullOrEmpty(chapterTitle) ? " (" + chapterTitle.Trim().Replace('(', '[').Replace(")", "]") + ")" : "";
            if (IsTitleChap(chapTit))
                chapTit = "";
            if (page.HasValue && maxpage.HasValue)
            {
                int length = maxpage.Value.ToString().Length;
                pageStr = " " + page.Value.ToString().PadLeft(length, '0');
            }
            title = title.Replace("(", "").Replace(")", "");
            string Build(string t, string ct) => Regex.Replace($"[{provider}]{lan} {t}{ct} {chapterStr}{pageStr}".ReplaceInvalidFilenameAndPathCharacters(), @"\s+", " ").Trim();
            string safeName = Build(title, chapTit);
            // One name is capped at 255 bytes and the extension still goes on, so a name
            // that can't fit is shortened: the series title first (down to MinTitleBytes),
            // then the chapter title. Names that already fit are left alone, so existing
            // files keep matching.
            // Invalid characters become 2-byte look-alikes (":" -> "։"), so the cut is
            // checked against the built name and repeated until it fits.
            int titleBytes = Encoding.UTF8.GetByteCount(title);
            int chapBytes = chapTit.Length > 0 ? Encoding.UTF8.GetByteCount(chapTit[2..^1]) : 0;
            for (int over = Encoding.UTF8.GetByteCount(safeName) - MaxStemBytes; over > 0; over = Encoding.UTF8.GetByteCount(safeName) - MaxStemBytes)
            {
                if (titleBytes > MinTitleBytes)
                    titleBytes = Math.Max(MinTitleBytes, titleBytes - over);
                else if (chapBytes > 0)
                    chapBytes = Math.Max(0, chapBytes - over);
                else
                    break; // only a huge source/scanlator tag is left; never cut the chapter number
                string ct = chapBytes > 0 ? " (" + chapTit[2..^1].CutToBytes(chapBytes) + ")" : "";
                safeName = Build(title.CutToBytes(titleBytes), ct == " ()" ? "" : ct);
            }
            return safeName;
        }

        /// <summary>Longest name before the extension: 255 bytes less room for ".cbz"/".jpeg".</summary>
        internal const int MaxStemBytes = 250;

        /// <summary>How much of the series title a shortened name keeps before the chapter title is cut.</summary>
        private const int MinTitleBytes = 60;

        public static ComicInfo CreateComicInfo(Models.Database.SeriesEntity s, SeriesProviderEntity sp, Chapter chap, int cnt)
        {
            List<string> ratings = Enum.GetNames<AgeRating>().ToList();
            ComicInfo info = new ComicInfo();
            if (sp.ChapterCount.HasValue)
                info.Count = (int)sp.ChapterCount.Value;
            string chapName = chap.Name?.Trim() ?? "";
            if (string.IsNullOrEmpty(chapName))
                chapName = "Chapter " + chap.Number?.FormatDecimal() ?? "";
            info.Title = chapName;
            info.Format = "Web";
            if (s.Genre.Count > 0)
            {
                info.Tags = string.Join(",", s.Genre);
                string? rating = s.Genre.FirstOrDefault(t => ratings.Contains(t, StringComparer.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(rating))
                {
                    info.AgeRating = rating;
                }
            }
            info.LanguageISO = sp.Language.ToLowerInvariant();
            info.Number = chap.Number?.FormatDecimal() ?? "";
            info.PageCount = cnt;
            info.Series = sp.Title.Trim();
            info.LocalizedSeries = s.Title.Trim();
            info.Web = chap.Url!;
            info.Writer = sp.Author?.Trim() ?? s.Author?.Trim() ?? "";
            info.Publisher = sp.Provider;
            info.Translator = sp.Scanlator ?? "";
            info.CoverArtist = sp.Artist?.Trim() ?? s.Artist ?? "";
            if (chap.ProviderUploadDate.HasValue)
            {
                info.Day = chap.ProviderUploadDate.Value.Day;
                info.Month = chap.ProviderUploadDate.Value.Month;
                info.Year = chap.ProviderUploadDate.Value.Year;
            }

            string type = s.Type?.Trim().ToLowerInvariant() ?? "";
            if (type == "manga" || s.Genre.Contains("manga", StringComparer.InvariantCultureIgnoreCase))
            {
                info.Manga = "YesAndRightToLeft";
            }
            info.Notes = "Created by Renzo Shiori";
            return info;
        }

        public static ComicInfo CreateComicInfo(ChapterDownload chDownload, int cnt)
        {
            List<string> ratings = Enum.GetNames<AgeRating>().ToList();
            ComicInfo info = new ComicInfo();
            if (chDownload.ChapterCount.HasValue)
                info.Count = (int)chDownload.ChapterCount.Value;
            string chapName = chDownload.ChapterName?.Trim() ?? "";
            if (string.IsNullOrEmpty(chapName))
                chapName = "Chapter " + chDownload.Chapter.ParsedNumber.FormatDecimal() ?? "";
            info.Title = chapName;
            info.Format = "Web";
            if (chDownload.Tags.Count > 0)
            {
                info.Tags = string.Join(",", chDownload.Tags);
                string? rating = chDownload.Tags.FirstOrDefault(t => ratings.Contains(t, StringComparer.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(rating))
                {
                    info.AgeRating = rating;
                }
            }
            info.LanguageISO = chDownload.Language.ToLowerInvariant();
            info.Number = chDownload.Chapter.ParsedNumber.FormatDecimal() ?? "";
            info.PageCount = cnt;
            info.Series = chDownload.Title.Trim();
            info.LocalizedSeries = chDownload.SeriesTitle.Trim();
            info.Web = chDownload.Chapter.RealUrl;
            info.Writer = chDownload.Author?.Trim() ?? "";
            info.Publisher = chDownload.ProviderName;
            info.Translator = chDownload.Scanlator ?? "";
            info.CoverArtist = chDownload.Artist?.Trim() ?? "";
            if (chDownload.ComicUploadDateUTC.HasValue)
            {
                info.Day = chDownload.ComicUploadDateUTC.Value.Day;
                info.Month = chDownload.ComicUploadDateUTC.Value.Month;
                info.Year = chDownload.ComicUploadDateUTC.Value.Year;
            }

            string type = chDownload.Type?.Trim().ToLowerInvariant() ?? "";
            if (type == "manga" || chDownload.Tags.Contains("manga", StringComparer.InvariantCultureIgnoreCase))
            {
                info.Manga = "YesAndRightToLeft";
            }
            info.Notes = "Created by Renzo Shiori";
            return info;
        }

        public static void UpdateOrAddArchiveFile(string archivePath, string? file, Stream contentStream)
        {
            if (string.IsNullOrEmpty(archivePath) || contentStream == null)
                throw new ArgumentException("Invalid arguments for UpdateOrAddArchiveFile");
            if (!File.Exists(archivePath))
                throw new FileNotFoundException($"Archive not found: {archivePath}");

            // The new archive is written beside the original and renamed over it:
            // a rename on the same filesystem is atomic, so an interrupted run
            // (container recreate, full disk) leaves the original whole. Copying
            // a /tmp file over it truncated the original first (finding 92).
            string tempArchivePath = Path.Combine(Path.GetDirectoryName(archivePath)!,
                "." + Path.GetFileName(archivePath) + "." + Guid.NewGuid().ToString("N")[..8] + ".rz-tmp");
            try
            {
                // Open the original archive
                using var originalStream = File.OpenRead(archivePath);
                using var archive = ArchiveFactory.OpenArchive(originalStream);
                // Create a new archive (zip for simplicity, can be extended for other formats)
                using (var tempStream = File.Open(tempArchivePath, FileMode.Create, FileAccess.ReadWrite))
                using (var zipWriter = WriterFactory.OpenWriter(tempStream, ArchiveType.Zip, new WriterOptions(CompressionType.None)))
                {
                    // Copy all entries except the one to be replaced
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Key==null)
                            continue;
                        if (entry.IsDirectory)
                            continue;
                        if (file != null)
                        {
                            if (entry.Key.Replace("\\", "/")
                                .Equals(file.Replace("\\", "/"), StringComparison.OrdinalIgnoreCase))
                                continue; // skip the file to be replaced
                        }

                        using var entryStream = entry.OpenEntryStream();
                        zipWriter.Write(entry.Key, entryStream, entry.LastModifiedTime);
                    }
                    // Add the new/updated file
                    if (contentStream.CanSeek)
                        contentStream.Position = 0;
                    ((ZipWriter)zipWriter).Write(file ?? "ComicInfo.xml", contentStream, new ZipWriterEntryOptions { CompressionType = CompressionType.Deflate, ModificationDateTime = DateTime.Now });
                }
                // Replace the original archive
                originalStream.Close();
                File.Move(tempArchivePath, archivePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempArchivePath))
                {
                    try { File.Delete(tempArchivePath); } catch { }
                }
            }
        }

        /// <summary>
        /// Recursively checks if a directory contains any archive files with minimal filesystem impact.
        /// Returns true as soon as the first archive file is found to minimize I/O operations.
        /// </summary>
        /// <param name="directoryPath">The directory path to check</param>
        /// <returns>True if any archive files are found, false otherwise</returns>
        public static bool ContainsArchiveFilesRecursive(string directoryPath)
        {
            if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
                return false;

            try
            {
                return ContainsArchiveFilesRecursiveInternal(directoryPath);
            }
            catch (UnauthorizedAccessException)
            {
                // Skip directories we don't have access to
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                // Directory was deleted during scanning
                return false;
            }
            catch (Exception)
            {
                // Handle any other filesystem exceptions gracefully
                return false;
            }
        }

        /// <summary>
        /// Internal recursive implementation that checks for archive files.
        /// Uses early return strategy to minimize filesystem access.
        /// </summary>
        /// <param name="directoryPath">The directory path to check</param>
        /// <returns>True if any archive files are found, false otherwise</returns>
        private static bool ContainsArchiveFilesRecursiveInternal(string directoryPath)
        {
            try
            {
                // First check files in current directory for archive extensions
                // Use enumerator pattern to avoid loading all files into memory
                foreach (var file in Directory.EnumerateFiles(directoryPath))
                {
                    if (IsArchiveFile(file))
                    {
                        return true; // Early return on first match
                    }
                }

                // Then check subdirectories recursively
                // Use enumerator pattern to avoid loading all directories into memory
                foreach (var subDirectory in Directory.EnumerateDirectories(directoryPath))
                {
                    
                    try
                    {
                        if (ContainsArchiveFilesRecursiveInternal(subDirectory))
                        {
                            return true; // Early return on first match in subdirectory
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip directories we don't have access to
                        continue;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // Directory was deleted during scanning
                        continue;
                    }
                }

                return false; // No archive files found in this directory tree
            }
            catch (UnauthorizedAccessException)
            {
                // Skip directories we don't have access to
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                // Directory was deleted during scanning
                return false;
            }
        }

        /// <summary>
        /// Checks if a file is an archive based on the ArchiveFileExtensions pattern.
        /// Uses the same extensions as defined in Parser.ArchiveFileExtensions.
        /// </summary>
        /// <param name="filePath">The file path to check</param>
        /// <returns>True if the file is an archive, false otherwise</returns>
        public static bool IsArchiveFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                return false;

            return Parser.IsArchive(filePath);
        }
    }
}
