using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Background;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Jobs;
using RenzoBackend.Services.Jobs.Models;
using RenzoBackend.Services.Jobs.Settings;
using RenzoBackend.Services.Providers;
using Microsoft.EntityFrameworkCore;
using Mihon.ExtensionsBridge.Core.Extensions;
using Mihon.ExtensionsBridge.Models;
using Mihon.ExtensionsBridge.Models.Abstractions;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;

namespace RenzoBackend.Services.Settings
{
    public class SettingsService
    {
        private readonly IConfiguration _config;
        private readonly AppDbContext _db;
        private readonly IServiceScopeFactory _prov;
        private readonly ILogger<SettingsService> _logger;

        private static SettingsDto? _settings;

        public SettingsService(IConfiguration config, IServiceScopeFactory prov, AppDbContext db, ILogger<SettingsService> logger)
        {
            _config = config;
            _db = db;
            _prov = prov;
            _logger = logger;
        }


        public SettingsDto? DirectSettings => _settings;

        public async Task<string[]> GetAvailableLanguagesAsync(CancellationToken token = default)
        {
            using (var scope = _prov.CreateScope())
            {
                MihonBridgeService bridgeManager = scope.ServiceProvider.GetRequiredService<MihonBridgeService>();
                var all = bridgeManager.ListOnlineRepositories();
                List<string> languages = all.SelectMany(a=>a.Extensions).SelectMany(a=>a.Sources).Select(a=>a.Language).Distinct()
                    .OrderBy(a => a).ToList();
                languages.Remove("all");
                return languages.ToArray();
            }
        }


        private static List<SettingEntity> Serialize(EditableSettingsDto editableSettings)
        {
            List<SettingEntity> serializedSettings = new List<SettingEntity>();
            List<PropertyInfo> props = typeof(EditableSettingsDto).GetProperties().ToList();
            foreach (PropertyInfo p in props)
            {
                SettingEntity setting = new SettingEntity
                {
                    Name = p.Name,

                };
                switch (p.PropertyType.Name.ToLowerInvariant())
                {
                    case "string":
                        setting.Value = p.GetValue(editableSettings)?.ToString() ?? string.Empty;
                        break;
                    case "string[]":
                        string[] array = (string[])p.GetValue(editableSettings)!;
                        setting.Value = string.Join('|', array);
                        break;
                    case "int32":
                        setting.Value = p.GetValue(editableSettings)?.ToString() ?? "0";
                        break;
                    case "float":
                        setting.Value = ((float)(p.GetValue(editableSettings) ?? 0f)).ToString(CultureInfo.InvariantCulture) ?? "0";
                        break;
                    case "double":
                        setting.Value = ((double)(p.GetValue(editableSettings) ?? 0d)).ToString(CultureInfo.InvariantCulture) ?? "0";
                        break;
                    case "decimal":
                        setting.Value = ((decimal)(p.GetValue(editableSettings) ?? 0m)).ToString(CultureInfo.InvariantCulture) ?? "0";
                        break;
                    case "boolean":
                        setting.Value = p.GetValue(editableSettings)?.ToString() ?? "false";
                        break;
                    case "timespan":
                        setting.Value = ((TimeSpan)(p.GetValue(editableSettings) ?? TimeSpan.Zero)).ToString();
                        break;
                    case "datetime":
                        setting.Value = ((DateTime)(p.GetValue(editableSettings) ?? new DateTime(0,1,1,4,0,0))).ToString("o"); // ISO 8601 format
                        break;
                    default:
                        if (p.PropertyType.IsEnum)
                            setting.Value = p.GetValue(editableSettings)?.ToString() ?? string.Empty;
                        break;
                }
                serializedSettings.Add(setting);
            }
            return serializedSettings;
        }

        private static (bool, EditableSettingsDto) Deserialize(List<SettingEntity> settings, EditableSettingsDto defaultValues)
        {
            bool needSave = false;
            List<PropertyInfo> props = typeof(EditableSettingsDto).GetProperties().ToList();
            EditableSettingsDto newEditableSettings = new EditableSettingsDto();
            foreach (PropertyInfo p in props)
            {
                string propType = p.PropertyType.Name.ToLowerInvariant();
                SettingEntity? setting = settings.FirstOrDefault(s => s.Name == p.Name);
                if (setting == null)
                {
                    string value;
                    switch (propType)
                    {
                        case "string[]":
                            string[] split = p.GetValue(defaultValues) as string[] ?? [];
                            value = string.Join('|', split);
                            break;
                        default:
                            // Use InvariantCulture for numeric types to avoid culture-specific decimal separators
                            object? defaultVal = p.GetValue(defaultValues);
                            value = defaultVal switch
                            {
                                double d => d.ToString(CultureInfo.InvariantCulture),
                                float f => f.ToString(CultureInfo.InvariantCulture),
                                decimal m => m.ToString(CultureInfo.InvariantCulture),
                                _ => defaultVal?.ToString() ?? string.Empty
                            };
                            break;
                    }

                    setting = new SettingEntity
                    {
                        Name = p.Name,
                        Value = value
                    };
                    needSave = true;
                }

                switch (propType)
                {
                    case "float":
                        if (float.TryParse(setting.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out float floatValue))
                            p.SetValue(newEditableSettings, floatValue);
                        else {
                            // Parse failed (e.g., corrupted value like "2,0" from culture bug).
                            // Fall back to the default from appsettings.json and mark for save.
                            p.SetValue(newEditableSettings, (float)(p.GetValue(defaultValues) ?? 0f));
                            needSave = true;
                        }
                        break;
                    case "double":
                        if (double.TryParse(setting.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double doubleValue))
                            p.SetValue(newEditableSettings, doubleValue);
                        else {
                            // Parse failed (e.g., corrupted value like "2,0" from culture bug).
                            // Fall back to the default from appsettings.json and mark for save.
                            p.SetValue(newEditableSettings, (double)(p.GetValue(defaultValues) ?? 0d));
                            needSave = true;
                        }
                        break;
                    case "decimal":
                        if (decimal.TryParse(setting.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal decimalValue))
                            p.SetValue(newEditableSettings, decimalValue);
                        else {
                            // Parse failed (e.g., corrupted value like "2,0" from culture bug).
                            // Fall back to the default from appsettings.json and mark for save.
                            p.SetValue(newEditableSettings, (decimal)(p.GetValue(defaultValues) ?? 0m));
                            needSave = true;
                        }
                        break;
                    case "string":
                        p.SetValue(newEditableSettings, setting.Value);
                        break;
                    case "string[]":
                        string[] split = setting.Value.Split('|');
                        p.SetValue(newEditableSettings, split);
                        break;
                    case "int32":
                        p.SetValue(newEditableSettings, int.TryParse(setting.Value, out int intValue) ? intValue : 0);
                        break;
                    case "boolean":
                        p.SetValue(newEditableSettings, bool.TryParse(setting.Value, out bool boolValue) ? boolValue : false);
                        break;
                    case "timespan":
                        p.SetValue(newEditableSettings, TimeSpan.TryParse(setting.Value, out TimeSpan timeSpanValue) ? timeSpanValue : TimeSpan.Zero);
                        break;
                    case "datetime":
                        p.SetValue(newEditableSettings, DateTime.TryParse(setting.Value, out DateTime dateTimeValue) ? dateTimeValue : DateTime.MinValue);
                        break;
                    default:
                        if (p.PropertyType.IsEnum)
                            p.SetValue(newEditableSettings, Enum.TryParse(p.PropertyType, setting.Value, out var enumValue) ? enumValue : p.GetValue(defaultValues));
                        break;
                }
            }
            return (needSave, newEditableSettings);
        }
        private static string JoinAndSortArray(string[] array)
        {
            return string.Join('|', array.OrderBy(a => a));
        }
        public void SetThreadSettings(EditableSettingsDto set)
        {
            using (var scope = _prov.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<JobsSettings>();
                settings.SetQueueSettings(JobQueues.Downloads, set.NumberOfSimultaneousDownloads, 20, set.NumberOfSimultaneousDownloadsPerProvider, set.ChapterDownloadFailRetryTime);
                // The Default queue runs scans, metadata and extension jobs, not
                // downloads — so it must not inherit the chapter-download retry
                // policy (288 x 30 min would retry a failing catalogue scan for
                // six days). It keeps the code default: 8 retries, 5 minutes apart.
                settings.SetQueueSettings(JobQueues.Default, 10, 8, 10);
            }
        }

        public async Task SetTimesSettingsAsync(EditableSettingsDto set, CancellationToken token = default)
        {
            using (var scope = _prov.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<JobsSettings>();
                var jobManagment = scope.ServiceProvider.GetRequiredService<JobManagementService>();
                settings.JobTimes[JobType.GetChapters] = set.PerTitleUpdateSchedule;
                settings.JobTimes[JobType.GetLatest] = set.PerSourceUpdateSchedule;
                settings.JobTimes[JobType.UpdateExtensions] = set.ExtensionsCheckForUpdateSchedule;
                await jobManagment.SetRecurringTimeAsync(JobType.GetChapters, set.PerTitleUpdateSchedule, token).ConfigureAwait(false);
                await jobManagment.SetRecurringTimeAsync(JobType.GetLatest, set.PerSourceUpdateSchedule, token).ConfigureAwait(false);
                await jobManagment.SetRecurringTimeAsync(JobType.UpdateExtensions, set.ExtensionsCheckForUpdateSchedule, token).ConfigureAwait(false);
                // Rolling library scan — clamp to the supported 3-12h window.
                TimeSpan scanEvery = TimeSpan.FromHours(Math.Clamp(set.LibraryScanIntervalHours, 3, 12));
                settings.JobTimes[JobType.LibraryScan] = scanEvery;
                await jobManagment.SetRecurringTimeAsync(JobType.LibraryScan, scanEvery, token).ConfigureAwait(false);
            }
        }

        public async Task SaveSettingsAsync(EditableSettingsDto set, bool force = false, CancellationToken token = default)
        {
            if (set.NumberOfSimultaneousDownloads != _settings?.NumberOfSimultaneousDownloads ||
                set.ChapterDownloadFailRetries != _settings?.ChapterDownloadFailRetries ||
                set.ChapterDownloadFailRetryTime != _settings?.ChapterDownloadFailRetryTime || 
                set.NumberOfSimultaneousDownloadsPerProvider != _settings?.NumberOfSimultaneousDownloadsPerProvider
                )
            {
                SetThreadSettings(set);
            }
            if (set.PerTitleUpdateSchedule != _settings?.PerTitleUpdateSchedule ||
                set.PerSourceUpdateSchedule != _settings?.PerSourceUpdateSchedule || set.ExtensionsCheckForUpdateSchedule!=_settings?.ExtensionsCheckForUpdateSchedule ||
                set.LibraryScanIntervalHours != _settings?.LibraryScanIntervalHours)
            {
                await SetTimesSettingsAsync(set, token).ConfigureAwait(false);
            }
            using (var scope = _prov.CreateScope())
            {
                MihonBridgeService bridgeManager = scope.ServiceProvider.GetRequiredService<MihonBridgeService>();
                var onlineRepos = bridgeManager.ListOnlineRepositories();
                List<string> repos = set.MihonRepositories.ToList();
                foreach (var t in onlineRepos)
                {
                    foreach (string s in repos.ToList())
                    {
                        if (s.Equals(t.Url, StringComparison.OrdinalIgnoreCase))
                        {
                            repos.Remove(s);
                            break;
                        }
                    }
                }
                foreach (string n in repos)
                {
                    // A single unreachable/invalid repo must not abort the whole
                    // settings save (which surfaced as "the repo change didn't persist").
                    try
                    {
                        TachiyomiRepository repo = await bridgeManager.AddOnlineRepositoryAsync(new TachiyomiRepository(n)).ConfigureAwait(false);
                        if (!n.Equals(repo.Url, StringComparison.OrdinalIgnoreCase))
                        {
                            List<string> existing = set.MihonRepositories.ToList();
                            existing.Remove(n);
                            existing.Add(repo.Url);
                            set.MihonRepositories = existing.ToArray();
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to add repository {Url}", n);
                    }
                }

                // Remove repositories the user deleted. The loop above only ADDS, so
                // without this a removed repo stayed registered in the bridge (which is
                // what the source/extension listing reads) and the change appeared not
                // to persist.
                // Compared on the stripped base, so re-pointing a repo at an explicit
                // index (".../repo" -> ".../repo/index.pb") reads as an edit rather than
                // "the old one is gone, delete it".
                var desired = new HashSet<string>(
                    set.MihonRepositories.Select(MiscExtensions.RepoFromUrl),
                    StringComparer.OrdinalIgnoreCase);
                // Guard: never mass-remove every repo from an unexpectedly-empty list
                // (a malformed save). Removing the last repo intentionally still works
                // by leaving at least the replacement in the submitted list.
                foreach (var stale in desired.Count > 0 ? onlineRepos : new List<TachiyomiRepository>())
                {
                    if (desired.Contains(MiscExtensions.RepoFromUrl(stale.Url)))
                        continue;
                    try
                    {
                        await bridgeManager.RemoveOnlineRespositoryAsync(stale).ConfigureAwait(false);
                        _logger.LogInformation("Removed repository {Url}", stale.Url);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to remove repository {Url}", stale.Url);
                    }
                }
                await bridgeManager.SetPreferencesAsync(new Preferences
                {
                    FlareSolverr = new FlareSolverrPreferences
                    {
                        Enabled = set.FlareSolverrEnabled,
                        Url = set.FlareSolverrUrl,
                        Timeout = (int)set.FlareSolverrTimeout.TotalSeconds,
                        SessionTtl = (int)set.FlareSolverrSessionTtl.TotalSeconds,
                        AsResponseFallback = set.FlareSolverrAsResponseFallback
                    },
                    SocksProxy = new SocksProxyPreferences
                    {
                        Enabled = set.SocksProxyEnabled,
                        Host = set.SocksProxyHost,
                        Port = set.SocksProxyPort,
                        Version = set.SocksProxyVersion,
                        Username = set.SocksProxyUsername,
                        Password = set.SocksProxyPassword
                    }
                }, token).ConfigureAwait(false);
            }
            List<SettingEntity> dbsettings = await _db.Settings.ToListAsync(token).ConfigureAwait(false);
            List<SettingEntity> newSettings = Serialize(set);
            bool needSave = false;
            foreach (SettingEntity setting in newSettings)
            {
                SettingEntity? dbsetting = dbsettings.FirstOrDefault(s => s.Name == setting.Name);
                if (dbsetting == null)
                {
                    _db.Settings.Add(setting);
                    needSave = true;
                }
                else if (dbsetting.Value != setting.Value)
                {
                    dbsetting.Value = setting.Value;
                    needSave = true;
                }
            }            
            if (needSave)
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
            _settings = GetFromEditableSettings(set);
            RuntimeSecuritySettings.Update(set);
            Downloads.PageMemoryBudget.Configure(set.DownloadMemoryBudgetMB);
            // Push the per-host download concurrency to the live OkHttp client so the
            // change takes effect without a restart. Clamped to 5–12 inside the bridge.
            using (var okhttpScope = _prov.CreateScope())
            {
                okhttpScope.ServiceProvider.GetRequiredService<IBridgeManager>()
                    .SetMaxRequestsPerHost(set.MaxRequestsPerHost);
            }
        }
        
        /// <summary>
        /// Saves a new order for the categorized-folder categories and nothing else, so a reorder
        /// made from the series page can't put back other settings a stale page still holds.
        /// <paramref name="order"/> must be exactly the categories already saved, in a new order.
        /// Returns false when it isn't: a category was added or removed elsewhere since the caller
        /// loaded the list.
        /// </summary>
        public async Task<bool> SaveCategoryOrderAsync(string[] order, CancellationToken token = default)
        {
            SettingsDto current = await GetSettingsAsync(token).ConfigureAwait(false);
            if (!IsReorderOf(order, current.Categories ?? []))
                return false;

            const string name = nameof(EditableSettingsDto.Categories);
            string value = string.Join('|', order);
            SettingEntity? row = await _db.Settings.FirstOrDefaultAsync(s => s.Name == name, token).ConfigureAwait(false);
            if (row == null)
                _db.Settings.Add(new SettingEntity { Name = name, Value = value });
            else
                row.Value = value;
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            current.Categories = order;
            return true;
        }

        /// <summary>True when <paramref name="order"/> holds exactly the <paramref name="saved"/> names, each as often.</summary>
        internal static bool IsReorderOf(string[] order, string[] saved) =>
            order.Length == saved.Length
            && order.Order(StringComparer.Ordinal).SequenceEqual(saved.Order(StringComparer.Ordinal), StringComparer.Ordinal);

        public async Task SaveSettingsAsync(SettingsDto settings, bool force, CancellationToken token = default)
        {
            // Convert Settings to EditableSettings since the existing logic works with EditableSettings
            var editableSettings = new EditableSettingsDto
            {
                PreferredLanguages = settings.PreferredLanguages,
                MihonRepositories = settings.MihonRepositories,
                NumberOfSimultaneousDownloads = settings.NumberOfSimultaneousDownloads,
                NumberOfSimultaneousDownloadsPerProvider = settings.NumberOfSimultaneousDownloadsPerProvider,
                PagesInParallelPerChapter = settings.PagesInParallelPerChapter,
                DownloadMemoryBudgetMB = settings.DownloadMemoryBudgetMB,
                MaxRequestsPerHost = settings.MaxRequestsPerHost,
                NumberOfSimultaneousSearches = settings.NumberOfSimultaneousSearches,
                ChapterDownloadFailRetryTime = settings.ChapterDownloadFailRetryTime,
                ChapterDownloadFailRetries = settings.ChapterDownloadFailRetries,
                PerTitleUpdateSchedule = settings.PerTitleUpdateSchedule,
                PerSourceUpdateSchedule = settings.PerSourceUpdateSchedule,
                ExtensionsCheckForUpdateSchedule = settings.ExtensionsCheckForUpdateSchedule,
                CategorizedFolders = settings.CategorizedFolders,
                Categories = settings.Categories,
                FlareSolverrEnabled = settings.FlareSolverrEnabled,
                FlareSolverrUrl = settings.FlareSolverrUrl,
                FlareSolverrTimeout = settings.FlareSolverrTimeout,
                FlareSolverrSessionTtl = settings.FlareSolverrSessionTtl,
                FlareSolverrAsResponseFallback = settings.FlareSolverrAsResponseFallback,
                IsWizardSetupComplete = settings.IsWizardSetupComplete,
                WizardSetupStepCompleted = settings.WizardSetupStepCompleted,
                SocksProxyEnabled = settings.SocksProxyEnabled,
                SocksProxyHost = settings.SocksProxyHost,
                SocksProxyPort = settings.SocksProxyPort,
                SocksProxyVersion = settings.SocksProxyVersion,
                SocksProxyUsername = settings.SocksProxyUsername,
                SocksProxyPassword = settings.SocksProxyPassword,
                NsfwVisibility = settings.NsfwVisibility,
                ReleaseCadenceMultiplierYellow = settings.ReleaseCadenceMultiplierYellow,
                ReleaseCadenceMultiplierRed = settings.ReleaseCadenceMultiplierRed,
                ReleaseCadenceDefaultDays = settings.ReleaseCadenceDefaultDays,
                ProviderErrorYellowHours = settings.ProviderErrorYellowHours,
                ProviderErrorRedHours = settings.ProviderErrorRedHours,
                AuthenticationEnabled = settings.AuthenticationEnabled,
                ExternalDomain = settings.ExternalDomain,
                AllowedOrigins = settings.AllowedOrigins,
                SessionExpirationHours = settings.SessionExpirationHours,
                RememberMeExpirationDays = settings.RememberMeExpirationDays,
                SmtpHost = settings.SmtpHost,
                SmtpPort = settings.SmtpPort,
                SmtpUsername = settings.SmtpUsername,
                SmtpPassword = settings.SmtpPassword,
                SmtpUseSsl = settings.SmtpUseSsl,
                SmtpFromAddress = settings.SmtpFromAddress,
                DownloadAllChapters = settings.DownloadAllChapters,
                AutoDownloadNewChapters = settings.AutoDownloadNewChapters,
                RedownloadFromTopSource = settings.RedownloadFromTopSource,
                ReplacePermanentCopies = settings.ReplacePermanentCopies,
                LibraryScanIntervalHours = settings.LibraryScanIntervalHours,
            };

            await SaveSettingsAsync(editableSettings, force, token).ConfigureAwait(false);
        }

        public SettingsDto GetFromEditableSettings(EditableSettingsDto ed)
        {
            SettingsDto set = new SettingsDto
            {
                PreferredLanguages = ed.PreferredLanguages,
                MihonRepositories = ed.MihonRepositories,
                NumberOfSimultaneousDownloads = ed.NumberOfSimultaneousDownloads,
                NumberOfSimultaneousDownloadsPerProvider = ed.NumberOfSimultaneousDownloadsPerProvider,
                PagesInParallelPerChapter = ed.PagesInParallelPerChapter,
                DownloadMemoryBudgetMB = ed.DownloadMemoryBudgetMB,
                MaxRequestsPerHost = ed.MaxRequestsPerHost,
                NumberOfSimultaneousSearches = ed.NumberOfSimultaneousSearches,
                ChapterDownloadFailRetryTime = ed.ChapterDownloadFailRetryTime,
                ChapterDownloadFailRetries = ed.ChapterDownloadFailRetries,
                PerTitleUpdateSchedule = ed.PerTitleUpdateSchedule,
                PerSourceUpdateSchedule = ed.PerSourceUpdateSchedule,
                ExtensionsCheckForUpdateSchedule = ed.ExtensionsCheckForUpdateSchedule,
                CategorizedFolders = ed.CategorizedFolders,
                Categories = ed.Categories,
                FlareSolverrEnabled = ed.FlareSolverrEnabled,
                FlareSolverrUrl = ed.FlareSolverrUrl,
                FlareSolverrTimeout = ed.FlareSolverrTimeout,
                FlareSolverrSessionTtl = ed.FlareSolverrSessionTtl,
                FlareSolverrAsResponseFallback = ed.FlareSolverrAsResponseFallback,
                IsWizardSetupComplete = ed.IsWizardSetupComplete,
                WizardSetupStepCompleted = ed.WizardSetupStepCompleted,
                SocksProxyEnabled = ed.SocksProxyEnabled,
                SocksProxyHost = ed.SocksProxyHost,
                SocksProxyPort = ed.SocksProxyPort,
                SocksProxyVersion = ed.SocksProxyVersion,
                SocksProxyUsername = ed.SocksProxyUsername,
                SocksProxyPassword = ed.SocksProxyPassword,
                NsfwVisibility = ed.NsfwVisibility,
                ReleaseCadenceMultiplierYellow = ed.ReleaseCadenceMultiplierYellow,
                ReleaseCadenceMultiplierRed = ed.ReleaseCadenceMultiplierRed,
                ReleaseCadenceDefaultDays = ed.ReleaseCadenceDefaultDays,
                ProviderErrorYellowHours = ed.ProviderErrorYellowHours,
                ProviderErrorRedHours = ed.ProviderErrorRedHours,
                AuthenticationEnabled = ed.AuthenticationEnabled,
                ExternalDomain = ed.ExternalDomain,
                AllowedOrigins = ed.AllowedOrigins,
                SessionExpirationHours = ed.SessionExpirationHours,
                RememberMeExpirationDays = ed.RememberMeExpirationDays,
                SmtpHost = ed.SmtpHost,
                SmtpPort = ed.SmtpPort,
                SmtpUsername = ed.SmtpUsername,
                SmtpPassword = ed.SmtpPassword,
                SmtpUseSsl = ed.SmtpUseSsl,
                SmtpFromAddress = ed.SmtpFromAddress,
                DownloadAllChapters = ed.DownloadAllChapters,
                AutoDownloadNewChapters = ed.AutoDownloadNewChapters,
                RedownloadFromTopSource = ed.RedownloadFromTopSource,
                ReplacePermanentCopies = ed.ReplacePermanentCopies,
                LibraryScanIntervalHours = ed.LibraryScanIntervalHours,
            };
            set.StorageFolder = _config["StorageFolder"] ?? string.Empty;
            set.ImportFolder = _config["ImportFolder"] ?? string.Empty;
            return set;
        }
        /// <summary>
        /// Validates and self-heals ReleaseCadenceMultiplier values.
        /// If either multiplier is 0 (corrupted from culture-misparse), replaces it
        /// with the default from appsettings.json (or code-level fallback of 2.0/5.0).
        /// Returns true if any value was changed (caller should save).
        /// </summary>
        private static bool ValidateCadenceMultipliers(EditableSettingsDto settings, SettingsDto defaults)
        {
            bool changed = false;
            double defaultYellow = defaults.ReleaseCadenceMultiplierYellow;
            double defaultRed = defaults.ReleaseCadenceMultiplierRed;

            if (settings.ReleaseCadenceMultiplierYellow <= 0d)
            {
                settings.ReleaseCadenceMultiplierYellow = defaultYellow > 0d ? defaultYellow : 2.0;
                changed = true;
            }
            if (settings.ReleaseCadenceMultiplierRed <= 0d)
            {
                settings.ReleaseCadenceMultiplierRed = defaultRed > 0d ? defaultRed : 5.0;
                changed = true;
            }
            return changed;
        }

        public async ValueTask<SettingsDto> GetSettingsAsync(CancellationToken token = default)
        {
            if (_settings != null)
                return _settings;
            SettingsDto firstTimeEditableSettings = new SettingsDto();
            _config.Bind("FirstTimeSettings", firstTimeEditableSettings);
            // Legacy top-level appsettings.json keys seed the security defaults so
            // installs that configured them via config file keep their values when
            // these settings migrate into the DB (and become WebUI-editable).
            firstTimeEditableSettings.AllowedOrigins = _config.GetSection("AllowedOrigins").Get<string[]>() ?? [];
            firstTimeEditableSettings.SessionExpirationHours = _config.GetValue("Authentication:SessionExpirationHours", 24);
            firstTimeEditableSettings.RememberMeExpirationDays = _config.GetValue("Authentication:RememberMeExpirationDays", 90);
            List<SettingEntity> settings = await _db.Settings.AsNoTracking().ToListAsync(token).ConfigureAwait(false);
            bool needSave;
            if (settings.Count == 0)
            {
                _settings = firstTimeEditableSettings;
                needSave = true;
            }
            else
            {
                (needSave, EditableSettingsDto set) = Deserialize(settings, firstTimeEditableSettings);

                // Validate cadence multipliers: if they're 0 (corrupted from culture-misparse),
                // restore from defaults and mark for re-save to heal the DB.
                if (ValidateCadenceMultipliers(set, firstTimeEditableSettings))
                {
                    needSave = true;
                }

                _settings = GetFromEditableSettings(set);
            }
            if (needSave)
                await SaveSettingsAsync(_settings, true, token).ConfigureAwait(false);
            RuntimeSecuritySettings.Update(_settings);
            Downloads.PageMemoryBudget.Configure(_settings.DownloadMemoryBudgetMB);
            return _settings;
        }
    }
}
