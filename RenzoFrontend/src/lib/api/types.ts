// Sentinel GUID used to signal creation of a new user-based provider in the match flow
export const NEW_PROVIDER_SENTINEL = "00000000-0000-0000-0000-000000000000";

export interface Chapter {
  name?: string;
  number?: number;
  providerUploadDate?: string; // ISO 8601 format
  url?: string;
  providerIndex: number;
  downloadDate?: string; // ISO 8601 format
  shouldDownload: boolean;
  isDeleted: boolean;
  pageCount?: number;
  filename?: string;
  chapterNumber?: number;
  index: number;
}

export interface Settings {
  preferredLanguages: string[];
  mihonRepositories: string[];
  numberOfSimultaneousDownloads: number;
  numberOfSimultaneousDownloadsPerProvider: number;
  /** Page images fetched concurrently within one chapter (written in order). */
  pagesInParallelPerChapter: number;
  /** Ceiling (MB) on page-image memory held across all concurrent downloads. */
  downloadMemoryBudgetMB: number;
  /** Max concurrent HTTP requests per host (OkHttp). 5–12. Higher = faster but more ban risk. */
  maxRequestsPerHost: number;
  numberOfSimultaneousSearches: number;
  chapterDownloadFailRetryTime: string; // TimeSpan as string
  chapterDownloadFailRetries: number;
  perTitleUpdateSchedule: string; // TimeSpan as string
  perSourceUpdateSchedule: string; // TimeSpan as string
  extensionsCheckForUpdateSchedule: string; // TimeSpan as string
  categorizedFolders: boolean;
  categories: string[];
  flareSolverrEnabled: boolean;
  flareSolverrUrl: string;
  flareSolverrTimeout: string; // TimeSpan as string
  flareSolverrSessionTtl: string; // TimeSpan as string
  flareSolverrAsResponseFallback: boolean;
  storageFolder: string;
  importFolder: string;
  socksProxyEnabled: boolean;
  socksProxyVersion: number;
  socksProxyHost: string;
  socksProxyPort: number;
  socksProxyUsername: string;
  /** Always blank from the server; sent blank, the stored password is kept. */
  socksProxyPassword: string;
  /** A SOCKS password is stored (the server never sends it back). */
  socksProxyPasswordSet?: boolean;
  nsfwVisibility: NsfwVisibility;
  // Setup Wizard properties
  isWizardSetupComplete: boolean;
  wizardSetupStepCompleted: number;
  // Security settings
  authenticationEnabled: boolean;
  externalDomain: string;
  allowedOrigins: string[];
  sessionExpirationHours: number;
  rememberMeExpirationDays: number;
  // Email (SMTP) settings — outbound relay for password-reset emails
  smtpHost: string;
  smtpPort: number;
  smtpUsername: string;
  /** Always blank from the server; sent blank, the stored password is kept. */
  smtpPassword: string;
  /** An SMTP password is stored (the server never sends it back). */
  smtpPasswordSet?: boolean;
  smtpUseSsl: boolean;
  smtpFromAddress: string;
  /** Enables the built-in web reader (library reading + Browse preview). */
  /** Download every chapter, ignoring each series' start-point cutoff. */
  downloadAllChapters: boolean;
  /** Queue new chapters automatically. Absent (older servers) = on. */
  autoDownloadNewChapters?: boolean;
  /** Owner switch for re-downloading from a higher-priority source. Absent (older servers) = on. */
  redownloadFromTopSource?: boolean;
  /** Owner: offer "replace permanent copies" to users (each still opts out for their own series). Off by default. */
  replacePermanentCopies?: boolean;
  /** Rolling library scan interval in hours (3-12). */
  libraryScanIntervalHours: number;
  // The redownload-on-upgrade toggle and the default source-priority order
  // are per-user now, not instance-wide — see priority-prefs.ts (stored in
  // the user's own `preferences` blob, same as theme).
}

// ── Built-in reader ────────────────────────────────────────────────────

export interface ReaderChapter {
  number: number;
  name: string;
  /** Archive filename when downloaded; null = not readable locally. */
  filename?: string | null;
  pageCount?: number | null;
  progress: number;
  isCompleted: boolean;
  bookmarked: boolean;
  lastReadAt?: string | null;
  /** Paid/locked chapter that must be purchased on the source site. */
  locked?: boolean;
  /** Absolute source-site URL for the chapter (purchase/unlock page). */
  url?: string | null;
}

export interface ReaderChapters {
  seriesId: string;
  title: string;
  type?: string | null;
  chapters: ReaderChapter[];
}

export interface ReaderPageDims {
  index: number;
  width?: number | null;
  height?: number | null;
  /** Tall panel (>=3x taller than wide) — native webtoon artwork. */
  isStrip: boolean;
  /** Short horizontal band (>=2x wider than tall) — off-cut of a sliced long strip. */
  isSliver: boolean;
}

export interface ReaderChapterInfo {
  filename: string;
  pageCount: number;
  suggestedMode: 'webtoon' | 'longstrip' | 'paged';
  pages: ReaderPageDims[];
}

export interface PreviewChapter {
  index: number;
  name: string;
  number?: number | null;
  dateUpload?: string | null;
}

export interface PreviewChapters {
  mihonId: string;
  title: string;
  chapters: PreviewChapter[];
}

export interface BackupImportResult {
  backupSeries: number;
  matchedSeries: number;
  updatedChapters: number;
  bookmarks: number;
  unmatched: string[];
}

export interface LinkedSeries {
  mihonId?: string;
  mihonProviderId?: string;
  bridgeItemInfo?: string;
  providerId: string;
  provider: string;
  lang: string;
  thumbnailUrl?: string;
  title: string;
  linkedIds: string[];
  useCover: boolean;
  isStorage: boolean;
  isLocal: boolean;
  /**
   * Found under one of the series' other names (an altNames=true search), not
   * the name searched: the name it was found under. `title` then shows the
   * searched name, so it sits with the series it is.
   * Hub twin: data/model/BrowseModels.kt LinkedSeriesRowDto.foundAs / sourceTitle.
   */
  foundAs?: string | null;
  /** The title the source itself gives, when `title` shows the searched name (see foundAs). */
  sourceTitle?: string | null;
}

// ---------------------------------------------------------------------------
// Source migration (GET/POST /api/migrate…). Server: RenzoBackend
// Services/Series/SourceMigrationService.cs DTOs. Hub twin: data/model/SourcesModels.kt.
// ---------------------------------------------------------------------------

/** A source's recent downloads (SourceSpeedDto). */
export interface SourceSpeed {
  attempts: number;
  downloads: number;
  /** downloads / attempts, 0..1; null with no attempts. */
  successRate: number | null;
  /** Median seconds per completed chapter; null with none completed. */
  medianSeconds: number | null;
}

/** A source the user's series use, to migrate away from. */
export interface MigrationFrom {
  provider: string;
  language: string;
  seriesCount: number;
  disabledCount: number;
  speed: SourceSpeed;
}

/** A source to migrate to: one the user can search. */
export interface MigrationTarget {
  /** The source's id (mihonProviderId), what the start request lists. */
  id: string;
  provider: string;
  language: string;
  speed: SourceSpeed;
  /** Reliable lately: ticked by default. */
  suggested: boolean;
}

export interface MigrationSources {
  from: MigrationFrom[];
  targets: MigrationTarget[];
}

export interface MigrationCandidate {
  mihonId: string;
  sourceId: string;
  provider: string;
  /** The title the source gives it. */
  title: string;
  /** The series' other name it was found under, when not its own title. */
  foundAs: string | null;
  chapterCount: number;
  latest: number | null;
  /** Share (0..1) of the old source's chapters this one lists. */
  coverage: number;
  /** Its newest chapter is far past the series' own: maybe another series of the same name. */
  suspect: boolean;
}

export type MigrationItemStatus = 'pending' | 'matched' | 'none' | 'migrated' | 'skipped' | 'failed';

export interface MigrationItem {
  seriesId: string;
  title: string;
  thumbnailUrl: string | null;
  /** Chapters the old source lists, which a match is measured against. */
  chapters: number;
  status: MigrationItemStatus;
  message: string | null;
  match: MigrationCandidate | null;
  alternatives: MigrationCandidate[];
}

export type MigrationPhase = 'searching' | 'ready' | 'applying' | 'done' | 'failed';

export interface MigrationRun {
  id: string;
  from: string;
  phase: MigrationPhase;
  done: number;
  total: number;
  error: string | null;
  items: MigrationItem[];
}

export interface MigrationStartRequest {
  from: string;
  language: string;
  /** Source ids to look on, best first. */
  targets: string[];
  seriesIds?: string[];
}

export interface MigrationApplyRequest {
  items: { seriesId: string; mihonId: string }[];
  oldSource: 'disable' | 'keep';
}

export interface FullSeries {
  mihonId?: string;
  mihonProviderId?: string;
  bridgeItemInfo?: string;
  providerId?: string;
  provider: string;
  scanlator: string;
  lang: string;
  thumbnailUrl?: string;
  title: string;
  artist: string;
  author: string;
  description: string;
  genre: string[];
  type?: string;
  chapterCount: number;
  fromChapter?: number; // Maps to ContinueAfterChapter from backend
  url?: string;
  useCover: boolean;
  useStatus: boolean;
  isStorage: boolean;
  isLocal: boolean;
  isUnknown: boolean;
  useTitle: boolean;
  existingProvider: boolean;
  isSelected: boolean;
  isUnselectable?: boolean; // For marking existing series that cannot be selected
  lastUpdatedUTC: string; // ISO 8601 format
  suggestedFilename: string;
  chapters: Chapter[];
  status: SeriesStatus;
  chapterList: string;
}

export enum SeriesStatus {
  UNKNOWN = 0,
  ONGOING = 1,
  COMPLETED = 2,
  LICENSED = 3,
  PUBLISHING_FINISHED = 4,
  CANCELLED = 5,
  ON_HIATUS = 6,
  DISABLED = 7,
}

export enum HealthStatusLevel {
  Green = 0,
  Yellow = 1,
  Red = 2,
}

export enum HealthStatusTargetType {
  Series = 0,
  Provider = 1,
}

export interface SeriesHealth {
  id: string;
  title: string;
  thumbnailUrl?: string;
  level: HealthStatusLevel;
  message: string;
  lastChapterDate?: string;
  daysWithoutRelease?: number;
  /// Release cadence in days (absolute value, always positive)
  releaseCadenceDays?: number;
  providers: SmallProviderHealth[];
}

export interface ProviderHealth {
  providerId: string;
  providerName: string;
  scanlator: string;
  language: string;
  level: HealthStatusLevel;
  message: string;
  lastErrorDate?: string;
  consecutiveErrors: number;
  isMihonInstalled: boolean;
  affectedSeries: SeriesHealth[];
}

export interface SmallProviderHealth {
  providerId: string;
  providerName: string;
  language: string;
  level: HealthStatusLevel;
}

export interface StatusSummary {
  totalYellowSeries: number;
  totalRedSeries: number;
  totalYellowProviders: number;
  totalRedProviders: number;
}

export interface ClearAlertRequest {
  targetType: HealthStatusTargetType;
  targetId: string;
}

export interface SetCadenceRequest {
  /// Cadence in days. Null = clear user override and let system recalculate.
  cadenceDays?: number | null;
}

export enum NsfwVisibility {
  AlwaysHide = "AlwaysHide",
  HideByDefault = "HideByDefault",
  Show = "Show",
}

export enum InLibraryStatus {
  NotInLibrary = 0,
  InLibrary = 1,
  InLibraryButDisabled = 2,
}

export interface AugmentedResponse {
  storageFolderPath: string;
  useCategoriesForPath: boolean;
  existingSeries: boolean;
  existingSeriesId?: string; // Guid from backend represented as string
  categories: string[];
  series: FullSeries[];
  preferredLanguages: string[];
  disableJobs?: boolean;
  startChapter?: number;
  droppedSeries?: DroppedSeries[];
}
export interface DroppedSeries {
  title: string;
  provider: string;
  /** "no-chapters" = details loaded but 0 chapters (usually not translated in the
   *  enabled languages); "unreachable" = source down / rate-limited / timed out. */
  reason: "no-chapters" | "unreachable" | string;
}
export interface ExistingSource {
  provider: string;
  scanlator: string;
  lang: string;
  mihonProviderId: string;
}

export interface AddSeriesRequest {
  storagePath: string;
  type: string;
  series: FullSeries[];
}

export interface SearchSource {
  mihonProviderId: string;
  provider: string;
  scanlator: string;
  language: string;
  isStorage: boolean;
  thumbnailUrl?: string;
  status?: SeriesStatus;
  url?: string;
}

export interface ImportInfo {
  path: string;
  title: string;
  status: ImportStatus;
  continueAfterChapter?: number; // decimal in backend
  action: Action;
  series?: SmallSeries[];
  artist: string;
  author: string;
  description: string;
  genre: string[];
  type: string;
  chapterCount: number;
  lastUpdatedUtc?: string; // ISO 8601 format
  providers: ImportProviderSnapshot[];
  seriesStatus: SeriesStatus;
  isDisabled: boolean;
  isTitleOnly: boolean;
  Version: number;
}

export interface SmallSeries {
  id?: string;
  mihonId?: string;
  mihonProviderId?: string;
  bridgeItemInfo?: string;
  provider: string;
  scanlator: string;
  lang: string;
  thumbnailUrl?: string;
  title: string;
  chapterCount: number;
  url?: string;
  chapterList: string;
  useCover: boolean;
  isStorage: boolean;
  isLocal: boolean;
  useTitle: boolean;
  lastChapter?: number;
  preferred: boolean;
}

export enum Action {
  Add = 0,
  Skip = 1,
}

export enum ImportStatus {
  Import = 0,
  Skip = 1,
  DoNotChange = 2,
  Completed = 3,
}

export interface ProgressState {
  id: string;
  jobType: JobType;
  download?: DownloadCardInfo;
  progressStatus: ProgressStatus;
  percentage: number;
  message: string;
  errorMessage?: string;
}

export interface ImportJobStatus {
  isRunning: boolean;
  isQueued: boolean;
  isActive: boolean;
  hasCompleted: boolean;
  hasFailed: boolean;
}

export type SetupJobStatusValue = 'Running' | 'Waiting' | 'Completed' | 'Failed' | null;

export interface SetupJobsStatus {
  scanLocalFiles: SetupJobStatusValue;
  installAdditionalExtensions: SetupJobStatusValue;
  searchProviders: SetupJobStatusValue;
  importSeries: SetupJobStatusValue;
  /** Last broadcast progress per job — polling fallback when SignalR is unavailable. */
  scanLocalFilesProgress?: ProgressState | null;
  installAdditionalExtensionsProgress?: ProgressState | null;
  searchProvidersProgress?: ProgressState | null;
}

export enum JobType {
  ScanLocalFiles = 0,
  InstallAdditionalExtensions = 1,
  SearchProviders = 2,
  ImportSeries = 3,
  GetChapters = 4,
  GetLatest = 5,
  Download = 6,
  UpdateExtensions = 7,
  UpdateAllSeries = 8,
  DailyUpdate = 9,
  StatusCheck = 10,
  ScrobblerSync = 11,
}

export enum ProgressStatus {
  Started = 0,
  InProgress = 1,
  Completed = 2,
  Failed = 3,
}

// Setup Wizard API Response Types
export interface SetupOperationResponse {
  success: boolean;
  message: string;
}

// Import Totals for Schedule Updates step
export interface ImportTotals {
  totalSeries: number;
  totalProviders: number;
  totalDownloads: number;
}

// Provider related types
export interface Provider {
  package: string;
  name: string;
  thumbnailUrl: string;
  isStorage: boolean;
  isEnabled: boolean;
  isBroken: boolean;
  isDead: boolean;
  isInstaled: boolean;
  /** True when the CURRENT user has this source enabled for their own Search/Browse/Add-series. */
  isEnabledForMe: boolean;
  activeEntry: number;
  autoUpdate: boolean;
  onlineRepositories: ExtensionRepository[];
}

export interface ExtensionRepository {
  name: string;
  id: string;
  entries: ExtensionEntry[];
}

export interface ExtensionEntry {
  id: string;
  onlineRepositoryName: string;
  onlineRepositoryId: string;
  isLocal: boolean;
  name: string;
  downloadUTC: string; // ISO 8601 format
  package: string;
  version: string;
  nsfw: boolean;
  sources: ExtensionSource[];
}

export interface ExtensionSource {
  name: string;
  lang: string;
}

export interface ProviderPreferences {
  pkgName: string;
  preferences: ProviderPreference[];
  provider?: string;
  scanlator?: string;
  language?: string;
  isStorage?: boolean;
  title?: string;
  thumbnailUrl?: string;
  status?: SeriesStatus;
  url?: string;
}

export interface ProviderPreference {
  type: EntryType;
  index: number;
  title: string;
  summary?: string;
  valueType: ValueType;
  defaultValue?: unknown;
  entries?: string[];
  entryValues?: string[];
  currentValue?: unknown;
  languages: string[];
}

export enum EntryType {
  ComboBox = 0,
  ComboCheckBox = 1,
  TextBox = 2,
  Switch = 3,
}

export enum ValueType {
  String = 0,
  StringCollection = 1,
  Boolean = 2,
}

export interface BaseSeriesInfo {
  id: string;
  title: string;
  thumbnailUrl: string;
  artist: string;
  author: string;
  description: string;
  genre: string[];
  status: SeriesStatus;
  storagePath: string;
  type?: string;
  chapterCount: number;
  lastChapter?: number;
  lastChangeUTC?: string | null;
  lastChangeProvider: SmallProviderInfo;
  isActive: boolean;
  hasUnknown: boolean;
  pausedDownloads: boolean;
  startFromChapter?: number;
  /// Release cadence in days (absolute value, always positive). Null = not yet determined.
  releaseCadenceDays?: number;
  /** Manual 18+ override, editable in the series detail. */
  nsfw?: boolean;
  /** Server-computed 18+ detection: manual flag OR adult tags on the series or any of its sources. */
  isNsfw?: boolean;
  /** Hide fractional ".5"-style sub-chapters (dupe/promo pages) from list + downloads. */
  hideDecimalChapters?: boolean;
  prioritizeFreeChapters?: boolean;
  /** Auto-buy paid chapters for this series: true/false overrides the account setting, null follows it. */
  autoBuyPaidChapters?: boolean | null;
  category?: string;
}

export interface SeriesInfo extends BaseSeriesInfo {
  providers: SmallProviderInfo[];
}

export interface SeriesExtendedInfo extends BaseSeriesInfo {
  providers: ProviderExtendedInfo[];
  chapterList: string;
  path?: string;
}

export interface ProviderExtendedInfo {
  id: string;
  provider: string;
  scanlator: string;
  lang: string;
  thumbnailUrl?: string;
  title: string;
  artist: string;
  author: string;
  description: string;
  genre: string[];
  type?: string;
  chapterCount: number;
  fromChapter?: number;
  url?: string;
  useCover: boolean;
  useStatus: boolean;
  isStorage: boolean;
  /** Per-series ordering rank among this series' providers (0 = highest priority). */
  priority: number;
  isUnknown: boolean;
  isLocal: boolean;
  useTitle: boolean;
  isDisabled: boolean;
  isUninstalled: boolean;
  isDeleted: boolean;
  lastUpdatedUTC: string;
  status: SeriesStatus;
  lastChapter?: number;
  lastChangeUTC: string;
  chapterList: string;
  matchId: string;
}

/**
 * A selectable source for (re-)downloading a chapter.
 */
export interface ChapterSource {
  id: string;
  name: string;
}

/**
 * A single chapter in the unified, series-level chapter list. Chapters are merged across every
 * source so the UI can tell, per chapter, whether it is downloaded (and from which source) or
 * genuinely missing — independent of which provider happens to hold the file.
 */
export interface ChapterDetail {
  number?: number;
  name: string;
  downloaded: boolean;
  sourceProviderId?: string;
  sourceProviderName?: string;
  /** ISO 8601 date the source reported the chapter was uploaded; null if unknown. */
  uploadDate?: string | null;
  /** Absolute source-site URL for the chapter (purchase/unlock page). */
  url?: string | null;
  /** Paid/locked chapter that must be purchased on the source site. */
  locked?: boolean;
  availableProviders: ChapterSource[];
  /**
   * Chapter numbers absent from the list between this chapter and the next higher listed one
   * (reading order), grouped into runs, ascending. Absent/null when there is no gap.
   * Hub twin: ChapterDetailDto.missingAfter in hub/feature-shiori/.../data/model/SeriesModels.kt
   * (Double, never Float).
   */
  missingAfter?: ChapterGap[] | null;
}

/** One run of chapter numbers no source lists (see ChapterDetail.missingAfter). */
export interface ChapterGap {
  from: number;
  to: number;
  count: number;
}

export interface DownloadInfoList {
  totalCount: number;
  downloads: DownloadInfo[];
}

export interface DownloadInfo {
  id: string;
  title: string;
  chapter?: number; // Backend uses decimal?, mapped to number in frontend
  chapterTitle?: string;
  provider: string;
  scanlator?: string;
  language: string;
  downloadDateUTC?: string; // ISO 8601 format, nullable in backend
  status: QueueStatus;
  scheduledDateUTC: string; // ISO 8601 format
  retries: number;
  thumbnailUrl?: string;
  url?: string;
}

export interface DownloadsMetrics {
  downloads: number;  // Active downloads count
  queued: number;     // Queued downloads count  
  failed: number;     // Failed downloads count
}

export enum QueueStatus {
  WAITING = 0,
  RUNNING = 1,
  COMPLETED = 2,
  FAILED = 3,
}

export interface SmallProviderInfo {
  provider: string;
  scanlator: string;
  language: string;
  isStorage: boolean;
  title?: string;
  thumbnailUrl?: string;
  status?: SeriesStatus;
  url?: string;
}

export interface MatchInfo {
  id: string;
  provider: string;
  scanlator: string;
  language: string;
  isStorage?: boolean;
  title?: string;
  thumbnailUrl?: string;
  status?: SeriesStatus;
  url?: string;
}

export interface ImportProviderSnapshot {
  provider: string;
  scanlator: string;
  language: string;
  isStorage: boolean;
  title?: string;
  thumbnailUrl?: string;
  status?: SeriesStatus;
  url?: string;
  chapterCount: number;
  chapterList: StartStop[];
  isDisabled: boolean;
  archives: ProviderArchiveSnapshot[];
}

export interface StartStop {
  start: number;
  end: number;
}

export interface ProviderArchiveSnapshot {
  path: string;
  updatedUtc?: string;
  chapterMetrics: ImportChapterMetrics;
}

export interface ImportChapterMetrics {
  totalChapters: number;
  totalPages: number;
  totalMissingPages: number;
}

export interface ProviderMatchChapter {
  filename: string;
  chapterName: string;
  chapterNumber?: number;
  matchInfoId?: string;
}

export interface ProviderMatch {
  id: string;
  matchInfos: MatchInfo[];
  chapters: ProviderMatchChapter[];
}

// Download-related types
export interface DownloadCardInfo {
  pageCount: number;
  provider: string;
  language: string;
  scanlator?: string;
  title: string;
  url?: string;
  chapterNumber?: number;
  chapterName: string;
  thumbnailUrl?: string;
  /** The library series the download belongs to. */
  seriesId?: string;
}

export interface LatestSeriesInfo {
  mihonId: string;
  mihonProviderId?: string;
  provider: string;
  language: string;
  url?: string;
  title: string;
  thumbnailUrl?: string;
  artist?: string;
  author?: string;
  description?: string;
  genre: string[];
  fetchDate: string; // ISO 8601 format
  chapterCount?: number;
  latestChapter?: number;
  latestChapterTitle: string;
  status: SeriesStatus;
  inLibrary: InLibraryStatus;
  seriesId?: string; // Guid from backend represented as string
  /** Server-computed 18+ detection: own tags, same-titled rows from other sources, or the linked library series. */
  isNsfw?: boolean;
}

/**
 * A distinct tag/genre available in the cached "Latest" cloud catalogue, with the
 * number of series that carry it. Used to populate the browse-screen tag filter.
 */
export interface LatestGenre {
  name: string;
  count: number;
}

// The server sends these as numbers (no string-enum converter); the old
// string values never matched, so every bad file showed as "Unknown".
export enum ArchiveResult {
  Fine = 0,
  NotAnArchive = 1,
  NoImages = 2,
  NotFound = 3,
  Unreadable = 4,
}

export enum ErrorDownloadAction {
  Retry = 0,
  Delete = 1,
}

export interface ArchiveIntegrityResult {
  result: ArchiveResult;
  filename: string;
}

export interface SeriesIntegrityResult {
  success: boolean;
  badFiles: ArchiveIntegrityResult[];
}

// --- User Management Types ---

export interface User {
  id: string;
  username: string;
  avatarBase64?: string;
  avatarContentType?: string;
  level: UserLevel;
  opdsPath: string;
  createdAt: string;
  lastLoginAt?: string;
  isActive: boolean;
  hasPassword: boolean;
  email?: string;
  /** Per-user UI preferences (theme/accent) as a JSON string. */
  preferences?: string;
}

export enum UserLevel {
  User = 0,
  Manager = 1,
  Admin = 2,
  Owner = 3,
}

export interface CreateUserRequest {
  username: string;
  level: UserLevel;
}

export interface UpdateUserRequest {
  avatarBase64?: string;
  avatarContentType?: string;
  removeAvatar?: boolean;
  level?: UserLevel;
  isActive?: boolean;
  /** New email address. Empty string clears it; undefined leaves it unchanged. */
  email?: string;
  /** Needed with a changed email on an account that has a password (PUT /api/auth/me). */
  currentPassword?: string;
  /** Per-user UI preferences (theme/accent) as a JSON string. */
  preferences?: string;
}

export interface AuthStatus {
  authenticationEnabled: boolean;
  hasUsers: boolean;
  users?: User[];
}

export interface LoginRequest {
  username: string;
  password: string;
  rememberMe?: boolean;
}

export interface LoginResponse {
  token: string;
  user: User;
}

export interface SetPasswordRequest {
  username: string;
  token: string;
  password: string;
}

export interface InviteMessage {
  message: string;
  token: string;
  opdsPath: string;
}

export interface ChangePasswordRequest {
  currentPassword: string;
  newPassword: string;
}

export interface NeedsPasswordResponse {
  needsPassword: boolean;
}

/**
 * What a TV is asking for, shown on /tv before the user grants anything.
 * The device name and the IP that asked are the whole point of the
 * confirmation step — "Living Room TV, from my own LAN" has to be
 * distinguishable from something that doesn't belong.
 */
export interface TvPendingRequest {
  deviceName: string;
  requestIp?: string | null;
  /** ISO timestamp — the pairing code stops working after this. */
  expiresAt: string;
}

/**
 * One remembered sign-in: a long-lived (90 days by default) session created by
 * "Remember me" or by approving a TV. Each one can be revoked on its own.
 */
export interface RememberedDevice {
  id: string;
  deviceName: string;
  createdAt: string;
  lastSeenAt: string;
  expiresAt: string;
  createdIp?: string | null;
  /** Paired from a television rather than a normal browser sign-in. */
  isTvPairing: boolean;
  /** The session this browser is using right now — revoking it signs you out. */
  isCurrent: boolean;
}

// ── Scrobbler Types ──

export enum ScrobblerProvider {
  MyAnimeList = 0,
  AniList = 1,
  ComicVine = 2,
  Kitsu = 3,
  MangaDex = 4,
}

/** GET /api/system/health (SystemHealthController, owner only). */
export interface SystemHealth {
  engine: {
    running: boolean;
    responding: boolean;
    busyWorkers?: number | null;
    workers?: number | null;
    lastCompletedSecondsAgo?: number | null;
    heapUsedMb?: number | null;
    heapMaxMb?: number | null;
    browserHelpers: number;
    browserHelperLimit: number;
    zombieHelpers: number;
    startedAt?: string | null;
    restartsSinceAppStart: number;
    lastRestartAt?: string | null;
    lastRestartReason?: string | null;
  } | null;
  downloads: {
    slotsInUse: number;
    maxSlots: number;
    perSource: number;
    waitingDue: number;
    waitingLater: number;
    running: number;
    failed: number;
    retries: number;
    retryEveryMinutes: number;
    autoDownloadNewChapters: boolean;
  };
  background: { slotsInUse: number; maxSlots: number };
}

export interface ScrobblerConfig {
  provider: ScrobblerProvider;
  displayName: string;
  icon?: string;
  link?: string;
  linkDescription?: string;
  supportsDirectAuth?: boolean;
  seriesUrlTemplate?: string;
  imageTemplateUrl?: string;
  isEnabled: boolean;
  isConnected: boolean;
  autoSync: boolean;
  lastSyncAt?: string;
  lastUploadAt?: string;
  lastDownloadAt?: string;
}

export interface ScrobblerSearchResult {
  externalId: string;
  title: string;
  alternateTitles: string[];
  coverUrl?: string;
  type?: string;
  chapterCount?: number;
  status?: string;
  synopsis?: string;
  score?: number;
}

export interface SeriesMatchStatus {
  seriesId: string;
  seriesTitle: string;
  seriesCoverUrl?: string;
  alternativeTitles?: string;
  provider: ScrobblerProvider;
  mappingStatus: SeriesMappingStatus;
  externalSeriesId?: string;
  externalSeriesTitle?: string;
  externalCoverUrl?: string;
  externalSeriesUrl?: string;
  matchScore?: number;
}

/** POST /api/scrobbler/config/kitsu/direct (KitsuDirectAuthDto). */
export interface KitsuDirectAuthRequest {
  email: string;
  password: string;
}

/** POST /api/scrobbler/config/mangadex/direct (MangaDexDirectAuthDto). */
export interface MangaDexDirectAuthRequest {
  username: string;
  password: string;
  clientId: string;
  clientSecret: string;
}

export enum SeriesMappingStatus {
  Unmatched = 0,
  AutoMatched = 1,
  UserConfirmed = 2,
  Ignored = 3,
}

export interface ScrobblerConfigUpdate {
  isEnabled?: boolean;
  autoSync?: boolean;
}

export interface OAuthCallbackRequest {
  provider: ScrobblerProvider;
  code: string;
  state: string;
  codeVerifier?: string;
}

export interface SeriesMatchSearchRequest {
  provider: ScrobblerProvider;
  query: string;
}

export interface ConfirmMatchRequest {
  seriesId: string;
  provider: ScrobblerProvider;
  externalSeriesId: string;
  externalSeriesTitle?: string;
}

export interface DisableLinkRequest {
  seriesId: string;
  provider: ScrobblerProvider;
}

export interface AutoMatchResult {
  autoMatched: number;
  leftUnmatched: number;
  totalSeries: number;
  suggestedMatches: SeriesMatchStatus[];
}

export interface SyncStatus {
  provider: ScrobblerProvider;
  lastSyncAt?: string;
  lastUploadAt?: string;
  lastDownloadAt?: string;
  seriesMatched: number;
  seriesUnmatched: number;
  seriesIgnored: number;
}

export interface OAuthAuthorizeResponse {
  authUrl: string;
  state: string;
}

/**
 * A user-defined collection (named "favorites" in the API and DB). Top-level
 * collections (parentId null) are the broad groups ("Manhwa"); ones with a
 * parentId are sub-collections grouped under that collection. sortOrder is
 * the position among its siblings.
 */
export interface FavoriteList {
  id: string;
  name: string;
  parentId?: string | null;
  sortOrder: number;
  seriesIds: string[];
}

/**
 * One row of the "Updates" feed: a series added to the library or a chapter
 * that finished downloading.
 */
/** One chapter inside a stacked history entry. */
export interface HistoryChapter {
  chapterNumber?: number;
  chapterName?: string;
  /** Archive filename, so a row can open the reader directly. */
  filename?: string;
  readAt: string;
  /** 0..1. Below 1 means the chapter was left part-read. */
  progress: number;
  completed: boolean;
}

/**
 * One entry in the reading-history feed. A run of chapters read back-to-back
 * from the same series arrives as a single `stack` carrying its chapters, not
 * as one entry each — the server stacks before applying the 500-entry cap.
 */
export interface HistoryFeedItem {
  seriesId: string;
  seriesTitle: string;
  thumbnailUrl?: string;
  kind: 'chapter' | 'stack';
  /** For a stack, the most recent read in it — what the feed sorts on. */
  readAt: string;
  chapterNumber?: number;
  chapterName?: string;
  filename?: string;
  progress: number;
  completed: boolean;
  /** Present only when kind === 'stack'; highest chapter number first. */
  chapters?: HistoryChapter[];
}

export interface UpdateFeedItem {
  seriesId: string;
  seriesTitle: string;
  thumbnailUrl?: string;
  kind: 'seriesAdded' | 'newChapter';
  chapterNumber?: number;
  chapterName?: string;
  provider?: string;
  timestamp: string;
  /** True when the current user has finished this chapter (newChapter items only). */
  read?: boolean;
}

/**
 * One user's Content Preferences. Personal, not server-wide: what you set here
 * changes only what YOU see. A GET always comes back fully populated — anything
 * you have not set is filled in from the server defaults.
 */
export interface ContentPreferences {
  preferredLanguages: string[];
  nsfwVisibility: NsfwVisibility;
  downloadAllChapters: boolean;
}
