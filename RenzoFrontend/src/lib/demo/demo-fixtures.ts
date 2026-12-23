import {
  HealthStatusLevel,
  InLibraryStatus,
  NsfwVisibility,
  QueueStatus,
  ScrobblerProvider,
  SeriesStatus,
  UserLevel,
  type ChapterDetail,
  type DownloadInfo,
  type FavoriteList,
  type HistoryFeedItem,
  type LatestSeriesInfo,
  type Provider,
  type ProviderExtendedInfo,
  type ReaderChapters,
  type ScrobblerConfig,
  type SearchSource,
  type SeriesExtendedInfo,
  type SeriesHealth,
  type SeriesInfo,
  type Settings,
  type SmallProviderInfo,
  type UpdateFeedItem,
  type User,
} from "@/lib/api/types";

/**
 * Placeholder data for the tour (see demo-mode.ts). Everything here is made
 * up: example titles, example sources, generated covers. Hub twin:
 * core/.../demo/DemoData.kt — keep the two telling the same story.
 */

const DAY = 86_400_000;
/** Wrap-around index, so a list of examples never runs out. */
const at = <T,>(list: readonly T[], i: number): T => list[((i % list.length) + list.length) % list.length]!;
const ago = (days: number) => new Date(Date.now() - days * DAY).toISOString();
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, "0")}`;

const SOURCES = ["Example Source", "Sample Scans", "Demo Comics"];
const icon = (name: string) => `/demo/icon/${encodeURIComponent(name)}`;

interface DemoSeries {
  n: number;
  letter: string;
  chapters: number;
  read: number;
  status: SeriesStatus;
  genres: string[];
  sources: number[];
  paused?: boolean;
  updatedDays: number;
}

const SERIES: DemoSeries[] = [
  { n: 1, letter: "A", chapters: 24, read: 6, status: SeriesStatus.ONGOING, genres: ["Action", "Fantasy"], sources: [0, 1], updatedDays: 0 },
  { n: 2, letter: "B", chapters: 58, read: 58, status: SeriesStatus.COMPLETED, genres: ["Romance", "Drama"], sources: [1], updatedDays: 1 },
  { n: 3, letter: "C", chapters: 112, read: 40, status: SeriesStatus.ONGOING, genres: ["Adventure", "Comedy"], sources: [0, 2], updatedDays: 2 },
  { n: 4, letter: "D", chapters: 15, read: 0, status: SeriesStatus.ONGOING, genres: ["Mystery"], sources: [2], updatedDays: 4 },
  { n: 5, letter: "E", chapters: 73, read: 73, status: SeriesStatus.ON_HIATUS, genres: ["Sci-Fi", "Action"], sources: [0], paused: true, updatedDays: 9 },
  { n: 6, letter: "F", chapters: 36, read: 12, status: SeriesStatus.ONGOING, genres: ["Slice of Life"], sources: [1, 2], updatedDays: 3 },
  { n: 7, letter: "G", chapters: 9, read: 2, status: SeriesStatus.ONGOING, genres: ["Fantasy", "Comedy"], sources: [0], updatedDays: 6 },
  { n: 8, letter: "H", chapters: 140, read: 101, status: SeriesStatus.PUBLISHING_FINISHED, genres: ["Drama", "Sports"], sources: [2, 0], updatedDays: 12 },
];

const title = (s: DemoSeries) => `Example Series ${s.letter}`;
const cover = (s: DemoSeries) => `/demo/cover/${encodeURIComponent(`Series ${s.letter}`)}`;

function small(s: DemoSeries, src: number): SmallProviderInfo {
  return { provider: at(SOURCES, src), scanlator: at(SOURCES, src), language: "en", isStorage: src === at(s.sources, 0), title: title(s), thumbnailUrl: cover(s), status: s.status };
}

function base(s: DemoSeries) {
  return {
    id: id(s.n),
    title: title(s),
    thumbnailUrl: cover(s),
    artist: "Example Artist",
    author: "Example Author",
    description: `A placeholder description for ${title(s)}. Your own series show their real summary, genres and authors here.`,
    genre: s.genres,
    status: s.status,
    storagePath: `/series/${title(s)}`,
    type: "Manga",
    chapterCount: s.chapters,
    lastChapter: s.chapters,
    lastChangeUTC: ago(s.updatedDays),
    lastChangeProvider: small(s, at(s.sources, 0)),
    isActive: !s.paused,
    hasUnknown: false,
    pausedDownloads: !!s.paused,
  };
}

const seriesInfo = (s: DemoSeries): SeriesInfo => ({ ...base(s), providers: s.sources.map((src) => small(s, src)) });

function seriesExtended(s: DemoSeries): SeriesExtendedInfo {
  const providers: ProviderExtendedInfo[] = s.sources.map((src, i) => ({
    id: id(1000 + s.n * 10 + i),
    provider: at(SOURCES, src),
    scanlator: at(SOURCES, src),
    lang: "en",
    thumbnailUrl: cover(s),
    title: title(s),
    artist: "Example Artist",
    author: "Example Author",
    description: "",
    genre: s.genres,
    chapterCount: i === 0 ? s.chapters : s.chapters - 3,
    url: "",
    useCover: i === 0,
    useStatus: i === 0,
    isStorage: i === 0,
    priority: i,
    isUnknown: false,
    isLocal: false,
    useTitle: i === 0,
    isDisabled: false,
    isUninstalled: false,
    isDeleted: false,
    lastUpdatedUTC: ago(s.updatedDays),
    status: s.status,
    lastChapter: i === 0 ? s.chapters : s.chapters - 3,
    lastChangeUTC: ago(s.updatedDays),
    chapterList: `1-${i === 0 ? s.chapters : s.chapters - 3}`,
    matchId: "",
  }));
  return { ...base(s), providers, chapterList: `1-${s.chapters}` };
}

const bySeriesId = (raw: string | null) => SERIES.find((s) => id(s.n) === raw) ?? at(SERIES, 0);

function chapterDetails(s: DemoSeries): ChapterDetail[] {
  const missingFrom = s.chapters - 2;
  return Array.from({ length: s.chapters }, (_, i) => {
    const n = s.chapters - i; // newest first
    const src = at(SOURCES, at(s.sources, n % s.sources.length));
    return {
      number: n,
      name: `Chapter ${n}`,
      downloaded: n < missingFrom,
      sourceProviderName: n < missingFrom ? src : undefined,
      uploadDate: ago(s.updatedDays + i * 7),
      availableProviders: s.sources.map((x, k) => ({ id: id(1000 + s.n * 10 + k), name: at(SOURCES, x) })),
    };
  });
}

function readerChapters(s: DemoSeries): ReaderChapters {
  return {
    seriesId: id(s.n),
    title: title(s),
    type: "Manga",
    chapters: Array.from({ length: s.chapters }, (_, i) => {
      const n = i + 1;
      return {
        number: n,
        name: `Chapter ${n}`,
        filename: `${title(s)} ${n}.cbz`,
        pageCount: 8,
        progress: n <= s.read ? 1 : n === s.read + 1 ? 0.4 : 0,
        isCompleted: n <= s.read,
        bookmarked: n === 3,
        lastReadAt: n <= s.read + 1 ? ago(s.read + 1 - n) : null,
      };
    }),
  };
}

const latest = (): LatestSeriesInfo[] =>
  Array.from({ length: 18 }, (_, i) => {
    const s = at(SERIES, i % SERIES.length);
    const n = i + 9;
    const letter = String.fromCharCode(65 + (n % 26));
    const inLib = i < SERIES.length;
    return {
      mihonId: `demo-latest-${i}`,
      mihonProviderId: `demo-src-${i % 3}`,
      provider: at(SOURCES, i % 3),
      language: "en",
      title: inLib ? title(s) : `Example Discovery ${letter}${i}`,
      thumbnailUrl: inLib ? cover(s) : `/demo/cover/${encodeURIComponent(`Discovery ${letter}`)}`,
      description: "A placeholder series from an example source.",
      genre: s.genres,
      fetchDate: ago(i / 4),
      chapterCount: 10 + i * 3,
      latestChapter: 10 + i * 3,
      latestChapterTitle: `Chapter ${10 + i * 3}`,
      status: s.status,
      inLibrary: inLib ? InLibraryStatus.InLibrary : InLibraryStatus.NotInLibrary,
      seriesId: inLib ? id(s.n) : undefined,
    };
  });

const updates = (): UpdateFeedItem[] =>
  SERIES.flatMap((s, i): UpdateFeedItem[] => [
    { seriesId: id(s.n), seriesTitle: title(s), thumbnailUrl: cover(s), kind: "newChapter" as const, chapterNumber: s.chapters, chapterName: `Chapter ${s.chapters}`, provider: at(SOURCES, at(s.sources, 0)), timestamp: ago(s.updatedDays), read: s.read >= s.chapters },
    ...(i % 3 === 0 ? [{ seriesId: id(s.n), seriesTitle: title(s), thumbnailUrl: cover(s), kind: "newChapter" as const, chapterNumber: s.chapters - 1, chapterName: `Chapter ${s.chapters - 1}`, provider: at(SOURCES, at(s.sources, 0)), timestamp: ago(s.updatedDays + 0.2), read: false }] : []),
  ]).concat([{ seriesId: id(4), seriesTitle: title(at(SERIES, 3)), thumbnailUrl: cover(at(SERIES, 3)), kind: "seriesAdded", timestamp: ago(14), read: false }]);

const history = (): HistoryFeedItem[] =>
  SERIES.filter((s) => s.read > 0).map((s, i) => ({
    seriesId: id(s.n),
    seriesTitle: title(s),
    thumbnailUrl: cover(s),
    kind: i === 0 ? ("stack" as const) : ("chapter" as const),
    readAt: ago(i * 1.5),
    chapterNumber: s.read,
    chapterName: `Chapter ${s.read}`,
    progress: 1,
    completed: true,
    chapters: i === 0 ? [s.read, s.read - 1, s.read - 2].map((n, k) => ({ chapterNumber: n, chapterName: `Chapter ${n}`, readAt: ago(k * 0.1), progress: 1, completed: true })) : undefined,
  }));

function downloads(status: number): DownloadInfo[] {
  const rows = SERIES.slice(0, 5).flatMap((s, i) =>
    [0, 1].map((k) => ({
      id: id(5000 + i * 10 + k),
      title: title(s),
      chapter: s.chapters - k,
      chapterTitle: `Chapter ${s.chapters - k}`,
      provider: at(SOURCES, at(s.sources, 0)),
      language: "en",
      status: i === 0 && k === 0 ? QueueStatus.RUNNING : i === 4 ? QueueStatus.FAILED : i < 2 ? QueueStatus.WAITING : QueueStatus.COMPLETED,
      scheduledDateUTC: ago(i * 0.3),
      downloadDateUTC: i >= 2 && i < 4 ? ago(i * 0.3) : undefined,
      retries: i === 4 ? 3 : 0,
      thumbnailUrl: cover(s),
    })),
  );
  return rows.filter((r) => r.status === status);
}

const providers = (): Provider[] =>
  SOURCES.map((name, i) => ({
    package: `example.extension.${i}`,
    name,
    thumbnailUrl: icon(name),
    isStorage: false,
    isEnabled: true,
    isBroken: false,
    isDead: false,
    isInstaled: true,
    isEnabledForMe: i !== 2,
    activeEntry: 0,
    autoUpdate: true,
    onlineRepositories: [
      {
        name: "Example Repository",
        id: "example-repo",
        entries: [
          { id: `entry-${i}`, onlineRepositoryName: "Example Repository", onlineRepositoryId: "example-repo", isLocal: false, name, downloadUTC: ago(20), package: `example.extension.${i}`, version: `1.4.${i}`, nsfw: false, sources: [{ name, lang: "en" }] },
        ],
      },
    ],
  })).concat([
    { package: "example.extension.3", name: "Another Example", thumbnailUrl: icon("Another Example"), isStorage: false, isEnabled: false, isBroken: false, isDead: false, isInstaled: false, isEnabledForMe: false, activeEntry: 0, autoUpdate: true, onlineRepositories: [{ name: "Example Repository", id: "example-repo", entries: [{ id: "entry-3", onlineRepositoryName: "Example Repository", onlineRepositoryId: "example-repo", isLocal: false, name: "Another Example", downloadUTC: ago(30), package: "example.extension.3", version: "1.2.0", nsfw: false, sources: [{ name: "Another Example", lang: "en" }] }] }] },
  ]);

const searchSources = (): SearchSource[] =>
  SOURCES.map((name, i) => ({ mihonProviderId: `demo-src-${i}`, provider: name, scanlator: name, language: "en", isStorage: false, thumbnailUrl: icon(name) }));

const speed = { attempts: 40, downloads: 38, successRate: 0.95, medianSeconds: 6 };

const seriesHealth = (): SeriesHealth[] => [
  { id: id(5), title: title(at(SERIES, 4)), thumbnailUrl: cover(at(SERIES, 4)), level: HealthStatusLevel.Yellow, message: "No new chapter for longer than usual", lastChapterDate: ago(9), daysWithoutRelease: 9, releaseCadenceDays: 7, providers: [{ providerId: id(1050), providerName: at(SOURCES, 0), language: "en", level: HealthStatusLevel.Yellow }] },
  { id: id(8), title: title(at(SERIES, 7)), thumbnailUrl: cover(at(SERIES, 7)), level: HealthStatusLevel.Red, message: "Every source failed the last check", lastChapterDate: ago(12), daysWithoutRelease: 12, releaseCadenceDays: 5, providers: [{ providerId: id(1080), providerName: at(SOURCES, 2), language: "en", level: HealthStatusLevel.Red }] },
];

const users = (me: { id?: string; username?: string; level?: UserLevel }): User[] => [
  { id: me.id ?? id(9001), username: me.username ?? "you", level: me.level ?? UserLevel.Owner, opdsPath: "", createdAt: ago(200), lastLoginAt: ago(0), isActive: true, hasPassword: true },
  { id: id(9002), username: "example-admin", level: UserLevel.Admin, opdsPath: "", createdAt: ago(120), lastLoginAt: ago(2), isActive: true, hasPassword: true },
  { id: id(9003), username: "example-reader", level: UserLevel.User, opdsPath: "", createdAt: ago(60), lastLoginAt: ago(1), isActive: true, hasPassword: true },
  { id: id(9004), username: "invited-friend", level: UserLevel.User, opdsPath: "", createdAt: ago(3), isActive: true, hasPassword: false },
];

const settings = (): Settings => ({
  preferredLanguages: ["en"],
  mihonRepositories: ["https://example.com/repo/index.min.json"],
  numberOfSimultaneousDownloads: 6,
  numberOfSimultaneousDownloadsPerProvider: 2,
  pagesInParallelPerChapter: 4,
  downloadMemoryBudgetMB: 512,
  maxRequestsPerHost: 4,
  numberOfSimultaneousSearches: 4,
  chapterDownloadFailRetryTime: "00:30:00",
  chapterDownloadFailRetries: 5,
  perTitleUpdateSchedule: "04:00:00",
  perSourceUpdateSchedule: "01:00:00",
  extensionsCheckForUpdateSchedule: "12:00:00",
  categorizedFolders: false,
  categories: [],
  flareSolverrEnabled: false,
  flareSolverrUrl: "",
  flareSolverrTimeout: "00:01:00",
  flareSolverrSessionTtl: "00:10:00",
  flareSolverrAsResponseFallback: false,
  storageFolder: "/series",
  importFolder: "/import",
  socksProxyEnabled: false,
  socksProxyVersion: 5,
  socksProxyHost: "",
  socksProxyPort: 1080,
  socksProxyUsername: "",
  socksProxyPassword: "",
  nsfwVisibility: NsfwVisibility.HideByDefault,
  isWizardSetupComplete: true,
  wizardSetupStepCompleted: 99,
  authenticationEnabled: true,
  externalDomain: "https://manga.example.com",
  allowedOrigins: [],
  sessionExpirationHours: 24,
  rememberMeExpirationDays: 30,
  smtpHost: "",
  smtpPort: 587,
  smtpUsername: "",
  smtpPassword: "",
  smtpUseSsl: true,
  smtpFromAddress: "",
  downloadAllChapters: true,
  autoDownloadNewChapters: true,
  redownloadFromTopSource: true,
  replacePermanentCopies: false,
  libraryScanIntervalHours: 24,
});

const scrobblers = (): ScrobblerConfig[] => [
  { provider: ScrobblerProvider.AniList, displayName: "AniList", isEnabled: true, isConnected: true, autoSync: true, lastSyncAt: ago(0.2) },
  { provider: ScrobblerProvider.MyAnimeList, displayName: "MyAnimeList", isEnabled: false, isConnected: false, autoSync: false },
];

const favorites = (): FavoriteList[] => [
  { id: id(7001), name: "Reading now", sortOrder: 0, seriesIds: [id(1), id(3), id(6)] },
  { id: id(7002), name: "Weekend picks", sortOrder: 1, seriesIds: [id(2), id(8)] },
];

/** Who the tour runs as, so the Users page lists the viewer first. */
let viewer: { id?: string; username?: string; level?: UserLevel } = {};
export function setDemoViewer(user: { id?: string; username?: string; level?: UserLevel } | null): void {
  viewer = user ?? {};
}

/** The placeholder answer for a GET, by path. Unknown paths answer `undefined`. */
export function demoGet(path: string, q: URLSearchParams): unknown {
  switch (path) {
    case "/api/serie/library": return SERIES.map(seriesInfo);
    case "/api/serie": return seriesExtended(bySeriesId(q.get("id")));
    case "/api/serie/chapters": return chapterDetails(bySeriesId(q.get("seriesId")));
    case "/api/serie/latest": return latest();
    case "/api/serie/latest/genres": return ["Action", "Fantasy", "Romance", "Comedy", "Drama", "Mystery"].map((name, i) => ({ name, count: 12 - i }));
    case "/api/serie/updates": return updates();
    case "/api/serie/history": return history();
    case "/api/serie/scan-status": return { waiting: 0, running: 0 };
    case "/api/serie/match": return null;
    case "/api/search/sources": return searchSources();
    case "/api/search": {
      const k = (q.get("keyword") ?? q.get("query") ?? "example").trim() || "example";
      return SOURCES.map((p, i) => ({ providerId: `demo-src-${i}`, provider: p, lang: "en", thumbnailUrl: cover(at(SERIES, i)), title: `Example result for “${k}”`, linkedIds: [], useCover: false, isStorage: false, isLocal: false, mihonId: `demo-hit-${i}`, mihonProviderId: `demo-src-${i}` }));
    }
    case "/api/favorites": return favorites();
    case "/api/settings": return settings();
    case "/api/settings/languages": return ["en", "es", "fr", "de", "ja"];
    case "/api/settings/content-preferences": return { preferredLanguages: ["en"], nsfwVisibility: NsfwVisibility.HideByDefault, downloadAllChapters: true };
    case "/api/downloads/metrics": return { downloads: 1, queued: 3, failed: 2 };
    case "/api/downloads": {
      const st = Number(q.get("status") ?? QueueStatus.WAITING);
      const list = downloads(st);
      return { totalCount: list.length, downloads: list };
    }
    case "/api/downloads/series": return downloads(QueueStatus.COMPLETED).slice(0, 3);
    case "/api/provider/list": return providers();
    case "/api/extensions": return SOURCES.map((name, i) => ({ name, autoUpdate: true, activeVersion: `1.4.${i}`, versions: [{ version: `1.4.${i}`, isLocal: false, repositoryId: "example-repo" }, { version: `1.3.${i}`, isLocal: false, repositoryId: "example-repo" }] }));
    case "/api/sources/health": return SOURCES.map((p, i) => ({ provider: p, seriesCount: 5 - i, enabledCount: 5 - i, steppedDownCount: i === 2 ? 1 : 0, reasons: i === 2 ? ["Timed out twice today"] : [], failuresLastDay: i === 2 ? 2 : 0, lastSuccessUtc: ago(i * 0.2), speed, status: i === 2 ? "failing" : "ok" }));
    case "/api/sources/health/alerts": return [];
    case "/api/migrate/sources": return { from: SOURCES.map((p, i) => ({ provider: p, language: "en", seriesCount: 5 - i, disabledCount: 0, speed })), targets: SOURCES.map((p, i) => ({ id: `demo-src-${i}`, provider: p, language: "en", speed, suggested: i === 0 })) };
    case "/api/migrate/current": return undefined;
    case "/api/status/series": return seriesHealth();
    case "/api/status/providers": return [{ providerId: id(1080), providerName: at(SOURCES, 2), scanlator: at(SOURCES, 2), language: "en", level: HealthStatusLevel.Yellow, message: "Two failed checks today", lastErrorDate: ago(0.3), consecutiveErrors: 2, isMihonInstalled: true, affectedSeries: seriesHealth().slice(1) }];
    case "/api/status/summary": return { totalYellowSeries: 1, totalRedSeries: 1, totalYellowProviders: 1, totalRedProviders: 0 };
    case "/api/system/health": return { engine: { running: true, responding: true, busyWorkers: 1, workers: 8, lastCompletedSecondsAgo: 4, heapUsedMb: 310, heapMaxMb: 1024, browserHelpers: 0, browserHelperLimit: 4, zombieHelpers: 0, startedAt: ago(2), restartsSinceAppStart: 0 }, downloads: { slotsInUse: 1, maxSlots: 6, perSource: 2, waitingDue: 3, waitingLater: 0, running: 1, failed: 2, retries: 0, retryEveryMinutes: 30, autoDownloadNewChapters: true }, background: { slotsInUse: 0, maxSlots: 4 } };
    case "/api/users": return users(viewer);
    case "/api/auth/devices": return [
      { id: id(8001), deviceName: "This browser", createdAt: ago(10), lastSeenAt: ago(0), expiresAt: ago(-20), isTvPairing: false, isCurrent: true },
      { id: id(8002), deviceName: "Example phone", createdAt: ago(30), lastSeenAt: ago(1), expiresAt: ago(-5), isTvPairing: false, isCurrent: false },
      { id: id(8003), deviceName: "Living-room TV", createdAt: ago(40), lastSeenAt: ago(3), expiresAt: ago(-300), isTvPairing: true, isCurrent: false },
    ];
    case "/api/site-auth/sites": return [{ provider: at(SOURCES, 1), domain: "scans.example.com", supportsAutoLogin: true, coin: true }];
    case "/api/site-auth": return [];
    case "/api/scrobbler/providers":
    case "/api/scrobbler/config": return scrobblers();
    case "/api/scrobbler/matches":
    case "/api/scrobbler/matches/unmatched":
    case "/api/scrobbler/sync/status": return [];
    case "/api/reader/chapters": return readerChapters(bySeriesId(q.get("seriesId")));
    case "/api/reader/chapter-info": {
      const s = bySeriesId(q.get("seriesId"));
      return { filename: `${title(s)}.cbz`, pageCount: 8, suggestedMode: "paged", pages: Array.from({ length: 8 }, (_, index) => ({ index, width: 800, height: 1200, isStrip: false, isSliver: false })) };
    }
    case "/api/reader/stream/pages": return { pageCount: 8, source: at(SOURCES, 0), sourceCount: 2 };
  }
  if (path.startsWith("/api/users/")) return users(viewer).find((u) => path.endsWith(u.id)) ?? at(users(viewer), 1);
  if (path.startsWith("/api/serie/match/")) return null;
  if (path.startsWith("/api/provider/preferences/")) return { pkgName: path.split("/").pop() ?? "", preferences: [] };
  if (path.startsWith("/api/migrate/")) return undefined;
  return undefined;
}
