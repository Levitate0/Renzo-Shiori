"use client";

/*
 * Built-in reader. Two data modes:
 *  - Library:  /reader?seriesId=…&chapter=<number>      (archives on disk; full progress tracking)
 *  - Preview:  /reader?mihonId=…&chapter=<index>&preview=1  (live pages via the source; nothing stored)
 *
 * Reading modes (Suwayomi-style):
 *  - auto      pick from the chapter's page shapes (server-side dims for library,
 *              client-side natural sizes for preview): mostly strip images → webtoon;
 *              >3 strip images mixed into normal pages (a converted long strip) →
 *              longstrip; otherwise paged (RTL when the series type is manga).
 *  - paged / paged-rtl / double / webtoon (continuous, no gaps) / longstrip
 *    (continuous, no gaps, width-matched) / vertical (continuous, with gaps)
 *
 * Continuous modes (webtoon / longstrip / vertical) scroll infinitely across
 * chapter boundaries: as you near the bottom the next chapter's pages are
 * appended inline so reading never dead-ends on a chapter break. Navigation is
 * by tap/click zones — sides turn pages in paged mode, and an adjustable
 * click-to-scroll advances a continuous strip by a fixed fraction of the screen.
 */

import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, Suspense } from "react";
import { useRouter, useSearchParams } from "next/navigation";
import {
  ArrowLeft, Bookmark, Check, CheckCircle2, ChevronLeft, ChevronRight, ChevronsDown, Download, ExternalLink, List, Loader2, Lock, Search, Settings2, Shuffle, Trash2, X,
} from "lucide-react";
import { toast } from "sonner";

import { Button } from "@/components/ui/button";
import { Slider } from "@/components/ui/slider";
import { Label } from "@/components/ui/label";
import { Switch } from "@/components/ui/switch";
import {
  Select, SelectContent, SelectItem, SelectTrigger, SelectValue,
} from "@/components/ui/select";
import { readerService, type AutoBuyResult } from "@/lib/api/services/readerService";
import { seriesService } from "@/lib/api/services/seriesService";
import { type ReaderChapters, type ReaderChapter, type ReaderChapterInfo, type ReaderPageDims, type PreviewChapter } from "@/lib/api/types";

type ReaderMode = "auto" | "paged" | "paged-rtl" | "double" | "webtoon" | "longstrip" | "vertical";
type FitMode = "width" | "height" | "original";

/**
 * One chapter laid out in the continuous scroller. The first segment is always
 * the chapter the reader opened on; later ones are appended as the reader scrolls
 * past a chapter boundary (infinite scroll).
 */
interface Segment {
  key: string;
  chapterNumber: number | null;    // library reading
  previewIndex: number | null;     // preview reading
  name: string;
  pageCount: number;
  streaming: boolean;              // library chapter not downloaded — pages come live from the source
  filename: string | null;         // archive filename when downloaded
  pages: ReaderPageDims[] | null;  // exact per-page dims (downloaded library chapters)
  locked?: boolean;                // paid: never on screen, only tells infinite scroll why it stopped
}

// Rebindable reader actions. `nextPage`/`prevPage` navigate WITHIN a chapter
// (page turn when paged, scroll step when continuous) and never skip chapters —
// chapter skipping is its own pair of actions.
type HotkeyAction =
  | "nextPage" | "prevPage"
  | "scrollDown" | "scrollUp"
  | "nextChapter" | "prevChapter"
  | "firstPage" | "lastPage"
  | "toggleChrome" | "toggleChapters" | "toggleSettings"
  | "bookmark" | "exit";

// Display order + human labels for the in-reader hotkey editor.
const HOTKEY_ACTIONS: { action: HotkeyAction; label: string }[] = [
  { action: "nextPage", label: "Next page / scroll forward" },
  { action: "prevPage", label: "Previous page / scroll back" },
  { action: "scrollDown", label: "Scroll down" },
  { action: "scrollUp", label: "Scroll up" },
  { action: "nextChapter", label: "Next chapter" },
  { action: "prevChapter", label: "Previous chapter" },
  { action: "firstPage", label: "Jump to first page" },
  { action: "lastPage", label: "Jump to last page" },
  { action: "toggleChrome", label: "Show / hide controls" },
  { action: "toggleChapters", label: "Chapter list" },
  { action: "toggleSettings", label: "Settings panel" },
  { action: "bookmark", label: "Bookmark chapter" },
  { action: "exit", label: "Exit reader" },
];

type Hotkeys = Record<HotkeyAction, string>;

const DEFAULT_HOTKEYS: Hotkeys = {
  nextPage: "ArrowRight",
  prevPage: "ArrowLeft",
  scrollDown: "ArrowDown",
  scrollUp: "ArrowUp",
  nextChapter: "]",
  prevChapter: "[",
  firstPage: "Home",
  lastPage: "End",
  toggleChrome: "Escape",
  toggleChapters: "l",
  toggleSettings: "s",
  bookmark: "b",
  exit: "c",
};

// Normalize a KeyboardEvent to the token we store/compare. Space is stored as
// "Space" (its e.key is a literal " ", which is invisible in the UI).
function eventKeyToken(e: KeyboardEvent): string {
  if (e.key === " " || e.code === "Space") return "Space";
  return e.key;
}

// Pretty-print a stored key token for the editor / hints.
function keyLabel(token: string): string {
  switch (token) {
    case "ArrowRight": return "→";
    case "ArrowLeft": return "←";
    case "ArrowUp": return "↑";
    case "ArrowDown": return "↓";
    case "Space": return "Space";
    case "Escape": return "Esc";
    case "": return "—";
    default: return token.length === 1 ? token.toUpperCase() : token;
  }
}

interface ReaderSettings {
  mode: ReaderMode;
  fit: FitMode;
  maxWidthPct: number;     // % of viewport width cap in continuous modes
  background: "black" | "gray" | "white";
  preload: number;
  gapPx: number;           // vertical mode gap
  showPageNumber: boolean;
  tapNavigation: boolean;
  tapAdvancePct: number;   // continuous click-to-scroll step, as % of viewport height
  infiniteScroll: boolean; // continuous: append the next chapter at the bottom
  chapterTransition: boolean; // show a "finished / up next" screen between chapters (paged: its own page)
  pauseAtBreaks: boolean;  // continuous: a flick stops at a chapter break instead of carrying on into the next chapter
  autoMarkRead: boolean;
  autoClearCache: boolean;  // clear the streamed-page cache when leaving the reader
  hotkeys: Hotkeys;
}

const DEFAULT_SETTINGS: ReaderSettings = {
  mode: "auto",
  fit: "width",
  maxWidthPct: 60,
  background: "black",
  preload: 4,
  gapPx: 12,
  showPageNumber: true,
  tapNavigation: true,
  tapAdvancePct: 80,
  infiniteScroll: true,
  chapterTransition: true,
  pauseAtBreaks: true,
  autoMarkRead: true,
  autoClearCache: true,
  hotkeys: DEFAULT_HOTKEYS,
};

const SETTINGS_KEY = "renzo_reader_settings";
// Continuous scroll keeps at most this many chapters on each side of the active
// one loaded; the rest are pruned (and their page cache freed) as you scroll.
const CHAPTER_WINDOW = 2;
/**
 * Minimum gap between infinite-scroll appends (see lastAppendAtRef). Short:
 * the boundary-chapter guard is what stops runaway loading, and a long gap
 * would stall a continuous scroll at the boundary.
 */
const APPEND_COOLDOWN_MS = 400;
/**
 * How close to the end of the loaded pages the reader must be before the next
 * chapter is fetched, measured in PAGES rather than viewports — two pages
 * means the same thing to a reader whether the chapter is a webtoon strip or
 * a set of full pages, while a fraction of a viewport does not.
 *
 * Kept short on purpose: fetching further ahead would smooth out a continuous
 * scroll crossing the boundary, but it spends a source request on a chapter
 * the reader may never open if they stop here. Nothing is blocked by the short
 * distance, because the trigger is re-evaluated on every scroll rather than on
 * a single crossing.
 */
const PREFETCH_PAGES = 2;
/**
 * The same distance when the next chapter has to be STREAMED from the source:
 * its page list comes from the source site (sometimes through a Cloudflare
 * solver), which is the slow path, so it starts further ahead. A downloaded
 * next chapter opens from the archive in well under the short distance.
 */
const PREFETCH_PAGES_STREAM = 6;
/**
 * How long after a finger leaves the strip its scrolling still counts as the
 * flick's momentum, for "Stop flicks at chapter breaks". A hard flick on a
 * phone coasts for two to three seconds. A wheel turn, a key or a tap-zone
 * step closes the window early, so only a flick is ever stopped (as on the Hub).
 */
const BREAK_FLING_WINDOW_MS = 4000;
/**
 * A break whose middle is this close below the screen's middle when a flick
 * starts counts as one the reader is parked on, so the flick isn't stopped by
 * it — a finger jitters a few px before it lets go.
 */
const BREAK_PARKED_SLOP_PX = 8;

/**
 * How old the chapter list (each chapter's downloaded/streamed state) may get
 * before a chapter open re-reads it. It used to be read once per reader
 * session, so a chapter that finished downloading mid-read kept streaming from
 * the source, and one whose file had been removed kept failing.
 */
const CHAPTER_STATE_TTL_MS = 15_000;

/**
 * Cap on a single append/prepend attempt.
 *
 * A chapter that isn't downloaded has its page list fetched from the source on
 * demand, and that call can stall for minutes when the source is slow, rate
 * -limited or wedged (the server's own source calls only give up at 120s). The
 * API client has no timeout, so without a cap here the in-flight promise never
 * settles, the append lock is never released, and "Loading next chapter…" spins
 * forever — indistinguishable from a hang, and it blocks every later append too.
 *
 * On timeout the attempt is abandoned rather than failed: the request is a plain
 * GET that can finish harmlessly in the background, appending is NOT stopped, and
 * the next scroll retries against a by-then-warm cache.
 */
const APPEND_TIMEOUT_MS = 45_000;

/**
 * How many consecutive failed attempts before infinite scroll gives up, and how
 * long to wait between them (multiplied by the failure count). A source that is
 * briefly rate-limited recovers on its own; one that is genuinely down shouldn't
 * be hammered on every scroll frame.
 */
const APPEND_MAX_FAILURES = 4;
const APPEND_BACKOFF_MS = 2_000;

type Attempt<T> = { timedOut: true } | { timedOut: false; value: T };

// Progress is stored as the 1-based page seen / page count, so the page to
// reopen on is that page, zero-based: floor(progress * count) was one past it.
function resumePage(progress: number, pageCount: number): number {
  return Math.min(pageCount - 1, Math.max(0, Math.round(progress * pageCount) - 1));
}

function withTimeout<T>(work: Promise<T>, ms: number): Promise<Attempt<T>> {
  return Promise.race([
    work.then((value) => ({ timedOut: false as const, value })),
    new Promise<Attempt<T>>((resolve) =>
      setTimeout(() => resolve({ timedOut: true as const }), ms),
    ),
  ]);
}
const seriesModeKey = (id: string) => `renzo_reader_mode_${id}`;

function loadSettings(): ReaderSettings {
  if (typeof window === "undefined") return DEFAULT_SETTINGS;
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (!raw) return DEFAULT_SETTINGS;
    const parsed = JSON.parse(raw) as Partial<ReaderSettings>;
    // Merge hotkeys key-by-key so a saved partial map (or an older build with no
    // hotkeys at all) still gets defaults for any action it's missing.
    return {
      ...DEFAULT_SETTINGS,
      ...parsed,
      hotkeys: { ...DEFAULT_HOTKEYS, ...(parsed.hotkeys ?? {}) },
    };
  } catch {
    return DEFAULT_SETTINGS;
  }
}

const BG: Record<ReaderSettings["background"], string> = {
  black: "#000",
  gray: "#18181b",
  white: "#fafafa",
};

function ReaderInner() {
  const params = useSearchParams();
  const router = useRouter();

  const isPreview = params.get("preview") === "1";
  const seriesId = params.get("seriesId");
  const mihonId = params.get("mihonId");
  const chapterParam = params.get("chapter");
  const previewTitle = params.get("title") ?? "Preview";

  const [settings, setSettings] = useState<ReaderSettings>(loadSettings);
  const [seriesModeOverride, setSeriesModeOverride] = useState<ReaderMode | null>(null);
  const [chapters, setChapters] = useState<ReaderChapters | null>(null);
  const [chapterNumber, setChapterNumber] = useState<number | null>(!isPreview && chapterParam ? parseFloat(chapterParam) : null);
  // Preview: source chapter lists are usually newest-first, so we keep a
  // reading-order (oldest-first) view and navigate through that. -1 = start
  // at the first chapter once the list arrives.
  const [previewChapterIndex, setPreviewChapterIndex] = useState<number>(isPreview && chapterParam ? parseInt(chapterParam) : 0);
  const [previewOrder, setPreviewOrder] = useState<PreviewChapter[] | null>(null);
  const [info, setInfo] = useState<ReaderChapterInfo | null>(null);
  const [pageCount, setPageCount] = useState(0);
  const [currentPage, setCurrentPage] = useState(0); // 0-based, within the active segment
  // Chapters appended below / prepended above the opening chapter for infinite
  // continuous scroll in both directions.
  const [appended, setAppended] = useState<Segment[]>([]);
  const [prepended, setPrepended] = useState<Segment[]>([]);
  // Which segment ([...prepended, primary, ...appended]) is currently on screen.
  const [activeSegIndex, setActiveSegIndex] = useState(0);
  // Mirrored in a ref so maybeAppend (called from the scroll handler) reads
  // the CURRENT on-screen segment rather than a stale closure value.
  const activeSegIndexRef = useRef(0);
  // When the last append finished. A scroll that is still running when a
  // chapter lands would otherwise be free to trigger the next one instantly,
  // over and over; one append per cooldown keeps a fling or an autoscroll
  // from burning through the series.
  const lastAppendAtRef = useRef(0);
  const lastPrependAtRef = useRef(0);
  // Segments owning the pages at the bottom / top of the viewport — see the
  // scroll handler. null until the first measurement.
  const boundarySegRef = useRef<{ bottom: number | null; top: number | null }>({ bottom: null, top: null });
  // The scroll measurement, exposed so it can be re-run without a scroll event.
  const measureRef = useRef<() => void>(() => {});
  // Pages left below / above what's on screen, maintained by the scroll
  // handler and used by the append/prepend triggers.
  const pagesRemainingRef = useRef(Number.MAX_SAFE_INTEGER);
  const pagesBehindRef = useRef(Number.MAX_SAFE_INTEGER);
  // Sliding window: continuous scroll keeps at most CHAPTER_WINDOW chapters on
  // either side of the active one, pruning (and so freeing the page cache of)
  // chapters that scroll out of range. Once the opening chapter itself scrolls
  // out of the window it's dropped too (primaryHidden) so the window can move
  // freely; the list stays contiguous because that only happens when one side is
  // fully pruned. pruneAnchorRef re-anchors the viewport after a top-side drop.
  const [primaryHidden, setPrimaryHidden] = useState(false);
  const [pruneNonce, setPruneNonce] = useState(0);
  const pruneAnchorRef = useRef<{ gi: number; viewportTop: number } | null>(null);
  const [chromeVisible, setChromeVisible] = useState(true);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [chaptersOpen, setChaptersOpen] = useState(false);
  const [clearingCache, setClearingCache] = useState(false);
  // When set, the next keypress rebinds this action instead of running it.
  const [capturingAction, setCapturingAction] = useState<HotkeyAction | null>(null);
  const capturingRef = useRef<HotkeyAction | null>(null);
  useEffect(() => { capturingRef.current = capturingAction; }, [capturingAction]);
  const [error, setError] = useState<string | null>(null);
  // Per-page load failures in paged mode, and the retry counter that busts the
  // cache for one page. Continuous mode already retries a failed page itself
  // (three tries with backoff, see its onError); paged mode had nothing at all —
  // a page that failed stayed blank with no way to ask for it again.
  const [failedPages, setFailedPages] = useState<Set<number>>(new Set());
  const [pageRetry, setPageRetry] = useState<Record<number, number>>({});
  const [loading, setLoading] = useState(true);
  // Bumped to force the loader to re-run (e.g. after a locked chapter unlocks).
  const [reloadNonce, setReloadNonce] = useState(0);
  // True when the opening library chapter isn't downloaded and is being streamed
  // live from the source (read-without-downloading / in-progress downloads).
  const [streaming, setStreaming] = useState(false);
  // A streamed chapter's source, and how many sources have it ("Switch source").
  const [streamSource, setStreamSource] = useState<string | null>(null);
  const [streamSourceCount, setStreamSourceCount] = useState(0);
  // Bumped by "Switch source" so the page images get new URLs (see streamPageUrl).
  const [streamVersion, setStreamVersion] = useState(0);
  const [switchingSource, setSwitchingSource] = useState(false);
  // Set when a stream attempt reveals the chapter is paid/locked (the source
  // withheld the pages) even though the title carried no lock marker.
  const [streamLocked, setStreamLocked] = useState(false);
  // Auto-clear the server's streamed-page cache on reader exit. Only worth doing
  // if we actually streamed/previewed anything (downloaded library pages don't
  // touch that cache). Refs so the unmount cleanup reads the latest values
  // without re-running.
  const autoClearCacheRef = useRef(true);
  const usedStreamRef = useRef(false);
  // "seriesId:chapter" whose pages were force-refreshed moments ago by the unlock
  // poll. That poll refreshes and THEN triggers a reload, so without this the
  // reload would immediately re-pull the same chapter a second time — an extra
  // source round-trip exactly when the user is waiting on a chapter they just
  // bought. Consumed (cleared) by the load it applies to.
  const freshStreamRef = useRef<string | null>(null);
  // The chapter list as last READ from the server, and when (see CHAPTER_STATE_TTL_MS).
  const chaptersRef = useRef<ReaderChapters | null>(null);
  const chaptersAtRef = useRef(0);
  // Name of the chapter being switched to — drives the "opening…" overlay so a
  // chapter change is never a silent blank screen, and the toast shown once it lands.
  const [openingLabel, setOpeningLabel] = useState<string | null>(null);
  const [arrivedLabel, setArrivedLabel] = useState<string | null>(null);
  // One timer for the arrival pill, whoever raised it — a chapter opening or
  // the strip scrolling into the next chapter — so a newer pill is never cut
  // short by an older one's timer.
  const arrivedTimerRef = useRef<number | null>(null);
  // Client-side strip detection for preview mode (naturalWidth/Height as images load)
  const [detectedMode, setDetectedMode] = useState<"webtoon" | "longstrip" | "paged" | null>(null);
  const loadedDimsRef = useRef<Map<number, { w: number; h: number }>>(new Map());
  const scrollRef = useRef<HTMLDivElement>(null);
  const pageRefs = useRef<Map<number, HTMLDivElement>>(new Map());
  // Chapter breaks between segments (keyed by the key of the segment AFTER the
  // break — an index would shift under every prepend and prune): a full-screen
  // block that settles to its resting height once it is no longer needed at
  // full size.
  //
  // Full height is what the end-of-strip block uses while the next chapter is
  // still loading — it reads as a real page, gives the buttons room, and (see
  // the render comment) guarantees the scroll tracker clearance below a
  // short/wide last page whose box collapses when it finally loads. Once the
  // next chapter's pages are actually below it, that clearance comes from the
  // chapter itself, so it drops to 60% of the screen: still a break nobody
  // scrolls past without noticing (it used to drop to one line of dim text,
  // which people did — straight into the next chapter, none the wiser), but
  // not a whole screen of nothing at every chapter.
  //
  // It only ever collapses while fully off-screen. Shrinking a block the reader
  // is looking at would yank the page out from under them.
  const dividerRefs = useRef<Map<string, HTMLDivElement>>(new Map());
  const [collapsedDividers, setCollapsedDividers] = useState<Set<string>>(new Set());
  // Mirrors `collapsedDividers` for the scroll-driven update() closure below
  // (same reason maybeAppendRef exists: a useEffect-subscribed scroll listener
  // would otherwise read a stale value captured whenever it last resubscribed).
  const collapsedDividersRef = useRef(collapsedDividers);
  useEffect(() => { collapsedDividersRef.current = collapsedDividers; }, [collapsedDividers]);
  // Set to the pre-collapse scrollHeight when a divider ABOVE the viewport is
  // about to shrink: losing height above the reader would otherwise slide the
  // content up under them. Consumed by the layout effect that re-anchors.
  const dividerCollapseAdjustRef = useRef<number | null>(null);
  // `settings.pauseAtBreaks`, for the same scroll-driven closure.
  const pauseAtBreaksRef = useRef(settings.pauseAtBreaks);
  useEffect(() => { pauseAtBreaksRef.current = settings.pauseAtBreaks; }, [settings.pauseAtBreaks]);
  const progressSentRef = useRef<{ key: string; page: number; at: number }>({ key: "", page: -1, at: 0 });
  // The rate-limited position still owed to the server (see reportProgressFor).
  const progressTrailRef = useRef<number | undefined>(undefined);
  // Progress reporting is "armed" a moment after a chapter loads, so the position
  // churn during initial layout/resume doesn't get written as real reading.
  const progressArmedAtRef = useRef(0);
  const markedReadRef = useRef<Set<number>>(new Set());
  // Chapters seen at some page before their last. Arriving straight on the last
  // page (scrolling up into the previous chapter, or "open at end") is not reading
  // it, so it only completes a chapter that was read up to there.
  const readBeforeEndRef = useRef<Set<string>>(new Set());
  const appendLockRef = useRef(false);
  // Set once infinite scroll can't append further (end of series, or the next
  // chapter is locked) so it stops retrying on every scroll frame.
  //
  // Reserved for "there is nothing to load". A FAILED load is a different thing
  // and must not land here: this used to be set by the blanket catch below, so a
  // single transient source error — which this stack throws routinely — silently
  // disabled infinite scroll for the rest of the session. The reader then sat on
  // the chapter-boundary block forever, with no spinner and no message, and no
  // amount of scrolling could recover it.
  const appendStoppedRef = useRef(false);
  const prependLockRef = useRef(false);
  // Bumped whenever a fresh strip loads. An append/prepend still in flight from
  // the previous strip must not land in the new one: a late "chapter above"
  // used to be stacked on top of the chapter just opened, and the reader then
  // started inside it (and could keep walking backwards from there).
  const stripGenRef = useRef(0);
  // Last time the reader actually moved the strip (wheel, touch, key, pointer).
  // Pulling the previous chapter needs that: pages settling to their real
  // height while a chapter loads also move the strip up, and on its own that
  // used to load the chapter above one nobody had scrolled back into.
  const userScrollAtRef = useRef(-Infinity);
  const prependStoppedRef = useRef(false);
  // Transient-failure backoff: consecutive failures, and the time before which
  // no retry is attempted. Cleared on the first success.
  const appendFailuresRef = useRef(0);
  const prependFailuresRef = useRef(0);
  const appendRetryAtRef = useRef(0);
  const prependRetryAtRef = useRef(0);
  // Drives the visible "Loading next/previous chapter…" boundary indicators so an
  // adjacent chapter is only pulled deliberately (near the boundary) and shown —
  // not eagerly/silently, which was hammering the source.
  const [appending, setAppending] = useState(false);
  // Shown once appending has given up, so "the next chapter won't load" reads as
  // a failure with a retry rather than as an spinner that never resolves.
  const [appendFailed, setAppendFailed] = useState(false);
  // The paid chapter infinite scroll stopped at, if it stopped at one.
  const [appendLocked, setAppendLocked] = useState<Segment | null>(null);
  const [prepending, setPrepending] = useState(false);
  // scrollHeight captured just before a prepend, so the layout effect can add the
  // inserted height back to scrollTop and keep the viewport visually anchored.
  const prependAdjustRef = useRef<number | null>(null);
  // Last scroll position, so upward scrolls (which should prepend the previous
  // chapter) are distinguished from the initial at-top state (which should not).
  const lastScrollTopRef = useRef(0);
  // Whether a finger is on the strip, and when the last one lifted — what tells
  // a flick's momentum apart from a drag (see the scroll tracker). -Infinity
  // means no flick is coasting, which is also what the wheel, keys and tap-zone
  // steps set it to.
  const touchingRef = useRef(false);
  const releasedAtRef = useRef(-Infinity);
  // Keys of the breaks already behind the current flick (see onTouchEnd).
  const breaksBehindRef = useRef<Set<string>>(new Set());
  // The page a freshly-opened chapter should land on: 0 = top (a new chapter
  // always starts at the top, never inheriting the previous chapter's scroll),
  // or the resume page when re-opening a partially-read chapter.
  const resumePageRef = useRef(0);
  // Set when paging BACK past a chapter's first page: the previous chapter must
  // open on its last page, the way scrolling up in continuous mode arrives at
  // the bottom of the chapter above — not at its first page or its saved spot.
  const openAtEndRef = useRef(false);

  const persistSettings = useCallback((next: ReaderSettings) => {
    setSettings(next);
    try { localStorage.setItem(SETTINGS_KEY, JSON.stringify(next)); } catch { /* private mode */ }
  }, []);

  // ── Current chapter + navigable set ───────────────────────────────────
  const chapter = useMemo(() => {
    if (!chapters || chapterNumber == null) return null;
    return chapters.chapters.find((c) => c.number === chapterNumber) ?? null;
  }, [chapters, chapterNumber]);

  // Every chapter with a number is navigable now: downloaded ones read from the
  // archive, and not-yet-downloaded ones stream live from the source.
  const readableChapters = useMemo(
    () => (chapters?.chapters ?? []).filter((c) => c.number != null),
    [chapters],
  );

  const previewChapter = useMemo(
    () => previewOrder?.find((c) => c.index === previewChapterIndex) ?? null,
    [previewOrder, previewChapterIndex],
  );
  const chapterLabel = isPreview
    ? (previewChapter?.name || `Chapter ${previewChapterIndex + 1}`)
    : chapter ? (chapter.name || `Chapter ${chapter.number}`) : "";

  useEffect(() => { chaptersRef.current = chapters; }, [chapters]);

  /** The chapter list, re-read once ours is older than CHAPTER_STATE_TTL_MS, so
   *  each chapter opens from wherever is fastest NOW: its downloaded archive if
   *  it has one by now, a live stream if it doesn't (any more). */
  const freshChapters = useCallback(async (): Promise<ReaderChapters | null> => {
    if (!seriesId) return null;
    const cur = chaptersRef.current;
    if (cur && Date.now() - chaptersAtRef.current < CHAPTER_STATE_TTL_MS) return cur;
    try {
      const ch = await readerService.getChapters(seriesId);
      chaptersAtRef.current = Date.now();
      chaptersRef.current = ch;
      setChapters(ch);
      return ch;
    } catch (e) {
      if (cur) return cur; // keep reading on what we had
      throw e;
    }
  }, [seriesId]);

  /** True when the chapter after `num` has to be streamed live (the slow path). */
  const nextStreamsAfter = useCallback((num: number | null): boolean => {
    const list = (chaptersRef.current?.chapters ?? []).filter((c) => c.number != null);
    const i = list.findIndex((c) => c.number === num);
    const next = i >= 0 ? list[i + 1] : undefined;
    return !!next && !next.locked && !next.filename;
  }, []);

  // ── Segment builders (used for the appended chapters in infinite scroll) ──
  const buildLibrarySeg = useCallback(async (num: number): Promise<Segment | null> => {
    if (!seriesId) return null;
    const ch = await freshChapters();
    const target = ch?.chapters.find((c) => c.number === num);
    if (!target) return null;
    const name = target.name || `Chapter ${num}`;
    // Don't roll a locked chapter into the scroll — but say it's locked, so the
    // caller stops there instead of reporting a failed load.
    const locked: Segment = { key: `lib:${num}`, chapterNumber: num, previewIndex: null, name, pageCount: 0, streaming: true, filename: null, pages: null, locked: true };
    if (target.locked) return locked;
    if (target.filename) {
      // A downloaded file that can't be opened (removed, unreadable archive)
      // streams the chapter instead of stalling infinite scroll on an error.
      const ci = await readerService.getChapterInfo(seriesId, target.filename).catch(() => null);
      if (ci && ci.pageCount > 0) {
        return { key: `lib:${num}`, chapterNumber: num, previewIndex: null, name, pageCount: ci.pageCount, streaming: false, filename: target.filename, pages: ci.pages };
      }
    }
    const sp = await readerService.streamPages(seriesId, num);
    if (sp.locked) return locked;
    return { key: `lib:${num}`, chapterNumber: num, previewIndex: null, name, pageCount: sp.pageCount, streaming: true, filename: null, pages: null };
  }, [seriesId, freshChapters]);

  const buildPreviewSeg = useCallback(async (idx: number): Promise<Segment | null> => {
    if (!mihonId) return null;
    const meta = previewOrder?.find((c) => c.index === idx);
    const sp = await readerService.getPreviewPages(mihonId, idx);
    return { key: `pv:${idx}`, chapterNumber: null, previewIndex: idx, name: meta?.name || `Chapter ${idx + 1}`, pageCount: sp.pageCount, streaming: false, filename: null, pages: null };
  }, [mihonId, previewOrder]);

  // Keep the auto-clear ref current, and remember once we've streamed/previewed.
  useEffect(() => { autoClearCacheRef.current = settings.autoClearCache; }, [settings.autoClearCache]);
  useEffect(() => { if (isPreview || streaming) usedStreamRef.current = true; }, [isPreview, streaming]);
  // On reader exit (unmount) clear the server's streamed-page cache — but only if
  // we actually streamed/previewed pages (downloaded library reads don't use it).
  useEffect(() => () => {
    if (autoClearCacheRef.current && usedStreamRef.current) {
      readerService.clearStreamCache().catch(() => {});
    }
  }, []);

  // ── Data loading (the opening chapter) ────────────────────────────────
  useEffect(() => {
    let cancelled = false;
    const load = async () => {
      setLoading(true);
      setError(null);
      setFailedPages(new Set());
      setPageRetry({});
      setCurrentPage(0);
      resumePageRef.current = 0;
      setInfo(null);
      setStreaming(false);
      setStreamLocked(false);
      setDetectedMode(null);
      stripGenRef.current += 1;
      // The new strip starts at the top. Measured against the OLD chapter's
      // scroll position, that jump read as the reader scrolling up and pulled
      // the chapter just finished in above the one being opened.
      lastScrollTopRef.current = 0;
      appendLockRef.current = false;
      prependLockRef.current = false;
      setAppending(false);
      setPrepending(false);
      setAppended([]);
      setPrepended([]);
      setPrimaryHidden(false);
      // A fresh strip starts with every break at full height again — a key
      // collapsed in the last one would otherwise arrive pre-shrunk, possibly
      // right under the reader.
      setCollapsedDividers(new Set());
      pruneAnchorRef.current = null;
      setActiveSegIndex(0);
      activeSegIndexRef.current = 0;
      appendStoppedRef.current = false;
      prependStoppedRef.current = false;
      appendFailuresRef.current = 0;
      prependFailuresRef.current = 0;
      appendRetryAtRef.current = 0;
      prependRetryAtRef.current = 0;
      setAppendFailed(false);
      setAppendLocked(null);
      prependAdjustRef.current = null;
      progressArmedAtRef.current = Date.now() + 1200;
      loadedDimsRef.current.clear();
      markedReadRef.current = new Set();
      try {
        if (isPreview && mihonId) {
          let order = previewOrder;
          if (!order) {
            const list = await readerService.getPreviewChapters(mihonId);
            if (cancelled) return;
            const hasNumbers = list.chapters.some((c) => c.number != null);
            order = hasNumbers
              ? [...list.chapters].sort((a, b) => (a.number ?? 0) - (b.number ?? 0))
              : [...list.chapters].reverse();
            setPreviewOrder(order);
          }
          let idx = previewChapterIndex;
          if (idx < 0) {
            idx = order[0]?.index ?? 0;
            setPreviewChapterIndex(idx);
            return; // effect re-runs with the resolved index
          }
          const pages = await readerService.getPreviewPages(mihonId, idx);
          if (cancelled) return;
          setPageCount(pages.pageCount);
        } else if (seriesId && chapterNumber != null) {
          const ch = await freshChapters();
          if (cancelled) return;
          const target = ch?.chapters.find((c) => c.number === chapterNumber);
          if (!target) {
            setError("Chapter not found.");
            setLoading(false);
            return;
          }
          if (target.locked) {
            // Paid/locked — show the purchase screen instead of streaming pages.
            try {
              setSeriesModeOverride((localStorage.getItem(seriesModeKey(seriesId)) as ReaderMode) || null);
            } catch { /* ignore */ }
            setLoading(false);
            return;
          }
          // Downloaded: read the archive. If its file can't be opened (removed,
          // unreadable), stream the chapter instead of failing the open.
          const ci = target.filename
            ? await readerService.getChapterInfo(seriesId, target.filename).catch(() => null)
            : null;
          if (cancelled) return;
          if (!ci || ci.pageCount <= 0) {
            // Not downloaded yet — stream it live from the source so it can be
            // read right away (e.g. while its download is still in the queue).
            //
            // Re-pull it from the source on every open rather than accepting the
            // server's 30-minute page-list cache. An undownloaded chapter is not a
            // fixed object: the source adds pages to a chapter posted early, swaps
            // in a better scan, or fixes a broken upload, and a source that was
            // failing when it was first opened may be serving properly now. Re-
            // opening is the user asking for it again, so it should be the live
            // chapter — a downloaded one is immutable and keeps reading from disk.
            //
            // Only the page list is refetched here; the images are still served
            // from the browser's own cache, so a reopen doesn't re-download pages
            // that genuinely didn't change.
            setStreaming(true);
            setStreamVersion(0);
            const streamKey = `${seriesId}:${chapterNumber}`;
            const alreadyFresh = freshStreamRef.current === streamKey;
            freshStreamRef.current = null;
            const sp = await readerService.streamPages(seriesId, chapterNumber, !alreadyFresh);
            if (cancelled) return;
            setStreamSource(sp.source ?? null);
            setStreamSourceCount(sp.sourceCount ?? 0);
            if (sp.locked) {
              // A source actually SAID "requires purchase". Show the buy screen
              // (and the 3s poll picks it up once purchased / turned free).
              setStreaming(false);
              setStreamLocked(true);
              setLoading(false);
              return;
            }
            if (sp.pageCount <= 0) {
              // No pages, but no paywall evidence either — a failed read, and it
              // must NOT be reported as paid. The server is careful to keep these
              // apart (it sets `locked` only when a source said so, precisely
              // because "no pages arrived" also covers a timeout, a Cloudflare
              // challenge, or the extension host restarting mid-read); treating
              // the two the same here threw that distinction away and told people
              // to go buy a chapter that is free.
              setStreaming(false);
              setError(
                "No pages came back for this chapter. No source reported it as paid, so this is " +
                "usually the source having a bad moment — try again in a minute.",
              );
              setLoading(false);
              return;
            }
            setPageCount(sp.pageCount);
            if (target.progress > 0 && target.progress < 1 && sp.pageCount > 0) {
              const resume = resumePage(target.progress, sp.pageCount);
              setCurrentPage(resume);
              resumePageRef.current = resume;
            }
          } else {
            setStreaming(false);
            setInfo(ci);
            setPageCount(ci.pageCount);
            // Resume where the user left off (not at 100%)
            if (target.progress > 0 && target.progress < 1 && ci.pageCount > 0) {
              const resume = resumePage(target.progress, ci.pageCount);
              setCurrentPage(resume);
              resumePageRef.current = resume;
            }
          }
          try {
            setSeriesModeOverride((localStorage.getItem(seriesModeKey(seriesId)) as ReaderMode) || null);
          } catch { /* ignore */ }
        } else {
          setError("Missing reader parameters.");
        }
      } catch (e) {
        if (!cancelled) setError(e instanceof Error ? e.message : "Failed to load chapter.");
      } finally {
        if (!cancelled) setLoading(false);
      }
    };
    void load();
    return () => { cancelled = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isPreview, mihonId, seriesId, chapterNumber, previewChapterIndex, reloadNonce]);

  // Locked-chapter unlock detection, event-driven: the purchase happens in the
  // tab the Buy button opened, so the moment that matters is when THIS tab
  // regains focus — check immediately then. A manual "Check again" button gives
  // certainty, and a lazy 60s heartbeat covers purchases made on another device
  // and chapters turning free with time. Checks never overlap and are spaced at
  // least a few seconds apart, so the source isn't hammered.
  const unlockCheckStateRef = useRef({ inFlight: false, last: 0 });
  const manualUnlockCheckRef = useRef<(() => void) | null>(null);
  const [unlockChecking, setUnlockChecking] = useState(false);
  useEffect(() => {
    const showingLocked = !!chapter?.locked || streamLocked;
    if (isPreview || !seriesId || chapterNumber == null || !showingLocked) return;
    let cancelled = false;
    let timer: number | undefined;

    const runCheck = async (minGapMs: number) => {
      const st = unlockCheckStateRef.current;
      const now = Date.now();
      if (st.inFlight || now - st.last < minGapMs) return;
      st.inFlight = true;
      st.last = now;
      setUnlockChecking(true);
      try {
        // Force a fresh source fetch, chapter list included: a coin-gated chapter
        // is absent from the source's listing until it is owned, so the listing
        // is exactly what has to be re-read. This is the only caller that pays
        // for that — see readerService.streamPages.
        const sp = await readerService.streamPages(seriesId, chapterNumber, true, true);
        if (cancelled) return;
        if (!sp.locked && sp.pageCount > 0) {
          // This call already pulled fresh pages; tell the reload it's about to
          // trigger not to pull them again.
          freshStreamRef.current = `${seriesId}:${chapterNumber}`;
          setLoading(true);
          setStreamLocked(false);
          setChapters((prev) => prev && {
            ...prev,
            chapters: prev.chapters.map((c) => c.number === chapterNumber ? { ...c, locked: false } : c),
          });
          setReloadNonce((n) => n + 1);
        }
      } catch { /* still locked */ }
      finally {
        st.inFlight = false;
        if (!cancelled) setUnlockChecking(false);
      }
    };

    manualUnlockCheckRef.current = () => void runCheck(1000);

    // Returning to this tab after buying → check right away (small gap guard
    // absorbs the focus+visibilitychange double-fire).
    const onReturn = () => {
      if (document.visibilityState === "visible") void runCheck(4000);
    };
    window.addEventListener("focus", onReturn);
    document.addEventListener("visibilitychange", onReturn);

    // One early check (the chapter may already be owned), then a 60s heartbeat.
    const loop = async () => {
      if (cancelled) return;
      await runCheck(0);
      if (!cancelled) timer = window.setTimeout(() => void loop(), 60000);
    };
    timer = window.setTimeout(() => void loop(), 3000);

    return () => {
      cancelled = true;
      if (timer) window.clearTimeout(timer);
      window.removeEventListener("focus", onReturn);
      document.removeEventListener("visibilitychange", onReturn);
      manualUnlockCheckRef.current = null;
    };
  }, [isPreview, seriesId, chapterNumber, chapter?.locked, streamLocked]);

  // Auto-buy: a paid chapter that is ON SCREEN (opened, scrolled or stepped
  // into — never a prefetch) is bought on the source when auto-buy is on for
  // the series or the account. The server decides whether it is on and, when
  // it can't buy, says which requirement failed; that shows on the purchase
  // screen. Bought → the same reload a manual unlock gets.
  const [autoBuy, setAutoBuy] = useState<{ key: string; state: "buying" | "failed"; message?: string } | null>(null);
  const showingLockedNow = !!chapter?.locked || streamLocked;
  useEffect(() => {
    if (isPreview || !seriesId || chapterNumber == null || !showingLockedNow) return;
    const key = `${seriesId}:${chapterNumber}`;
    let cancelled = false;
    let timer: number | undefined;
    const finish = (r: AutoBuyResult) => {
      if (cancelled) return;
      if (r.status === "bought") {
        setAutoBuy(null);
        setLoading(true);
        setStreamLocked(false);
        setChapters((prev) => prev && {
          ...prev,
          chapters: prev.chapters.map((c) => c.number === chapterNumber ? { ...c, locked: false } : c),
        });
        setReloadNonce((n) => n + 1);
      } else if (r.status === "failed") {
        setAutoBuy({ key, state: "failed", message: r.message ?? undefined });
      } else {
        setAutoBuy(null);
      }
    };
    const poll = async () => {
      if (cancelled) return;
      try {
        const r = await readerService.autoBuyStatus(seriesId, chapterNumber);
        if (r.status === "running") { timer = window.setTimeout(() => void poll(), 2500); return; }
        finish(r);
      } catch {
        if (!cancelled) timer = window.setTimeout(() => void poll(), 5000);
      }
    };
    void (async () => {
      try {
        const r = await readerService.startAutoBuy(seriesId, chapterNumber);
        if (cancelled) return;
        if (r.status === "running") {
          setAutoBuy({ key, state: "buying" });
          timer = window.setTimeout(() => void poll(), 2500);
        } else finish(r);
      } catch { /* an older server: the manual screen stands */ }
    })();
    return () => {
      cancelled = true;
      if (timer) window.clearTimeout(timer);
      setAutoBuy(null);
    };
  }, [isPreview, seriesId, chapterNumber, showingLockedNow]);

  // ── Mode resolution ───────────────────────────────────────────────────
  const resolvedMode: Exclude<ReaderMode, "auto"> = useMemo(() => {
    const chosen = seriesModeOverride ?? settings.mode;
    if (chosen !== "auto") return chosen;
    // Library: server-computed suggestion from the ACTUAL archive page
    // dimensions. This measurement is authoritative — a series whose pages are
    // discrete, similar-sized pages reads as paged even if its type label says
    // manhwa/manhua. (The type label is only a fallback below, when nothing has
    // been measured yet.)
    if (info) {
      if (info.suggestedMode === "webtoon") return "webtoon";
      if (info.suggestedMode === "longstrip") return "longstrip";
      // Measured as paged: honor it. Japanese manga reads right-to-left.
      const type = (chapters?.type ?? "").toLowerCase();
      if (type.includes("manga") && !type.includes("manhwa") && !type.includes("manhua"))
        return "paged-rtl";
      return "paged";
    }
    // Preview/stream: decided from image natural sizes as they load.
    if (detectedMode === "webtoon") return "webtoon";
    if (detectedMode === "longstrip") return "longstrip";
    // A measured "paged" result is authoritative here too — don't let the type
    // label below flip a discrete-page series back to a scroll.
    const st = (chapters?.type ?? "").toLowerCase();
    if (detectedMode === "paged")
      return st.includes("manga") && !st.includes("manhwa") && !st.includes("manhua") ? "paged-rtl" : "paged";
    // Nothing measured yet: fall back to the type label so a streamed
    // manhwa/manhua/webtoon starts scrolling immediately (a later measurement
    // can still correct it).
    if (streaming && (st.includes("manhwa") || st.includes("manhua") || st.includes("webtoon")))
      return "webtoon";
    return "paged";
  }, [settings.mode, seriesModeOverride, info, detectedMode, chapters, streaming]);

  const isContinuous = resolvedMode === "webtoon" || resolvedMode === "longstrip" || resolvedMode === "vertical";
  const isRtl = resolvedMode === "paged-rtl";

  // ── Segments (opening chapter + appended chapters) ────────────────────
  const primarySeg: Segment = useMemo(() => ({
    key: "primary",
    chapterNumber: isPreview ? null : chapterNumber,
    previewIndex: isPreview ? previewChapterIndex : null,
    name: chapterLabel,
    pageCount,
    streaming,
    filename: chapter?.filename ?? null,
    pages: info?.pages ?? null,
  }), [isPreview, chapterNumber, previewChapterIndex, chapterLabel, pageCount, streaming, chapter, info]);

  const segments = useMemo(
    () => (primaryHidden ? [...prepended, ...appended] : [...prepended, primarySeg, ...appended]),
    [prepended, primarySeg, appended, primaryHidden],
  );
  const segOffsets = useMemo(() => {
    const offs: number[] = [];
    let acc = 0;
    for (const s of segments) { offs.push(acc); acc += s.pageCount; }
    return offs;
  }, [segments]);
  const totalPages = useMemo(() => segments.reduce((a, s) => a + s.pageCount, 0), [segments]);

  const activeSeg = segments[activeSegIndex] ?? primarySeg;
  const activeChapterNumber = isContinuous ? activeSeg.chapterNumber : chapterNumber;
  const activeChapterObj = useMemo(
    () => (activeChapterNumber == null ? null : chapters?.chapters.find((c) => c.number === activeChapterNumber) ?? null),
    [chapters, activeChapterNumber],
  );
  // Page count / label the chrome (slider, counter, title) reflects.
  const activePageCount = isContinuous ? activeSeg.pageCount : pageCount;
  const activeLabel = isContinuous ? activeSeg.name : chapterLabel;

  // Global page index in view — used to keep only nearby images mounted so a long
  // infinite scroll can't pile up decoded bitmaps and choke the browser. Pages
  // outside the window render as empty (height-preserving) boxes and reload from
  // the server cache instantly when scrolled back to.
  const activeGi = (segOffsets[activeSegIndex] ?? 0) + currentPage;
  const IMAGE_WINDOW = 30;

  // Preview smart detection: after enough images report natural sizes, classify.
  const onImageLoaded = useCallback((gi: number, w: number, h: number) => {
    // Always record real dimensions so the page box can match the image exactly
    // (prevents gaps between pages in continuous mode).
    if (w > 0 && h > 0) loadedDimsRef.current.set(gi, { w, h });
    // A page's placeholder box (aspect-ratio: auto / minHeight: 70vh) gets
    // replaced with its real (possibly much shorter) aspect ratio the moment
    // this image loads — a direct DOM mutation, not a React re-render, so it
    // never fires a 'scroll' event. The continuous-mode page tracker below
    // only recomputes on scroll, so if a late-loading page shrinks after the
    // reader has already stopped scrolling (most likely right at the very
    // last page), the tracked position can go stale and never reach "read".
    // Nudge the tracker to recompute against the now-correct layout.
    if (isContinuous) scrollRef.current?.dispatchEvent(new Event("scroll"));
    // Once webtoon/longstrip is detected, that's a confident, final verdict —
    // stop re-checking. But an early "paged" read is NOT final: some webtoons
    // open with a few normal-shaped establishing panels before the strip-cut
    // pages that would actually flag it, so a decision made from only the
    // first few loaded images can be wrong. Keep re-evaluating as more pages
    // load so it can still upgrade to webtoon/longstrip once real evidence
    // shows up, instead of staying stuck on paged for the whole chapter.
    if ((!isPreview && !streaming) || detectedMode === "webtoon" || detectedMode === "longstrip") return;
    const dims = [...loadedDimsRef.current.values()];
    // Mirrors the server-side rule (ReaderService): tall panels are native
    // webtoon artwork; short wide slivers are off-cuts left by slicing a long
    // strip into "pages", and enough of either means the chapter must be read
    // as a continuous, width-matched strip rather than page-by-page.
    if (dims.length >= Math.min(6, pageCount)) {
      const strips = dims.filter((d) => d.w > 0 && d.h / d.w >= 3).length;
      const slivers = dims.filter((d) => d.w > 0 && d.h / d.w <= 0.5).length;
      // ≥2.0 (not 1.6): ordinary paged comics include portrait pages up to ~1.9×,
      // so a lower bar misreads a paged series (e.g. "The Exiled Prince of
      // Auto-Crafting") as a webtoon. Mirrors the server's TallAspectThreshold.
      const tall = dims.filter((d) => d.w > 0 && d.h / d.w >= 2.0).length;
      if (strips * 2 >= dims.length) setDetectedMode("webtoon");
      else if (tall * 5 >= dims.length * 4) setDetectedMode("webtoon");
      // `tall` (≥2×), not `strips` (≥3×): a handful of 2–3× pages mixed into an
      // otherwise normal chapter used to fall through to paged, which squeezes
      // those pages down to fit a single screen. Sliver detection is untouched.
      else if (tall + slivers > 4) setDetectedMode("longstrip");
      else setDetectedMode("paged");
    }
  }, [isPreview, streaming, detectedMode, pageCount, isContinuous]);

  // ── Page URLs / aspect ────────────────────────────────────────────────
  const segPageUrl = useCallback((seg: Segment, i: number): string => {
    if (isPreview && mihonId && seg.previewIndex != null) return readerService.previewPageUrl(mihonId, seg.previewIndex, i);
    if (seg.streaming && seriesId && seg.chapterNumber != null)
      return readerService.streamPageUrl(seriesId, seg.chapterNumber, i, seg.key === "primary" ? streamVersion : 0);
    if (seriesId && seg.filename) return readerService.pageUrl(seriesId, seg.filename, i);
    return "";
  }, [isPreview, mihonId, seriesId, streamVersion]);

  /** Reserve a page box's real height up front so scroll tracking is correct before images load. */
  const segPageAspect = useCallback((seg: Segment, gi: number, i: number): React.CSSProperties => {
    // Once an image has loaded, match its exact decoded ratio — server-measured
    // dims can differ by a pixel and streamed pages have none, either of which
    // leaves a gap below the image in continuous mode.
    const loaded = loadedDimsRef.current.get(gi);
    if (loaded?.w && loaded?.h) return { aspectRatio: `${loaded.w} / ${loaded.h}` };
    const dims = seg.pages?.find((p) => p.index === i);
    if (dims?.width && dims?.height) return { aspectRatio: `${dims.width} / ${dims.height}` };
    return { minHeight: "70vh" };
  }, []);

  // Paged mode reads only the primary chapter.
  const pageUrl = useCallback((i: number): string => {
    if (isPreview && mihonId) return readerService.previewPageUrl(mihonId, previewChapterIndex, i);
    if (streaming && seriesId && chapterNumber != null) return readerService.streamPageUrl(seriesId, chapterNumber, i, streamVersion);
    if (seriesId && chapter?.filename) return readerService.pageUrl(seriesId, chapter.filename, i);
    return "";
  }, [isPreview, mihonId, previewChapterIndex, streaming, seriesId, chapterNumber, chapter, streamVersion]);

  // "Switch source": reload the chapter being read from the next source that
  // has it (each press moves one further down the list), for a broken or poor
  // upload. Streamed chapters only; a downloaded one reads from its file.
  const switchSource = useCallback(async () => {
    if (!seriesId || chapterNumber == null || switchingSource) return;
    setSwitchingSource(true);
    try {
      const sp = await readerService.streamPages(seriesId, chapterNumber, false, false, true);
      if (sp.pageCount <= 0) {
        toast.error("No other source could load this chapter right now.");
        return;
      }
      loadedDimsRef.current.clear();
      setPageCount(sp.pageCount);
      setCurrentPage((p) => Math.min(p, sp.pageCount - 1));
      setStreamSourceCount(sp.sourceCount ?? 0);
      setStreamVersion((v) => v + 1);
      if (sp.source && sp.source !== streamSource) toast.success(`Now reading from ${sp.source}`);
      else toast.info("No other source could load it; still on the same one.");
      setStreamSource(sp.source ?? null);
    } catch {
      toast.error("Couldn't switch source.");
    } finally {
      setSwitchingSource(false);
    }
  }, [seriesId, chapterNumber, switchingSource, streamSource]);

  // ── Progress reporting (library only) ─────────────────────────────────
  const reportProgressFor = useCallback((chapNum: number | null, filename: string | null, page0: number, total: number) => {
    if (isPreview || !seriesId || chapNum == null || total === 0) return;
    const page1 = page0 + 1;
    const key = String(chapNum);
    if (page1 < total) readBeforeEndRef.current.add(key); // even during the churn below
    // Ignore the position churn right after a chapter opens (layout + resume jump).
    if (Date.now() < progressArmedAtRef.current) return;

    const last = progressSentRef.current;
    if (last.key === key && last.page === page1) return; // position unchanged

    const now = Date.now();
    const atEnd = page1 >= total;
    const completes = settings.autoMarkRead && atEnd && (total === 1 || readBeforeEndRef.current.has(key));
    // Rate-limit writes within a chapter so scrolling (either direction) doesn't
    // spam; the end is always reported so completion isn't missed.
    // A skipped position is sent once the window closes: dropping it outright
    // left the saved position pages behind wherever a quick scroll stopped.
    // (A pending one is always for last.key; another chapter's is left to send.)
    if (last.key === key) window.clearTimeout(progressTrailRef.current);
    if (last.key === key && !atEnd && now - last.at < 800) {
      progressTrailRef.current = window.setTimeout(
        () => reportProgressFor(chapNum, filename, page0, total), 800 - (now - last.at));
      return;
    }
    progressSentRef.current = { key, page: page1, at: now };

    const progress = Math.min(1, page1 / total);
    // Reflect the live position both ways; completion stays sticky, and a
    // completed chapter keeps its 100% (mirrors the server-side guard).
    setChapters((prev) => prev && {
      ...prev,
      chapters: prev.chapters.map((c) => c.number === chapNum
        ? { ...c, progress: c.isCompleted ? c.progress : progress, isCompleted: c.isCompleted || completes }
        : c),
    });
    if (completes) markedReadRef.current.add(chapNum);
    // The setting travels with it: the server used to complete the chapter at
    // the last page whatever it said (review finding 52).
    void readerService.setProgress(seriesId, chapNum, page1, total, filename ?? undefined, completes)
      .catch(() => { /* transient */ });
  }, [isPreview, seriesId, settings.autoMarkRead]);

  // Paged: report against the (single) primary chapter. Skip the transition
  // screen (index === pageCount), which isn't a real page.
  useEffect(() => {
    if (isContinuous || currentPage >= pageCount) return;
    // Double page: the right-hand page of the spread, as Hub reports it. The
    // left one never reached the last page of an even-length chapter, so it
    // was never marked read (review finding 51).
    const shown = resolvedMode === "double" ? Math.min(currentPage + 1, pageCount - 1) : currentPage;
    reportProgressFor(chapterNumber, streaming ? null : chapter?.filename ?? null, shown, pageCount);
  }, [isContinuous, currentPage, chapterNumber, chapter, pageCount, reportProgressFor, streaming, resolvedMode]);

  // Continuous: report against whichever appended chapter is on screen.
  useEffect(() => {
    if (!isContinuous) return;
    const seg = segments[activeSegIndex];
    if (!seg) return;
    reportProgressFor(seg.chapterNumber, seg.filename, currentPage, seg.pageCount);
  }, [isContinuous, activeSegIndex, currentPage, segments, reportProgressFor]);

  // The brief chapter-name pill at the top. Its timer lives in a ref, not in an
  // effect cleanup: the effect below clears openingLabel, which re-ran it and
  // cancelled its own timer, so the pill used to stay up until the next
  // chapter change instead of for two seconds.
  const flashArrived = useCallback((label: string) => {
    setArrivedLabel(label);
    if (arrivedTimerRef.current != null) window.clearTimeout(arrivedTimerRef.current);
    arrivedTimerRef.current = window.setTimeout(() => {
      arrivedTimerRef.current = null;
      setArrivedLabel(null);
    }, 2000);
  }, []);
  useEffect(() => () => {
    if (arrivedTimerRef.current != null) window.clearTimeout(arrivedTimerRef.current);
  }, []);

  // Once the new chapter's pages are ready, swap the "Opening…" overlay for a
  // brief confirmation banner so the switch is never ambiguous.
  useEffect(() => {
    if (loading || !openingLabel) return;
    flashArrived(openingLabel);
    setOpeningLabel(null);
  }, [loading, openingLabel, flashArrived]);

  // The same pill when the continuous strip scrolls from one chapter into
  // another, so a new chapter announces itself even to someone moving too fast
  // to read the break. Keyed on the chapter, not the segment index, which
  // shifts under prepends and prunes without the reader moving. A fresh load
  // starts over, so opening a chapter isn't announced twice.
  const crossedFromRef = useRef<string | null>(null);
  const activeSegId = `${activeSeg.key}:${activeSeg.chapterNumber ?? activeSeg.previewIndex}`;
  useEffect(() => {
    if (!isContinuous || loading) { crossedFromRef.current = null; return; }
    const from = crossedFromRef.current;
    crossedFromRef.current = activeSegId;
    if (from != null && from !== activeSegId && activeSeg.name) flashArrived(activeSeg.name);
  }, [isContinuous, loading, activeSegId, activeSeg.name, flashArrived]);

  // ── Navigation ────────────────────────────────────────────────────────
  const step = resolvedMode === "double" ? 2 : 1;

  /** True when another chapter exists relative to a given segment's chapter. */
  const chapterExistsFrom = useCallback((seg: Segment, direction: 1 | -1): boolean => {
    if (isPreview) {
      if (!previewOrder) return false;
      const pos = previewOrder.findIndex((c) => c.index === seg.previewIndex);
      return pos >= 0 && !!previewOrder[pos + direction];
    }
    const idx = readableChapters.findIndex((c) => c.number === seg.chapterNumber);
    return idx >= 0 && !!readableChapters[idx + direction];
  }, [isPreview, previewOrder, readableChapters]);

  const hasChapter = useCallback((direction: 1 | -1): boolean => chapterExistsFrom(primarySeg, direction),
    [chapterExistsFrom, primarySeg]);

  /** Display name of the chapter that follows a given segment's chapter, if any. */
  const chapterNameAfter = useCallback((seg: Segment): string | null => {
    if (isPreview) {
      const pos = previewOrder?.findIndex((c) => c.index === seg.previewIndex) ?? -1;
      const nx = pos >= 0 ? previewOrder?.[pos + 1] : undefined;
      return nx ? (nx.name || `Chapter ${nx.index + 1}`) : null;
    }
    const idx = readableChapters.findIndex((c) => c.number === seg.chapterNumber);
    const nx = idx >= 0 ? readableChapters[idx + 1] : undefined;
    return nx ? (nx.name || `Chapter ${nx.number}`) : null;
  }, [isPreview, previewOrder, readableChapters]);

  // What the "current · up next" block reports, following the chapter on screen.
  const nextChapterName = useMemo(() => chapterNameAfter(activeSeg), [chapterNameAfter, activeSeg]);

  // Navigation is relative to the chapter actually ON SCREEN: with infinite
  // scroll the reader may be several chapters past the one it opened on, and
  // next/prev must move from there, not from the opening chapter.
  const goToChapter = useCallback((direction: 1 | -1) => {
    if (isPreview) {
      if (!previewOrder) return;
      const refIdx = isContinuous ? (activeSeg.previewIndex ?? previewChapterIndex) : previewChapterIndex;
      const pos = previewOrder.findIndex((c) => c.index === refIdx);
      const next = previewOrder[pos + direction];
      if (!next) {
        toast.info(direction > 0 ? "No next chapter." : "This is the first chapter.");
        return;
      }
      // Already loaded as a segment (infinite scroll) — just scroll to it.
      if (isContinuous) {
        const k = segments.findIndex((s) => s.previewIndex === next.index);
        if (k >= 0) { pageRefs.current.get(segOffsets[k] ?? 0)?.scrollIntoView(); return; }
      }
      setOpeningLabel(next.name || `Chapter ${next.index + 1}`);
      setPreviewChapterIndex(next.index);
      return;
    }
    if (!chapters || chapterNumber == null) return;
    const refNumber = isContinuous ? (activeSeg.chapterNumber ?? chapterNumber) : chapterNumber;
    const idx = readableChapters.findIndex((c) => c.number === refNumber);
    const next = readableChapters[idx + direction];
    if (!next) {
      toast.info(direction > 0 ? "That was the last chapter." : "This is the first chapter.");
      return;
    }
    // Already loaded as a segment (infinite scroll) — just scroll to it.
    if (isContinuous) {
      const k = segments.findIndex((s) => s.chapterNumber === next.number);
      if (k >= 0) { pageRefs.current.get(segOffsets[k] ?? 0)?.scrollIntoView(); return; }
    }
    setOpeningLabel(next.name || `Chapter ${next.number}`);
    setChapterNumber(next.number);
  }, [isPreview, previewOrder, previewChapterIndex, chapters, chapterNumber, readableChapters, isContinuous, activeSeg, segments, segOffsets]);

  const advance = useCallback((dir: 1 | -1) => {
    // Chapter switching must happen here, not inside the setState updater —
    // React may invoke updaters twice, which would skip a chapter.
    if (dir > 0) {
      if (currentPage >= pageCount) {
        // On the transition screen — one more click enters the next chapter.
        if (hasChapter(1)) goToChapter(1);
        return;
      }
      if (currentPage + step >= pageCount) {
        // Reached the last page. With the transition screen on, land on it (an
        // extra "page" at index pageCount); otherwise jump straight to the next.
        if (!settings.chapterTransition) { if (hasChapter(1)) goToChapter(1); }
        else setCurrentPage(pageCount);
        return;
      }
      setCurrentPage((p) => Math.min(pageCount - 1, p + step));
      return;
    }
    // Backward from the first page steps into the previous chapter, landing on
    // its last page — the mirror of the forward case above, and what continuous
    // mode does when you scroll up past a chapter's first page.
    if (currentPage <= 0) {
      if (hasChapter(-1)) {
        openAtEndRef.current = true;
        goToChapter(-1);
      }
      return;
    }
    // Backward — from the transition screen this returns to the last page.
    setCurrentPage((p) => Math.max(0, Math.min(pageCount, p) - step));
  }, [currentPage, pageCount, step, settings.chapterTransition, hasChapter, goToChapter]);

  // Honour openAtEndRef once the previous chapter has loaded. Runs after the
  // loader's own resume placement, so it wins. Cleared on failure too, so a
  // stale intent can't reposition some later, unrelated open.
  useEffect(() => {
    if (!openAtEndRef.current || loading) return;
    if (error || isContinuous || pageCount <= 0) {
      openAtEndRef.current = false;
      return;
    }
    openAtEndRef.current = false;
    const last = Math.floor((pageCount - 1) / step) * step;
    resumePageRef.current = last;
    setCurrentPage(last);
  }, [loading, error, isContinuous, pageCount, step]);

  // Paged mode holds one chapter on screen, so the server's streamed-page cache
  // only needs the chapter being read and its neighbours — the previous one so
  // stepping back is instant, the next one because it is prefetched. Everything
  // older is dropped as the reader moves rather than lingering until the byte
  // budget evicts it. Continuous mode keeps its own ±CHAPTER_WINDOW in the DOM.
  const lastTrimRef = useRef("");
  useEffect(() => {
    if (isPreview || isContinuous || loading || chapterNumber == null || !seriesId) return;
    const idx = readableChapters.findIndex((c) => c.number === chapterNumber);
    if (idx < 0) return;
    const keep = [idx - 1, idx, idx + 1]
      .map((i) => readableChapters[i]?.number)
      .filter((n): n is number => n != null);
    const sig = `${seriesId}:${keep.join(",")}`;
    if (lastTrimRef.current === sig) return;
    lastTrimRef.current = sig;
    readerService.trimStreamCache(seriesId, keep).catch(() => { /* best effort */ });
  }, [isPreview, isContinuous, loading, chapterNumber, seriesId, readableChapters]);

  // Paged mode has no strip to append into, so the NEXT chapter is resolved a
  // few pages before the end instead (the Hub's ReaderViewModel.prefetchChapter)
  // and its first pages are warmed, making the chapter turn near-instant: two
  // pages out for a downloaded chapter, six for one that must be streamed.
  // Nothing is fetched for a reader who stops before then.
  const prefetchedNextRef = useRef<string | null>(null);
  useEffect(() => {
    if (isPreview || isContinuous || loading || error || !seriesId || chapterNumber == null || pageCount <= 0) return;
    const idx = readableChapters.findIndex((c) => c.number === chapterNumber);
    const nextNum = idx >= 0 ? readableChapters[idx + 1]?.number : null;
    if (nextNum == null) return;
    const ahead = nextStreamsAfter(chapterNumber) ? PREFETCH_PAGES_STREAM : PREFETCH_PAGES;
    if (pageCount - 1 - currentPage > ahead) return;
    const key = `${seriesId}:${nextNum}`;
    if (prefetchedNextRef.current === key) return;
    prefetchedNextRef.current = key;
    const warm = (urls: string[]) => urls.forEach((u) => { const img = new Image(); img.src = u; });
    const count = Math.max(1, settings.preload);
    void (async () => {
      try {
        const ch = await freshChapters();
        const next = ch?.chapters.find((c) => c.number === nextNum);
        if (!next || next.locked) return;
        if (next.filename) {
          const ci = await readerService.getChapterInfo(seriesId, next.filename).catch(() => null);
          if (ci && ci.pageCount > 0) {
            warm(Array.from({ length: Math.min(count, ci.pageCount) }, (_, i) => readerService.pageUrl(seriesId, next.filename!, i)));
            return;
          }
        }
        // Streamed: pay for the fresh source pull now rather than at the turn,
        // and let that open reuse it — the same handshake an unlock poll uses.
        const attempt = await withTimeout(readerService.streamPages(seriesId, nextNum, true), APPEND_TIMEOUT_MS);
        const sp = attempt.timedOut ? null : attempt.value;
        if (!sp || sp.locked || sp.pageCount <= 0) { prefetchedNextRef.current = null; return; }
        freshStreamRef.current = key;
        warm(Array.from({ length: Math.min(count, sp.pageCount) }, (_, i) => readerService.streamPageUrl(seriesId, nextNum, i)));
      } catch {
        prefetchedNextRef.current = null; // a later page turn tries again
      }
    })();
  }, [isPreview, isContinuous, loading, error, seriesId, chapterNumber, pageCount, currentPage, readableChapters,
    nextStreamsAfter, freshChapters, settings.preload]);

  // Infinite scroll: append the chapter after the last-loaded segment. Kept in a
  // ref so the scroll listener always calls the latest closure without
  // re-subscribing on every state change.
  const maybeAppend = useCallback(() => {
    if (!settings.infiniteScroll || !isContinuous || appendLockRef.current || appendStoppedRef.current) return;
    const scroller = scrollRef.current;
    if (!scroller) return;
    // Within PREFETCH_PAGES of the last loaded page (see the constant) — further
    // ahead when the next chapter has to be streamed.
    const lastLoaded = segments[segments.length - 1];
    const ahead = nextStreamsAfter(lastLoaded?.chapterNumber ?? null) ? PREFETCH_PAGES_STREAM : PREFETCH_PAGES;
    if (pagesRemainingRef.current > ahead) return;
    // Never queue a chapter while the reader is still inside an earlier one.
    // An append inserts pages ABOVE the end block, so at an unchanged scroll
    // position the distance-to-bottom check can be satisfied again immediately
    // — with a continuous scroll running (middle-click autoscroll, a held
    // key), that chain-loads chapter after chapter and marks them read.
    // The test is the chapter owning the page at the BOTTOM of the viewport,
    // i.e. the page above the end block; an insert can't fake that the way it
    // can shift the probe-derived active segment.
    const bottomSeg = boundarySegRef.current.bottom ?? activeSegIndexRef.current;
    if (bottomSeg < segments.length - 1) return;
    if (Date.now() - lastAppendAtRef.current < APPEND_COOLDOWN_MS) return;
    if (Date.now() < appendRetryAtRef.current) return;      // backing off after a failure
    const last = segments[segments.length - 1];
    if (!last || !chapterExistsFrom(last, 1)) return;
    appendLockRef.current = true;
    setAppending(true);
    // Distinguishes "the source failed us" from "there is no next chapter" — only
    // the latter is allowed to stop infinite scroll.
    const failed = () => {
      appendFailuresRef.current += 1;
      if (appendFailuresRef.current >= APPEND_MAX_FAILURES) {
        appendStoppedRef.current = true;
        setAppendFailed(true);
      } else {
        appendRetryAtRef.current = Date.now() + APPEND_BACKOFF_MS * appendFailuresRef.current;
      }
    };
    const gen = stripGenRef.current;
    (async () => {
      try {
        let attempt: Attempt<Segment | null> = { timedOut: false, value: null };
        let hasCandidate = false;
        if (isPreview) {
          const pos = previewOrder?.findIndex((c) => c.index === last.previewIndex) ?? -1;
          const nx = pos >= 0 ? previewOrder?.[pos + 1] : undefined;
          if (nx) { hasCandidate = true; attempt = await withTimeout(buildPreviewSeg(nx.index), APPEND_TIMEOUT_MS); }
        } else {
          const idx = readableChapters.findIndex((c) => c.number === last.chapterNumber);
          const nx = idx >= 0 ? readableChapters[idx + 1] : undefined;
          if (nx?.number != null) { hasCandidate = true; attempt = await withTimeout(buildLibrarySeg(nx.number), APPEND_TIMEOUT_MS); }
        }
        if (gen !== stripGenRef.current) return; // a newer strip replaced this one
        // A timeout is "not yet", not "never" — back off and let a later scroll
        // retry, rather than killing infinite scroll for the whole session.
        if (attempt.timedOut) failed();
        else if (attempt.value?.locked) {
          appendStoppedRef.current = true;
          setAppendLocked(attempt.value);
        }
        else if (attempt.value && attempt.value.pageCount > 0) {
          const next = attempt.value;
          appendFailuresRef.current = 0;
          appendRetryAtRef.current = 0;
          setAppendFailed(false);
          setAppended((prev) => [...prev, next]);
        }
        // A candidate chapter that yielded nothing usable is a failed fetch;
        // no candidate at all is the genuine end of the line.
        else if (hasCandidate) failed();
        else appendStoppedRef.current = true;
      } catch { if (gen === stripGenRef.current) failed(); }
      finally {
        if (gen === stripGenRef.current) {
          lastAppendAtRef.current = Date.now();
          appendLockRef.current = false;
          setAppending(false);
        }
      }
    })();
  }, [settings.infiniteScroll, isContinuous, segments, chapterExistsFrom, isPreview, previewOrder, readableChapters, buildPreviewSeg, buildLibrarySeg, nextStreamsAfter]);

  const maybeAppendRef = useRef(maybeAppend);
  useEffect(() => { maybeAppendRef.current = maybeAppend; }, [maybeAppend]);

  // Infinite scroll upward: as the top approaches, prepend the PREVIOUS chapter.
  // Content inserted above the viewport would shift everything down, so we record
  // the pre-insert scrollHeight and re-anchor in a layout effect below.
  const maybePrepend = useCallback(() => {
    if (!settings.infiniteScroll || !isContinuous || prependLockRef.current || prependStoppedRef.current) return;
    const scroller = scrollRef.current;
    if (!scroller) return;
    // Same idea when back-tracking: pages left above, not pixels.
    if (pagesBehindRef.current > PREFETCH_PAGES) return;
    if (Date.now() - userScrollAtRef.current > 1500) return;
    // Mirror of the append guard, for back-tracking: don't pull the previous
    // chapter while the reader is still inside a later one, and leave a gap
    // between prepends so a scroll that is still running when a chapter lands
    // can't chain them.
    const topSeg = boundarySegRef.current.top ?? activeSegIndexRef.current;
    if (topSeg > 0) return;
    if (Date.now() - lastPrependAtRef.current < APPEND_COOLDOWN_MS) return;
    if (Date.now() < prependRetryAtRef.current) return;
    const first = segments[0];
    if (!first || !chapterExistsFrom(first, -1)) return;
    prependLockRef.current = true;
    setPrepending(true);
    const failed = () => {
      prependFailuresRef.current += 1;
      if (prependFailuresRef.current >= APPEND_MAX_FAILURES) prependStoppedRef.current = true;
      else prependRetryAtRef.current = Date.now() + APPEND_BACKOFF_MS * prependFailuresRef.current;
    };
    const gen = stripGenRef.current;
    (async () => {
      try {
        let attempt: Attempt<Segment | null> = { timedOut: false, value: null };
        let hasCandidate = false;
        if (isPreview) {
          const pos = previewOrder?.findIndex((c) => c.index === first.previewIndex) ?? -1;
          const px = pos > 0 ? previewOrder?.[pos - 1] : undefined;
          if (px) { hasCandidate = true; attempt = await withTimeout(buildPreviewSeg(px.index), APPEND_TIMEOUT_MS); }
        } else {
          const idx = readableChapters.findIndex((c) => c.number === first.chapterNumber);
          const px = idx > 0 ? readableChapters[idx - 1] : undefined;
          if (px?.number != null) { hasCandidate = true; attempt = await withTimeout(buildLibrarySeg(px.number), APPEND_TIMEOUT_MS); }
        }
        if (gen !== stripGenRef.current) return; // a newer strip replaced this one
        if (attempt.timedOut) failed();
        else if (attempt.value?.locked) prependStoppedRef.current = true;
        else if (attempt.value && attempt.value.pageCount > 0) {
          const prev = attempt.value;
          prependFailuresRef.current = 0;
          prependRetryAtRef.current = 0;
          prependAdjustRef.current = scrollRef.current?.scrollHeight ?? null;
          setPrepended((p) => [prev, ...p]);
        } else if (hasCandidate) failed();
        else prependStoppedRef.current = true;
      } catch { if (gen === stripGenRef.current) failed(); }
      finally {
        if (gen === stripGenRef.current) {
          lastPrependAtRef.current = Date.now();
          prependLockRef.current = false;
          setPrepending(false);
        }
      }
    })();
  }, [settings.infiniteScroll, isContinuous, segments, chapterExistsFrom, isPreview, previewOrder, readableChapters, buildPreviewSeg, buildLibrarySeg]);

  const maybePrependRef = useRef(maybePrepend);
  useEffect(() => { maybePrependRef.current = maybePrepend; }, [maybePrepend]);

  // After a chapter is prepended, push scrollTop down by the inserted height so
  // the reader's viewport doesn't jump.
  useLayoutEffect(() => {
    if (prependAdjustRef.current == null) return;
    const scroller = scrollRef.current;
    if (scroller) {
      const delta = scroller.scrollHeight - prependAdjustRef.current;
      if (delta > 0) scroller.scrollTop += delta;
    }
    prependAdjustRef.current = null;
  }, [prepended]);

  // Mirror of the above for a divider collapsing above the viewport: it removes
  // height the reader has already scrolled past, so without this the content
  // slides up and the reader loses their place mid-chapter.
  useLayoutEffect(() => {
    const before = dividerCollapseAdjustRef.current;
    if (before == null) return;
    dividerCollapseAdjustRef.current = null;
    const scroller = scrollRef.current;
    if (!scroller) return;
    const lost = before - scroller.scrollHeight;
    if (lost > 0) scroller.scrollTop -= lost;
  }, [collapsedDividers]);

  // Sliding window: keep only ±CHAPTER_WINDOW chapters around the active one,
  // dropping the rest (which frees their page images). `active` is the on-screen
  // segment index and `currentGi` the on-screen global page index — the page we
  // anchor the viewport to so pruning content above it doesn't jump the reader.
  const pruneWindow = useCallback((active: number, currentGi: number) => {
    if (!isContinuous || !settings.infiniteScroll) return;
    // Don't fight an in-flight append/prepend or its pending re-anchor.
    if (appendLockRef.current || prependLockRef.current || prependAdjustRef.current != null) return;
    const n = segments.length;
    if (n === 0) return;
    const firstKeep = Math.max(0, active - CHAPTER_WINDOW);
    const lastKeep = Math.min(n - 1, active + CHAPTER_WINDOW);
    const dropFront = firstKeep;
    const dropBack = n - 1 - lastKeep;
    if (dropFront <= 0 && dropBack <= 0) return;

    const P = prepended.length;
    let newPrepended: Segment[];
    let newAppended: Segment[];
    let newHidden: boolean;
    if (primaryHidden) {
      // list = [prep(0..P-1), app(0..A-1)]
      newPrepended = prepended.slice(Math.min(firstKeep, P), Math.min(lastKeep + 1, P));
      newAppended = appended.slice(Math.max(0, firstKeep - P), Math.max(0, lastKeep + 1 - P));
      newHidden = true;
    } else {
      // list = [prep(0..P-1), primary(P), app(0..A-1)]
      const primaryKept = firstKeep <= P && P <= lastKeep;
      newPrepended = prepended.slice(Math.min(firstKeep, P), Math.min(lastKeep + 1, P));
      newAppended = appended.slice(Math.max(0, firstKeep - (P + 1)), Math.max(0, lastKeep + 1 - (P + 1)));
      newHidden = !primaryKept;
    }
    if (newHidden === primaryHidden && newPrepended.length === prepended.length && newAppended.length === appended.length) {
      return; // nothing actually changed
    }

    // Anchor the on-screen page's viewport position across the drop-above so the
    // reader doesn't jump. (getBoundingClientRect is offsetParent-agnostic.)
    if (dropFront > 0) {
      const scroller = scrollRef.current;
      const node = pageRefs.current.get(currentGi);
      if (scroller && node) {
        const pageInSeg = currentGi - (segOffsets[active] ?? 0);
        const newActive = active - dropFront;
        const newSegs = newHidden ? [...newPrepended, ...newAppended] : [...newPrepended, primarySeg, ...newAppended];
        let off = 0;
        for (let k = 0; k < newActive; k++) off += newSegs[k]?.pageCount ?? 0;
        const viewportTop = node.getBoundingClientRect().top - scroller.getBoundingClientRect().top;
        pruneAnchorRef.current = { gi: off + pageInSeg, viewportTop };
        setPruneNonce((x) => x + 1);
      }
    }

    setPrepended(newPrepended);
    setAppended(newAppended);
    if (newHidden !== primaryHidden) setPrimaryHidden(newHidden);
    setActiveSegIndex(active - dropFront);
    activeSegIndexRef.current = active - dropFront;
  }, [isContinuous, settings.infiniteScroll, segments, segOffsets, prepended, appended, primaryHidden, primarySeg]);

  const pruneWindowRef = useRef(pruneWindow);
  useEffect(() => { pruneWindowRef.current = pruneWindow; }, [pruneWindow]);

  // Re-anchor the viewport to the tracked page after a top-side prune.
  useLayoutEffect(() => {
    const a = pruneAnchorRef.current;
    if (!a) return;
    pruneAnchorRef.current = null;
    const scroller = scrollRef.current;
    const node = pageRefs.current.get(a.gi);
    if (scroller && node) {
      const cur = node.getBoundingClientRect().top - scroller.getBoundingClientRect().top;
      scroller.scrollTop += cur - a.viewportTop;
    }
  }, [pruneNonce]);

  // Continuous mode: derive the active segment + page from scroll position, and
  // append the next chapter as the bottom approaches.
  //
  // Page tracking measures against a probe line (a third of the way down) rather
  // than an IntersectionObserver: lazy images are zero-height until they load, so
  // on open every page box stacks at the top and would all intersect at once,
  // latching the counter to the last page (and, since progress follows the page,
  // instantly marking the chapter read). The aspect-ratio boxes give correct
  // heights before a single image loads.
  useEffect(() => {
    if (!isContinuous || totalPages === 0 || loading) return;
    const scroller = scrollRef.current;
    if (!scroller) return;

    let frame = 0;
    // Finger state for "Stop flicks at chapter breaks", in refs because this
    // effect re-subscribes on every append — exactly when a flick is most
    // likely to be coasting. Touch events, not pointer events: the browser
    // fires pointercancel as soon as a touch starts panning, which would read
    // as the finger lifting mid-drag.
    const markUser = () => { userScrollAtRef.current = Date.now(); };
    const onTouchStart = () => { touchingRef.current = true; markUser(); };
    const onTouchEnd = (e: TouchEvent) => {
      if (e.touches.length > 0) return;
      touchingRef.current = false;
      releasedAtRef.current = performance.now();
      // The flick starts here. Breaks at (or just short of) the middle are
      // behind it — above all the one the previous flick stopped on — so only
      // a break still ahead can stop this one. (Hub: the same set, taken at
      // fling start.)
      const line = scroller.getBoundingClientRect().top + scroller.clientHeight / 2;
      const behind = new Set<string>();
      for (const [key, node] of dividerRefs.current.entries()) {
        const r = node.getBoundingClientRect();
        if ((r.top + r.bottom) / 2 <= line + BREAK_PARKED_SLOP_PX) behind.add(key);
      }
      breaksBehindRef.current = behind;
    };
    const update = () => {
      frame = 0;
      let st = scroller.scrollTop;
      const prevSt = lastScrollTopRef.current;
      const box = scroller.getBoundingClientRect();
      // A flick coasting forward over a chapter break stops there, with the
      // break in the middle of the screen. The break being easy to miss is
      // only half of how people end up deep in the next chapter without
      // meaning to; the other half is momentum carrying them through it. A
      // finger still on the glass is never stopped — dragging past a break is
      // deliberate — and the next flick carries on as normal.
      if (
        pauseAtBreaksRef.current && !touchingRef.current && st > prevSt &&
        performance.now() - releasedAtRef.current < BREAK_FLING_WINDOW_MS
      ) {
        const line = box.top + scroller.clientHeight / 2;
        const moved = st - prevSt;
        for (const [key, node] of dividerRefs.current.entries()) {
          if (breaksBehindRef.current.has(key)) continue;
          const r = node.getBoundingClientRect();
          const center = (r.top + r.bottom) / 2;
          // Crossed the middle since the last frame.
          if (center <= line && center + moved > line) {
            // Nothing in the DOM cancels momentum directly; a scroller that
            // stops being scrollable for a moment drops it.
            scroller.style.overflowY = "hidden";
            scroller.scrollTop = st - (line - center);
            // The engine can still apply a frame or two of its own momentum
            // before it sees the lock (40px, in testing): re-centre once it
            // has, then unlock.
            const recentre = () => {
              if (!node.isConnected) return;
              const r2 = node.getBoundingClientRect();
              const line2 = scroller.getBoundingClientRect().top + scroller.clientHeight / 2;
              scroller.scrollTop += (r2.top + r2.bottom) / 2 - line2;
            };
            requestAnimationFrame(() => {
              recentre();
              requestAnimationFrame(() => { recentre(); scroller.style.overflowY = ""; });
            });
            releasedAtRef.current = -Infinity;
            st = scroller.scrollTop;
            break;
          }
        }
      }
      const scrollingUp = st < prevSt - 2;
      lastScrollTopRef.current = st;
      const probe = box.top + scroller.clientHeight / 3;
      let current = 0;
      const entries = [...pageRefs.current.entries()].sort((a, b) => a[0] - b[0]);
      for (const [gi, node] of entries) {
        const rect = node.getBoundingClientRect();
        if (rect.top <= probe && rect.bottom > probe) { current = gi; break; }
        if (rect.top > probe) break;      // past the probe — keep the last one below it
        current = gi;
      }
      // Which chapter owns the page ABOVE the bottom boundary, and which owns
      // the page BELOW the top boundary. These drive the append/prepend
      // guards: unlike the probe-derived active segment, they can't be faked
      // by an insert shifting content under a stationary viewport.
      let lastVisibleGi: number | null = null;
      let firstVisibleGi: number | null = null;
      // The pages bracketing the viewport when none is actually inside it.
      let lastAboveGi: number | null = null;
      let firstBelowGi: number | null = null;
      for (const [gi, node] of entries) {
        const rect = node.getBoundingClientRect();
        if (rect.bottom > box.top && rect.top < box.bottom) {
          if (firstVisibleGi == null) firstVisibleGi = gi;
          lastVisibleGi = gi;
        } else if (rect.bottom <= box.top) {
          lastAboveGi = gi;                                  // entirely above
        } else if (firstBelowGi == null) {
          firstBelowGi = gi;                                 // entirely below
        }
      }
      // A grown inter-chapter divider is a full screen tall (min-h-dvh), so the
      // viewport can come to rest inside one with NO page intersecting it at
      // all. Treating that as "infinitely far from both ends" froze the reader
      // exactly there: append and prepend each bail on their first guard, so
      // the next chapter never arrived and the spinner sat forever — until a
      // scroll happened to bring a page edge back into view. Anchor to the
      // pages on either side of the gap instead, which is the same position
      // measured from its edges rather than from nothing.
      const bottomAnchorGi = lastVisibleGi ?? lastAboveGi;
      const topAnchorGi = firstVisibleGi ?? firstBelowGi;
      const segOfGi = (gi: number | null) => {
        if (gi == null) return null;
        let k2 = 0;
        for (let k = 0; k < segOffsets.length; k++) {
          const off = segOffsets[k];
          if (off != null && gi >= off) k2 = k; else break;
        }
        return k2;
      };
      boundarySegRef.current = {
        bottom: segOfGi(bottomAnchorGi),
        top: segOfGi(topAnchorGi),
      };
      pagesRemainingRef.current =
        bottomAnchorGi == null ? Number.MAX_SAFE_INTEGER : totalPages - 1 - bottomAnchorGi;
      pagesBehindRef.current = topAnchorGi ?? Number.MAX_SAFE_INTEGER;
      // Map the global page index back to (segment, page-in-segment).
      let si = 0;
      for (let k = 0; k < segOffsets.length; k++) {
        const off = segOffsets[k];
        if (off != null && current >= off) si = k; else break;
      }
      setActiveSegIndex(si);
      activeSegIndexRef.current = si;
      setCurrentPage(current - (segOffsets[si] ?? 0));
      maybeAppendRef.current();
      if (scrollingUp) maybePrependRef.current();
      pruneWindowRef.current(si, current);

      // Settle a break to its resting height once it is fully off-screen —
      // above or below. Below is the common case and the point of the whole
      // thing: infinite scroll appends the next chapter well before the reader
      // gets there, so by the time they arrive the break is already at its
      // resting height and they never scroll through a screen of nothing.
      // Never shrink one that is even partly visible; that would move the page
      // under the reader.
      const sRect = scroller.getBoundingClientRect();
      let collapse: string[] | null = null;
      let anyAbove = false;
      for (const [key, node] of dividerRefs.current.entries()) {
        if (collapsedDividersRef.current.has(key)) continue;
        const r = node.getBoundingClientRect();
        const above = r.bottom < sRect.top;
        const below = r.top > sRect.bottom;
        if (!above && !below) continue;
        if (above) anyAbove = true;
        (collapse ??= []).push(key);
      }
      if (collapse) {
        // Height disappearing ABOVE the viewport shifts everything up; record
        // the current scrollHeight so the layout effect can put it back.
        if (anyAbove) dividerCollapseAdjustRef.current = scroller.scrollHeight;
        setCollapsedDividers((prev) => {
          const next = new Set(prev);
          for (const key of collapse!) next.add(key);
          return next;
        });
      }
    };
    const onScroll = () => {
      if (frame) return;                  // coalesce to one measure per frame
      frame = requestAnimationFrame(update);
    };
    // The wheel never flicks: whatever it moves is the wheel's, not the
    // momentum of a flick that ended just before.
    const onWheel = () => { releasedAtRef.current = -Infinity; markUser(); };

    measureRef.current = update;
    scroller.addEventListener("scroll", onScroll, { passive: true });
    scroller.addEventListener("touchstart", onTouchStart, { passive: true });
    scroller.addEventListener("touchend", onTouchEnd, { passive: true });
    scroller.addEventListener("touchcancel", onTouchEnd, { passive: true });
    scroller.addEventListener("wheel", onWheel, { passive: true });
    // Touch moves (a flick coasts on after touchend), scrollbar drags, tap
    // navigation and arrow/page keys all count as the reader scrolling.
    scroller.addEventListener("touchmove", markUser, { passive: true });
    scroller.addEventListener("pointerdown", markUser, { passive: true });
    window.addEventListener("keydown", markUser);
    update();
    return () => {
      scroller.removeEventListener("scroll", onScroll);
      scroller.removeEventListener("touchstart", onTouchStart);
      scroller.removeEventListener("touchend", onTouchEnd);
      scroller.removeEventListener("touchcancel", onTouchEnd);
      scroller.removeEventListener("wheel", onWheel);
      scroller.removeEventListener("touchmove", markUser);
      scroller.removeEventListener("pointerdown", markUser);
      window.removeEventListener("keydown", markUser);
      if (frame) cancelAnimationFrame(frame);
      // A momentum stop releases the scroller two frames later; don't leave
      // it locked if this re-subscribes in between.
      scroller.style.overflowY = "";
    };
  }, [isContinuous, totalPages, loading, segOffsets]);

  // The append/prepend checks only run from the scroll measurement, so a reader
  // that has come to REST on a chapter boundary gets no further chances: an
  // attempt blocked by the cooldown, or abandoned on timeout, is simply never
  // retried and the boundary sits there until the user scrolls again. Re-measure
  // once after each attempt settles. This can't chain-load, because the guard in
  // maybeAppend still requires the viewport's bottom to be inside the last
  // loaded chapter before another append is allowed.
  useEffect(() => {
    if (!isContinuous || !settings.infiniteScroll || loading) return;
    if (appending || prepending) return;
    // Wait out whichever gate is longest — the plain cooldown, or a failure
    // backoff — so the retry actually lands after the guard has opened rather
    // than bouncing off it and never being scheduled again.
    const now = Date.now();
    const wait = Math.max(
      APPEND_COOLDOWN_MS + 50,
      appendRetryAtRef.current - now + 50,
      prependRetryAtRef.current - now + 50,
    );
    const t = setTimeout(() => measureRef.current(), wait);
    return () => clearTimeout(t);
  }, [appending, prepending, isContinuous, settings.infiniteScroll, loading, segments.length]);

  // Continuous mode: jump to the resume position once the pages are laid out.
  const restoredRef = useRef<string | null>(null);
  useEffect(() => {
    if (!isContinuous || loading || pageCount === 0) return;
    const key = `${seriesId ?? mihonId}:${chapterNumber ?? previewChapterIndex}`;
    if (restoredRef.current === key) return;
    restoredRef.current = key;
    // Land on the resume page when re-opening a partially-read chapter; otherwise
    // force the top. Reading resumePageRef (set at load) instead of the live
    // currentPage avoids inheriting the previous chapter's scroll position.
    const target = resumePageRef.current;
    if (target > 0) pageRefs.current.get(target)?.scrollIntoView();
    else scrollRef.current?.scrollTo({ top: 0 });
    // A programmatic jump is not the reader scrolling (see the strip reset).
    lastScrollTopRef.current = scrollRef.current?.scrollTop ?? 0;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isContinuous, loading, pageCount, seriesId, mihonId, chapterNumber, previewChapterIndex]);

  const handleTap = useCallback((e: React.MouseEvent<HTMLDivElement>) => {
    const toggle = () => setChromeVisible((v) => !v);
    if (!settings.tapNavigation) { toggle(); return; }
    const x = e.clientX / window.innerWidth;
    if (isContinuous) {
      // Same left/right layout as paged, but each side scrolls the strip by the
      // adjustable step instead of turning a page: right = forward, left = back.
      const scroller = scrollRef.current;
      if (!scroller) { toggle(); return; }
      // A step, not a flick: never stopped at a break (Hub: animateScrollBy).
      releasedAtRef.current = -Infinity;
      const amount = scroller.clientHeight * (settings.tapAdvancePct / 100);
      if (x > 0.7) scroller.scrollBy({ top: amount, behavior: "smooth" });        // forward
      else if (x < 0.3) scroller.scrollBy({ top: -amount, behavior: "smooth" });  // back
      else toggle();
      return;
    }
    if (x < 0.3) advance(isRtl ? 1 : -1);
    else if (x > 0.7) advance(isRtl ? -1 : 1);
    else toggle();
  }, [settings.tapNavigation, settings.tapAdvancePct, isContinuous, isRtl, advance]);

  // ── Actions ───────────────────────────────────────────────────────────
  const toggleBookmark = useCallback(async () => {
    if (isPreview || !seriesId || activeChapterNumber == null || !activeChapterObj) return;
    const num = activeChapterNumber;
    const next = !activeChapterObj.bookmarked;
    try {
      await readerService.setBookmark(seriesId, num, next);
      setChapters((prev) => prev && {
        ...prev,
        chapters: prev.chapters.map((c) => c.number === num ? { ...c, bookmarked: next } : c),
      });
      toast.success(next ? "Bookmarked" : "Bookmark removed");
    } catch {
      toast.error("Failed to update bookmark");
    }
  }, [isPreview, seriesId, activeChapterNumber, activeChapterObj]);

  // Run a reader action (from a hotkey). In paged mode the page actions cross
  // chapter edges (see advance): past the last page into the next chapter, back
  // past the first into the previous one's last page. next/prevChapter jump a
  // whole chapter from anywhere.
  const runAction = useCallback((action: HotkeyAction) => {
    releasedAtRef.current = -Infinity;  // key steps aren't flicks either
    const scroller = scrollRef.current;
    const amount = (scroller?.clientHeight ?? 600) * (settings.tapAdvancePct / 100);
    switch (action) {
      case "nextPage":
        if (isContinuous) scroller?.scrollBy({ top: amount, behavior: "smooth" });
        else advance(1);
        break;
      case "prevPage":
        if (isContinuous) scroller?.scrollBy({ top: -amount, behavior: "smooth" });
        else advance(-1);
        break;
      case "scrollDown":
        if (isContinuous) scroller?.scrollBy({ top: amount, behavior: "smooth" });
        else advance(1);
        break;
      case "scrollUp":
        if (isContinuous) scroller?.scrollBy({ top: -amount, behavior: "smooth" });
        else advance(-1);
        break;
      case "nextChapter":
        if (hasChapter(1)) goToChapter(1);
        break;
      case "prevChapter":
        if (hasChapter(-1)) goToChapter(-1);
        break;
      case "firstPage":
        if (isContinuous) scroller?.scrollTo({ top: 0, behavior: "smooth" });
        else setCurrentPage(0);
        break;
      case "lastPage":
        if (isContinuous) scroller?.scrollTo({ top: scroller.scrollHeight, behavior: "smooth" });
        else setCurrentPage(Math.max(0, pageCount - 1));
        break;
      case "toggleChrome": setChromeVisible((v) => !v); break;
      case "toggleChapters": setChaptersOpen((v) => !v); break;
      case "toggleSettings": setSettingsOpen((v) => !v); break;
      case "bookmark": if (!isPreview) void toggleBookmark(); break;
      case "exit": router.back(); break;
    }
  }, [settings.tapAdvancePct, isContinuous, advance, hasChapter, goToChapter, pageCount, isPreview, toggleBookmark, router]);

  // Keyboard — dispatches through the rebindable hotkey map. In RTL paged mode
  // the physical arrow keys are swapped before lookup so ← always reads forward
  // (manga convention); custom (non-arrow) bindings are taken literally.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement) return;

      const token = eventKeyToken(e);

      // Rebind mode: capture this key for the pending action instead of acting.
      const pending = capturingRef.current;
      if (pending) {
        e.preventDefault();
        e.stopPropagation();
        if (token === "Escape") { setCapturingAction(null); return; } // cancel
        persistSettings({
          ...settings,
          // Clear this key from any other action so bindings stay unique.
          hotkeys: (() => {
            const next: Hotkeys = { ...settings.hotkeys };
            (Object.keys(next) as HotkeyAction[]).forEach((a) => { if (next[a] === token) next[a] = ""; });
            next[pending] = token;
            return next;
          })(),
        });
        setCapturingAction(null);
        return;
      }
      // Not while a control in the settings panel (or any dialog) has focus:
      // arrow keys on a slider or select also turned pages (review finding 115).
      if (e.target instanceof Element &&
          e.target.closest('[role="dialog"], select, [role="listbox"], [role="combobox"], [role="slider"], [role="menu"], [role="radiogroup"]')) return;

      let lookup = token;
      if (!isContinuous && isRtl) {
        if (token === "ArrowLeft") lookup = "ArrowRight";
        else if (token === "ArrowRight") lookup = "ArrowLeft";
      }
      const hk = settings.hotkeys;
      const action = (Object.keys(hk) as HotkeyAction[]).find((a) => hk[a] === lookup);
      // Keep Space / PageDown / PageUp working as forward/back regardless of
      // rebinding, so a user who clears the arrows doesn't lose basic paging.
      let resolved: HotkeyAction | undefined = action;
      if (!resolved) {
        if (token === "Space" || token === "PageDown") resolved = "nextPage";
        else if (token === "PageUp") resolved = "prevPage";
      }
      if (!resolved) return;
      e.preventDefault();
      runAction(resolved);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [settings, isContinuous, isRtl, runAction, persistSettings]);

  const downloadPreviewChapter = useCallback(async () => {
    // Downloading a specific chapter requires the series in the library —
    // the redownload endpoint then fetches exactly this one chapter.
    if (!seriesId) {
      toast.info("Add this series to your library first, then chapters can be downloaded individually.");
      return;
    }
    const num = previewOrder?.find((c) => c.index === previewChapterIndex)?.number;
    if (num == null) {
      toast.info("This chapter has no recognizable number — download it from the series page instead.");
      return;
    }
    try {
      await seriesService.redownloadChapter(seriesId, num);
      toast.success(`Chapter ${num} queued for download`);
    } catch (e) {
      toast.error(e instanceof Error ? e.message : "Failed to queue download");
    }
  }, [seriesId, previewOrder, previewChapterIndex]);

  // ── Rendering ─────────────────────────────────────────────────────────
  const containerWidthStyle = isContinuous
    ? { width: `min(100%, ${settings.maxWidthPct}vw)` }
    : undefined;

  const fitClass = settings.fit === "height"
    ? "max-h-screen w-auto"
    : settings.fit === "original"
      ? ""
      : "w-full h-auto";

  const gap = resolvedMode === "vertical" ? settings.gapPx : 0;

  const pagesToRender: number[] = useMemo(() => {
    if (resolvedMode === "double") {
      const second = currentPage + 1 < pageCount ? [currentPage + 1] : [];
      return [currentPage, ...second];
    }
    return [currentPage];
  }, [resolvedMode, currentPage, pageCount]);

  /** Page URL with the retry counter appended, so a retry can't be served the
   *  failure back out of the browser cache. */
  const pagedSrc = useCallback((i: number): string => {
    const base = pageUrl(i);
    const tries = pageRetry[i] ?? 0;
    if (tries === 0) return base;
    return `${base}${base.includes("?") ? "&" : "?"}r=${tries}`;
  }, [pageUrl, pageRetry]);

  const retryPage = useCallback((i: number) => {
    setFailedPages((prev) => {
      const next = new Set(prev);
      next.delete(i);
      return next;
    });
    setPageRetry((prev) => ({ ...prev, [i]: (prev[i] ?? 0) + 1 }));
  }, []);

  const markPageFailed = useCallback((i: number) => {
    setFailedPages((prev) => (prev.has(i) ? prev : new Set(prev).add(i)));
  }, []);

  const preloadPages: number[] = useMemo(() => {
    const out: number[] = [];
    for (let i = 1; i <= settings.preload; i++) {
      const n = currentPage + i;
      if (n < pageCount) out.push(n);
    }
    return out;
  }, [currentPage, settings.preload, pageCount]);

  const lastSeg = segments[segments.length - 1] ?? primarySeg;

  return (
    <div className="fixed inset-0 z-50 select-none" style={{ background: BG[settings.background] }}>
      {/* ── Content ── */}
      {error ? (
        <div className="flex h-full flex-col items-center justify-center gap-4 px-6 text-center text-white/80">
          <p className="max-w-sm text-sm">{error}</p>
          <div className="flex flex-wrap items-center justify-center gap-2">
            <Button
              variant="secondary"
              onClick={() => {
                // Re-run the loader. Worth offering now that a failed read lands
                // here instead of on the buy screen: the usual fix is simply
                // asking the source again.
                setError(null);
                setLoading(true);
                setReloadNonce((n) => n + 1);
              }}
            >
              Try again
            </Button>
            <Button variant="ghost" onClick={() => router.back()}>Go back</Button>
          </div>
        </div>
      ) : loading ? (
        <div className="flex h-full flex-col items-center justify-center gap-4 text-white/70">
          <div className="h-8 w-8 animate-spin rounded-full border-2 border-white/30 border-t-white/90" />
          {openingLabel ? (
            <div className="text-center">
              <div className="text-xs uppercase tracking-[0.15em] text-white/40">Opening</div>
              <div className="mt-1 text-sm font-medium text-white/90">{openingLabel}</div>
            </div>
          ) : (
            <div className="text-sm text-white/50">Loading chapter…</div>
          )}
        </div>
      ) : (chapter?.locked || streamLocked) ? (
        <LockedChapterScreen
          chapterLabel={chapterLabel}
          url={chapter?.url ?? null}
          hasPrev={hasChapter(-1)}
          hasNext={hasChapter(1)}
          checking={unlockChecking}
          autoBuying={autoBuy?.state === "buying"}
          autoBuyError={autoBuy?.state === "failed" ? autoBuy.message ?? "Auto-buy couldn't buy this chapter." : null}
          onCheckNow={() => manualUnlockCheckRef.current?.()}
          onPrev={() => goToChapter(-1)}
          onNext={() => goToChapter(1)}
          onExit={() => router.back()}
        />
      ) : isContinuous ? (
        <>
          {settings.infiniteScroll && prepending && (
            <div className="pointer-events-none fixed left-1/2 top-16 z-20 -translate-x-1/2">
              <div className="flex items-center gap-2 rounded-full border border-white/15 bg-black/70 px-3 py-1.5 text-xs font-medium text-white/90 backdrop-blur">
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
                Loading previous chapter…
              </div>
            </div>
          )}
          {settings.infiniteScroll && appending && (
            <div className="pointer-events-none fixed bottom-16 left-1/2 z-20 -translate-x-1/2">
              <div className="flex items-center gap-2 rounded-full border border-white/15 bg-black/70 px-3 py-1.5 text-xs font-medium text-white/90 backdrop-blur">
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
                Loading next chapter…
              </div>
            </div>
          )}
          {settings.infiniteScroll && !appending && appendLocked && (
            // Mirrors the opening chapter's buy screen: open it to see that screen.
            <div className="fixed bottom-16 left-1/2 z-20 -translate-x-1/2">
              <div className="flex items-center gap-2 rounded-full border border-violet-400/30 bg-black/80 px-3 py-1.5 text-xs font-medium text-white/90 backdrop-blur">
                <Lock className="h-3.5 w-3.5 text-violet-400" />
                {appendLocked.name} is a paid chapter
                <button
                  type="button"
                  className="rounded-full bg-white/10 px-2 py-0.5 font-semibold text-white hover:bg-white/20"
                  onClick={(e) => { e.stopPropagation(); setOpeningLabel(appendLocked.name); setChapterNumber(appendLocked.chapterNumber); }}
                >
                  Open
                </button>
              </div>
            </div>
          )}
          {settings.infiniteScroll && !appending && appendFailed && (
            <div className="fixed bottom-16 left-1/2 z-20 -translate-x-1/2">
              <div className="flex items-center gap-2 rounded-full border border-red-400/30 bg-black/80 px-3 py-1.5 text-xs font-medium text-white/90 backdrop-blur">
                Couldn&apos;t load the next chapter
                <button
                  type="button"
                  className="rounded-full bg-white/10 px-2 py-0.5 font-semibold text-white hover:bg-white/20"
                  onClick={(e) => {
                    e.stopPropagation();
                    appendStoppedRef.current = false;
                    appendFailuresRef.current = 0;
                    appendRetryAtRef.current = 0;
                    setAppendFailed(false);
                    measureRef.current();
                  }}
                >
                  Retry
                </button>
              </div>
            </div>
          )}
        {/* The chapter breaks are as wide as the page column, never wider:
            screen-wide ones overhung the pages on either side. */}
        <div ref={scrollRef} className="h-full overflow-y-auto overflow-x-hidden" onClick={handleTap}>
          <div className="mx-auto flex flex-col items-center" style={{ ...containerWidthStyle, rowGap: gap }}>
            {segments.map((seg, si) => (
              <React.Fragment key={seg.key}>
                {si > 0 && (
                  // Full screen until it is scrolled off, then its resting 60%
                  // of the screen — the same block the end of the strip shows
                  // while the next chapter is still loading, so nothing changes
                  // shape when that chapter arrives.
                  //
                  // Full height matters only while this is the last thing in
                  // the strip: it's what guarantees the scroll tracker clearance
                  // below a short/wide last page (a scanlator credits banner,
                  // say) whose box collapses when it finally loads, which is how
                  // that page ends up never marked read. Once the next chapter's
                  // pages sit below it, they provide that clearance many times
                  // over, so it shrinks to a size that still can't be missed but
                  // doesn't cost a screen of scrolling. The shrink is gated on
                  // being off-screen (see the tracker), so the reader never sees
                  // it happen.
                  //
                  // Taps fall through to the tap zones like anywhere else on
                  // the strip; only its button keeps them.
                  <div
                    ref={(el) => { if (el) dividerRefs.current.set(seg.key, el); else dividerRefs.current.delete(seg.key); }}
                    className="flex w-full justify-center"
                  >
                    <ChapterBreak
                      finishedLabel={segments[si - 1]?.name ?? ""}
                      nextLabel={seg.name}
                      tall={!collapsedDividers.has(seg.key)}
                    >
                      <p className="mt-6 text-xs text-white/40">keep scrolling to continue</p>
                      <button
                        type="button"
                        onClick={(e) => { e.stopPropagation(); router.back(); }}
                        className="mt-3 rounded-full border border-white/15 px-3 py-1 text-xs text-white/60 transition-colors hover:bg-white/10 hover:text-white/80"
                      >
                        Back to series
                      </button>
                    </ChapterBreak>
                  </div>
                )}
                {Array.from({ length: seg.pageCount }, (_, i) => {
                  const gi = (segOffsets[si] ?? 0) + i;
                  const near = Math.abs(gi - activeGi) <= IMAGE_WINDOW;
                  return (
                    <div
                      key={gi}
                      data-page={gi}
                      ref={(el) => { if (el) pageRefs.current.set(gi, el); else pageRefs.current.delete(gi); }}
                      className="w-full"
                      style={segPageAspect(seg, gi, i)}
                    >
                      {near && (
                      /* eslint-disable-next-line @next/next/no-img-element */
                      <img
                        src={segPageUrl(seg, i)}
                        alt={`Page ${i + 1}`}
                        loading="lazy"
                        className="block w-full h-auto"
                        onLoad={(e) => {
                          const img = e.currentTarget;
                          img.dataset.retry = "0";
                          onImageLoaded(gi, img.naturalWidth, img.naturalHeight);
                          // Lock the box to the real ratio immediately so the
                          // placeholder height can't leave a gap before the next
                          // scroll-driven re-render picks up the loaded dims.
                          const parent = img.parentElement as HTMLElement | null;
                          if (parent && img.naturalWidth > 0) {
                            parent.style.minHeight = "";
                            parent.style.aspectRatio = `${img.naturalWidth} / ${img.naturalHeight}`;
                          }
                        }}
                        onError={(e) => {
                          // A page can time out on the source (now bounded server-side);
                          // retry a couple of times with a cache-buster instead of
                          // leaving a permanent gap in the strip.
                          const img = e.currentTarget;
                          const tries = Number(img.dataset.retry ?? "0");
                          if (tries >= 3) return;
                          img.dataset.retry = String(tries + 1);
                          const base = segPageUrl(seg, i);
                          const sep = base.includes("?") ? "&" : "?";
                          window.setTimeout(() => { img.src = `${base}${sep}r=${tries + 1}`; }, 1000 * (tries + 1));
                        }}
                      />
                      )}
                    </div>
                  );
                })}
              </React.Fragment>
            ))}
            {/* Sentinel page, one index past the last real page (gi === totalPages).
                Registered in pageRefs exactly like a real page so the probe-line
                tracker (below) can lock onto it once reached — without this, the
                tracker can only ever reach the true LAST real page's own rect,
                which requires the probe line to clear that page's bottom edge
                specifically. If that page is short (e.g. a scanlator credits
                banner) and the reader stops scrolling anywhere before the probe
                passes it, the tracker latches one page short forever (page1 =
                totalPages - 1, ~97% for a 35-page chapter) even though the
                Finished screen is fully on-screen. Reaching this sentinel — i.e.
                the Finished screen itself — is unambiguous proof the chapter is
                done, so it always resolves progress to exactly 100%. */}
            <div
              data-page={totalPages}
              ref={(el) => { if (el) pageRefs.current.set(totalPages, el); else pageRefs.current.delete(totalPages); }}
            >
              <EndOfChapter
                chapterLabel={lastSeg.name}
                nextLabel={chapterNameAfter(lastSeg)}
                hasNext={chapterExistsFrom(lastSeg, 1)}
                hasPrev={hasChapter(-1)}
                infinite={settings.infiniteScroll}
                onNext={() => goToChapter(1)}
                onPrev={() => goToChapter(-1)}
                onExit={() => router.back()}
              />
            </div>
          </div>
        </div>
        </>
      ) : pageCount > 0 && currentPage >= pageCount ? (
        // Chapter transition — its own "page": one click carries into the next
        // chapter (or back to the last page), same as turning any page.
        <div className="flex h-full items-center justify-center overflow-hidden" onClick={handleTap}>
          <ChapterTransition
            finishedLabel={chapterLabel}
            nextLabel={chapterNameAfter(primarySeg)}
            hasNext={hasChapter(1)}
            hasPrev={hasChapter(-1)}
            onNext={() => goToChapter(1)}
            onPrev={() => setCurrentPage(Math.max(0, pageCount - 1))}
            onPrevChapter={() => goToChapter(-1)}
            onExit={() => router.back()}
          />
        </div>
      ) : (
        <div className="flex h-full items-center justify-center overflow-hidden" onClick={handleTap}>
          <div className={`flex h-full items-center justify-center ${isRtl ? "flex-row-reverse" : ""}`}>
            {pagesToRender.map((i) => (
              failedPages.has(i) ? (
                // Same treatment as a failed page in the continuous reader:
                // muted label, accent-coloured "Tap to retry", the whole block is
                // the target. The accent is the theme's primary, so it follows
                // the user's chosen colour rather than a fixed button style.
                <button
                  type="button"
                  key={i}
                  className="flex flex-col items-center justify-center px-6 text-center"
                  style={resolvedMode === "double" ? { width: "50vw" } : { width: "100vw" }}
                  // The page container turns the page on tap, so the retry must
                  // not let the click through to it.
                  onClick={(e) => { e.stopPropagation(); retryPage(i); }}
                >
                  <span className="text-[13px] text-white/70">Page {i + 1} didn&apos;t load</span>
                  <span className="mt-1 text-xs text-primary">Tap to retry</span>
                </button>
              ) : (
                // eslint-disable-next-line @next/next/no-img-element
                <img
                  key={i}
                  src={pagedSrc(i)}
                  alt={`Page ${i + 1}`}
                  className={`${fitClass} max-h-screen object-contain`}
                  style={resolvedMode === "double" ? { maxWidth: "50vw" } : { maxWidth: "100vw" }}
                  onLoad={(e) => onImageLoaded(i, e.currentTarget.naturalWidth, e.currentTarget.naturalHeight)}
                  onError={() => markPageFailed(i)}
                />
              )
            ))}
          </div>
          {/* Preload upcoming pages invisibly. Also feeds smart-detect (onImageLoaded)
              — previously only the single visible page reported its dimensions, so a
              webtoon/manhwa the type-label heuristic didn't catch stayed stuck in
              single-page mode until the user manually flipped through ~6 pages. These
              already-fetched preload images now count toward that sample too. */}
          <div className="hidden">
            {preloadPages.map((i) => (
              // eslint-disable-next-line @next/next/no-img-element
              <img
                key={i}
                src={pageUrl(i)}
                alt=""
                onLoad={(e) => onImageLoaded(i, e.currentTarget.naturalWidth, e.currentTarget.naturalHeight)}
              />
            ))}
          </div>
        </div>
      )}

      {/* Brief confirmation that a new chapter opened */}
      {arrivedLabel && !loading && (
        <div className="pointer-events-none absolute left-1/2 top-16 z-10 -translate-x-1/2 rounded-full bg-black/80 px-4 py-1.5 text-sm text-white shadow-lg backdrop-blur">
          {arrivedLabel}
        </div>
      )}

      {/* ── Top chrome ── */}
      {chromeVisible && !loading && (
        <div className="absolute inset-x-0 top-0 flex items-center gap-2 bg-black/70 px-3 py-2 text-white backdrop-blur" data-tour="reader-top">
          <button onClick={() => router.back()} className="rounded p-1.5 hover:bg-white/10" title="Back">
            <ArrowLeft className="h-5 w-5" />
          </button>
          <div className="min-w-0 flex-1">
            <div className="truncate text-sm font-medium">{chapters?.title ?? previewTitle}</div>
            <div className="truncate text-xs text-white/60">
              {activeLabel}
              {streaming && streamSource && activeChapterNumber === chapterNumber && <span className="text-white/40"> · {streamSource}</span>}
              {nextChapterName && <span className="text-white/40"> · next: {nextChapterName}</span>}
              {isPreview ? " · Preview" : ""}
            </div>
          </div>
          {isPreview && (
            <button onClick={() => void downloadPreviewChapter()} className="rounded p-1.5 hover:bg-white/10" title="Download this chapter (requires the series in your library)">
              <Download className="h-5 w-5" />
            </button>
          )}
          {!isPreview && activeChapterObj && (
            <button onClick={() => void toggleBookmark()} className="rounded p-1.5 hover:bg-white/10" title={activeChapterObj.bookmarked ? "Remove bookmark" : "Bookmark chapter"}>
              <Bookmark className={`h-5 w-5 ${activeChapterObj.bookmarked ? "fill-current text-pink-400" : ""}`} />
            </button>
          )}
          {!isPreview && streaming && streamSourceCount > 1 && activeChapterNumber === chapterNumber && (
            <button
              onClick={() => void switchSource()}
              disabled={switchingSource}
              className="rounded p-1.5 hover:bg-white/10 disabled:opacity-50"
              title={`Reading from ${streamSource ?? "a source"}. Load this chapter from another source`}
            >
              {switchingSource ? <Loader2 className="h-5 w-5 animate-spin" /> : <Shuffle className="h-5 w-5" />}
            </button>
          )}
          <button onClick={() => setChaptersOpen((v) => !v)} className="rounded p-1.5 hover:bg-white/10" title="Chapters">
            <List className="h-5 w-5" />
          </button>
          <button onClick={() => setSettingsOpen((v) => !v)} className="rounded p-1.5 hover:bg-white/10" title="Reader settings">
            <Settings2 className="h-5 w-5" />
          </button>
        </div>
      )}

      {/* ── Chapter list drawer ── */}
      {chaptersOpen && (
        <ChapterListDrawer
          isPreview={isPreview}
          previewOrder={previewOrder}
          previewChapterIndex={isContinuous ? (activeSeg.previewIndex ?? previewChapterIndex) : previewChapterIndex}
          libraryChapters={chapters?.chapters ?? null}
          currentNumber={activeChapterNumber}
          onClose={() => setChaptersOpen(false)}
          // chapterNumber stays the OPENING chapter while infinite scroll moves on,
          // so picking it again must scroll back to it (or reload it once pruned
          // out of the strip) instead of doing nothing.
          onPickLibrary={(num) => {
            const k = isContinuous ? segments.findIndex((s) => s.chapterNumber === num) : -1;
            if (k >= 0) pageRefs.current.get(segOffsets[k] ?? 0)?.scrollIntoView();
            else if (num !== chapterNumber) { setOpeningLabel(null); setChapterNumber(num); }
            else if (isContinuous) { restoredRef.current = null; setReloadNonce((n) => n + 1); }
            setChaptersOpen(false);
          }}
          onPickPreview={(idx) => {
            const k = isContinuous ? segments.findIndex((s) => s.previewIndex === idx) : -1;
            if (k >= 0) pageRefs.current.get(segOffsets[k] ?? 0)?.scrollIntoView();
            else if (idx !== previewChapterIndex) { setOpeningLabel(null); setPreviewChapterIndex(idx); }
            else if (isContinuous) { restoredRef.current = null; setReloadNonce((n) => n + 1); }
            setChaptersOpen(false);
          }}
        />
      )}

      {/* ── Bottom chrome ── */}
      {chromeVisible && !loading && !error && activePageCount > 0 && (
        <div className="absolute inset-x-0 bottom-0 flex items-center gap-3 bg-black/70 px-4 py-2.5 text-white backdrop-blur" data-tour="reader-bottom">
          <button onClick={() => goToChapter(-1)} className="rounded p-1.5 hover:bg-white/10" title="Previous chapter">
            <ChevronLeft className="h-5 w-5" />
          </button>
          <div className="flex-1" dir={isRtl && !isContinuous ? "rtl" : "ltr"}>
            <Slider
              value={[Math.min(currentPage, Math.max(0, activePageCount - 1))]}
              min={0}
              max={Math.max(0, activePageCount - 1)}
              step={1}
              onValueChange={(v) => {
                const target = v[0] ?? 0;
                setCurrentPage(target);
                if (isContinuous) pageRefs.current.get((segOffsets[activeSegIndex] ?? 0) + target)?.scrollIntoView();
              }}
            />
          </div>
          {settings.showPageNumber && (
            <span className="shrink-0 text-xs tabular-nums text-white/70">
              {Math.min(currentPage + 1, activePageCount)} / {activePageCount}
            </span>
          )}
          <button onClick={() => goToChapter(1)} className="rounded p-1.5 hover:bg-white/10" title="Next chapter">
            <ChevronRight className="h-5 w-5" />
          </button>
        </div>
      )}

      {/* ── Settings panel ── */}
      {settingsOpen && (
        <div className="absolute right-0 top-12 bottom-0 w-80 max-w-[90vw] overflow-y-auto bg-zinc-900/95 p-4 text-white backdrop-blur border-l border-white/10">
          <div className="mb-3 flex items-center justify-between">
            <h2 className="text-sm font-semibold">Reader Settings</h2>
            <button onClick={() => setSettingsOpen(false)} className="rounded p-1 hover:bg-white/10"><X className="h-4 w-4" /></button>
          </div>
          <div className="space-y-4 text-sm">
            <div className="space-y-1.5">
              <Label>Reading mode {settings.mode === "auto" && !seriesModeOverride ? `(auto → ${resolvedMode})` : ""}</Label>
              <Select
                value={seriesModeOverride ?? settings.mode}
                onValueChange={(v) => {
                  const mode = v as ReaderMode;
                  if (!isPreview && seriesId) {
                    // Per-series override; "auto" clears it.
                    setSeriesModeOverride(mode === "auto" ? null : mode);
                    try {
                      if (mode === "auto") localStorage.removeItem(seriesModeKey(seriesId));
                      else localStorage.setItem(seriesModeKey(seriesId), mode);
                    } catch { /* ignore */ }
                  } else {
                    persistSettings({ ...settings, mode });
                  }
                }}
              >
                <SelectTrigger className="bg-zinc-800 border-white/10"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectItem value="auto">Auto (smart detect)</SelectItem>
                  <SelectItem value="paged">Paged — left to right</SelectItem>
                  <SelectItem value="paged-rtl">Paged — right to left</SelectItem>
                  <SelectItem value="double">Double page</SelectItem>
                  <SelectItem value="webtoon">Webtoon (no gaps)</SelectItem>
                  <SelectItem value="longstrip">Long strip (width-matched)</SelectItem>
                  <SelectItem value="vertical">Vertical (with gaps)</SelectItem>
                </SelectContent>
              </Select>
              {!isPreview && <p className="text-[11px] text-white/50">Choice is remembered per series; “Auto” follows the chapter’s detected layout.</p>}
            </div>

            {!isContinuous && (
              <div className="space-y-1.5">
                <Label>Page fit</Label>
                <Select value={settings.fit} onValueChange={(v) => persistSettings({ ...settings, fit: v as FitMode })}>
                  <SelectTrigger className="bg-zinc-800 border-white/10"><SelectValue /></SelectTrigger>
                  <SelectContent>
                    <SelectItem value="width">Fit width</SelectItem>
                    <SelectItem value="height">Fit height</SelectItem>
                    <SelectItem value="original">Original size</SelectItem>
                  </SelectContent>
                </Select>
              </div>
            )}

            {isContinuous && (
              <div className="space-y-1.5">
                <Label>Page width — {settings.maxWidthPct}% of screen</Label>
                <Slider
                  value={[settings.maxWidthPct]}
                  min={20} max={100} step={5}
                  onValueChange={(v) => persistSettings({ ...settings, maxWidthPct: v[0] ?? 60 })}
                />
                <p className="text-[11px] text-white/50">
                  Auto-resize: every page is scaled to this same width, so mixed-size pages line up.
                </p>
              </div>
            )}

            {isContinuous && (
              <div className="space-y-1.5">
                <Label>Click-to-scroll step — {settings.tapAdvancePct}% of screen</Label>
                <Slider
                  value={[settings.tapAdvancePct]}
                  min={20} max={100} step={10}
                  onValueChange={(v) => persistSettings({ ...settings, tapAdvancePct: v[0] ?? 80 })}
                />
                <p className="text-[11px] text-white/50">
                  Tap the right side (or Space / ↓) to scroll forward by this much; tap the left side (or ↑) to scroll back.
                </p>
              </div>
            )}

            {resolvedMode === "vertical" && (
              <div className="space-y-1.5">
                <Label>Gap between pages — {settings.gapPx}px</Label>
                <Slider value={[settings.gapPx]} min={0} max={48} step={4}
                  onValueChange={(v) => persistSettings({ ...settings, gapPx: v[0] ?? 12 })} />
              </div>
            )}

            <div className="space-y-1.5">
              <Label>Background</Label>
              <Select value={settings.background} onValueChange={(v) => persistSettings({ ...settings, background: v as ReaderSettings["background"] })}>
                <SelectTrigger className="bg-zinc-800 border-white/10"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectItem value="black">Black</SelectItem>
                  <SelectItem value="gray">Dark gray</SelectItem>
                  <SelectItem value="white">White</SelectItem>
                </SelectContent>
              </Select>
            </div>

            {!isContinuous && (
              <div className="space-y-1.5">
                <Label>Preload pages — {settings.preload}</Label>
                <Slider value={[settings.preload]} min={0} max={10} step={1}
                  onValueChange={(v) => persistSettings({ ...settings, preload: v[0] ?? 4 })} />
              </div>
            )}

            <ToggleRow label="Tap zones (sides turn pages · tap to scroll)" checked={settings.tapNavigation}
              onChange={(v) => persistSettings({ ...settings, tapNavigation: v })} />
            {isContinuous && (
              <ToggleRow label="Infinite scroll (roll into next chapter)" checked={settings.infiniteScroll}
                onChange={(v) => persistSettings({ ...settings, infiniteScroll: v })} />
            )}
            {isContinuous && settings.infiniteScroll && (
              <ToggleRow label="Stop flicks at chapter breaks" checked={settings.pauseAtBreaks}
                onChange={(v) => persistSettings({ ...settings, pauseAtBreaks: v })} />
            )}
            <ToggleRow label="Show page number" checked={settings.showPageNumber}
              onChange={(v) => persistSettings({ ...settings, showPageNumber: v })} />
            {!isContinuous && (
              <ToggleRow label="Chapter transition screen (finished · up next)" checked={settings.chapterTransition}
                onChange={(v) => persistSettings({ ...settings, chapterTransition: v })} />
            )}
            {!isPreview && (
              <ToggleRow label="Mark read on last page" checked={settings.autoMarkRead}
                onChange={(v) => persistSettings({ ...settings, autoMarkRead: v })} />
            )}

            {/* ── Keyboard shortcuts ── */}
            <div className="border-t border-white/10 pt-3">
              <div className="mb-2 flex items-center justify-between">
                <Label>Keyboard shortcuts</Label>
                <button
                  onClick={() => persistSettings({ ...settings, hotkeys: { ...DEFAULT_HOTKEYS } })}
                  className="text-[11px] text-white/50 underline-offset-2 hover:text-white hover:underline"
                >
                  Reset defaults
                </button>
              </div>
              <div className="space-y-1">
                {HOTKEY_ACTIONS.map(({ action, label }) => (
                  <div key={action} className="flex items-center justify-between gap-2">
                    <span className="truncate text-[13px] text-white/80">{label}</span>
                    <button
                      onClick={() => setCapturingAction((cur) => (cur === action ? null : action))}
                      className={`min-w-[64px] shrink-0 rounded border px-2 py-1 text-center text-xs font-medium transition-colors ${
                        capturingAction === action
                          ? "border-pink-400 bg-pink-400/20 text-pink-200 animate-pulse"
                          : "border-white/15 bg-zinc-800 text-white hover:bg-zinc-700"
                      }`}
                      title="Click, then press a key to rebind"
                    >
                      {capturingAction === action ? "Press a key…" : keyLabel(settings.hotkeys[action])}
                    </button>
                  </div>
                ))}
              </div>
              <p className="mt-2 text-[11px] text-white/50">
                Click a key, then press the new one. Esc while rebinding cancels. Arrow keys turn
                pages / scroll — they never skip chapters. In right-to-left mode ← reads forward.
              </p>
            </div>

            {/* ── Cache ── */}
            <div className="border-t border-white/10 pt-3">
              <Label>Streamed image cache</Label>
              <p className="mt-1 mb-2 text-[11px] text-white/50">
                Pages read live from a source (not downloaded) are cached in memory for smooth
                scrolling. Clear it if a source served a stale or broken image.
              </p>
              <ToggleRow label="Clear the cache when I exit the reader" checked={settings.autoClearCache}
                onChange={(v) => persistSettings({ ...settings, autoClearCache: v })} />
              <div className="mt-2" />
              <Button
                variant="secondary" size="sm"
                className="w-full"
                disabled={clearingCache}
                onClick={async () => {
                  setClearingCache(true);
                  try {
                    const res = await readerService.clearStreamCache();
                    toast.success(res.cleared > 0 ? `Cleared ${res.cleared} cached page image${res.cleared === 1 ? "" : "s"}.` : "Cache was already empty.");
                  } catch {
                    toast.error("Couldn't clear the cache.");
                  } finally {
                    setClearingCache(false);
                  }
                }}
              >
                {clearingCache ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Trash2 className="mr-2 h-4 w-4" />}
                Clear reader cache (web pages)
              </Button>
            </div>

            {!isPreview && activeChapterObj && (
              <div className="border-t border-white/10 pt-3">
                <Button
                  variant="secondary" size="sm" className="w-full"
                  onClick={() => {
                    if (!seriesId || activeChapterNumber == null) return;
                    const num = activeChapterNumber;
                    const nextCompleted = !activeChapterObj.isCompleted;
                    void readerService.markChapters(seriesId, [num], nextCompleted).then(() => {
                      setChapters((prev) => prev && {
                        ...prev,
                        chapters: prev.chapters.map((c) => c.number === num ? { ...c, isCompleted: nextCompleted, progress: nextCompleted ? 1 : 0 } : c),
                      });
                    });
                  }}
                >
                  {activeChapterObj.isCompleted ? "Mark chapter unread" : "Mark chapter read"}
                </Button>
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

/**
 * A chapter break in the continuous strip — between two chapters, and (with
 * its buttons) at the end of the strip. Made to be noticed mid-scroll: it used
 * to be a line of dim 11px text, which is easy to scroll straight past and end
 * up deep in the next chapter without ever knowing one had ended.
 *
 * - Its own dark surface with the theme accent along both edges, so it stands
 *   out against any artwork and on every reader background, white included.
 * - Exactly as wide as the page column, so it lines up with the pages above
 *   and below; long chapter names wrap inside it.
 * - The next chapter's name in large type.
 *
 * `tall` fills the screen (min-h-dvh, not a padding: see the divider render for
 * why that height has to be guaranteed); otherwise it rests at 60%.
 *
 * Hub twin: ChapterBreak in ui/reader/ReaderOverlays.kt.
 */
function ChapterBreak({
  finishedLabel, nextLabel, caughtUp = false, tall, children,
}: {
  finishedLabel: string;
  nextLabel: string | null;
  /** No next chapter at all: say so where "Up next" would be. */
  caughtUp?: boolean;
  tall: boolean;
  children?: React.ReactNode;
}) {
  return (
    <div
      className={`flex w-full min-w-0 shrink-0 flex-col items-center justify-center px-6 py-14 text-center text-white ${
        tall ? "min-h-dvh" : "min-h-[60dvh]"
      }`}
      style={{
        // The tint over a solid base, never instead of one: on the white reader
        // background a translucent edge let the page show through.
        background:
          "linear-gradient(to bottom, hsl(var(--primary) / 0.16), transparent 28%, transparent 72%, hsl(var(--primary) / 0.16)) #09090b",
        borderTop: "2px solid hsl(var(--primary) / 0.7)",
        borderBottom: "2px solid hsl(var(--primary) / 0.7)",
      }}
    >
      <CheckCircle2 className="h-8 w-8 text-primary" aria-hidden />
      <div className="mt-3 text-xs font-semibold uppercase tracking-[0.2em] text-white/50">Finished</div>
      <div className="mt-1 max-w-md min-w-0 break-words text-base font-medium text-white/80 sm:text-lg">{finishedLabel}</div>
      <div className="my-6 flex w-full max-w-64 items-center gap-3" aria-hidden>
        <div className="h-px flex-1 bg-white/15" />
        {nextLabel && <ChevronsDown className="h-5 w-5 text-primary" />}
        <div className="h-px flex-1 bg-white/15" />
      </div>
      {nextLabel ? (
        <>
          <div className="text-xs font-semibold uppercase tracking-[0.2em] text-white/50">Up next</div>
          <div className="mt-1 max-w-lg min-w-0 break-words text-2xl font-bold leading-tight text-primary sm:text-3xl">{nextLabel}</div>
        </>
      ) : caughtUp ? (
        <div className="text-sm text-white/50">You&apos;re all caught up.</div>
      ) : null}
      {children}
    </div>
  );
}

/**
 * Footer of a continuous (webtoon / long-strip / vertical) chapter. With infinite
 * scroll on, the next chapter appends automatically before this is reached, so it
 * mostly surfaces at the very end of a series or when appending failed.
 */
function EndOfChapter({
  chapterLabel, nextLabel, hasNext, hasPrev, infinite, onNext, onPrev, onExit,
}: {
  chapterLabel: string;
  nextLabel: string | null;
  hasNext: boolean;
  hasPrev: boolean;
  infinite: boolean;
  onNext: () => void;
  onPrev: () => void;
  onExit: () => void;
}) {
  return (
    // Always tall, so this fills the screen like a real page — see the
    // matching comment on the inter-segment divider above for why the height
    // needs to be guaranteed: a late-shrinking last-page image (e.g. a
    // scanlator's wide/short credits banner) needs guaranteed scroll distance
    // below it for the "am I at the bottom" page tracker to ever register it as
    // the current page and mark it read. Same block as a break, so when the
    // next chapter lands and a break takes its place, nothing changes shape.
    <div className="flex w-full justify-center" onClick={(e) => e.stopPropagation()}>
      <ChapterBreak
        finishedLabel={chapterLabel}
        nextLabel={hasNext ? nextLabel : null}
        caughtUp={!hasNext}
        tall
      >
        <div className="mt-8 flex flex-wrap items-center justify-center gap-2">
          {hasPrev && (
            <Button variant="secondary" onClick={onPrev} className="gap-1.5">
              <ChevronLeft className="h-4 w-4" />
              Previous
            </Button>
          )}
          {hasNext ? (
            <Button onClick={onNext} className="gap-1.5">
              Next chapter
              <ChevronRight className="h-4 w-4" />
            </Button>
          ) : (
            <Button variant="secondary" onClick={onExit}>
              Back to series
            </Button>
          )}
        </div>
        {hasNext && <p className="mt-4 text-xs text-white/40">{infinite ? "keep scrolling to continue" : "or press →"}</p>}
      </ChapterBreak>
    </div>
  );
}

/**
 * Paged-mode chapter transition — rendered as a standalone "page" between two
 * chapters. Taps flow through to the reader's page-turn zones (so one click in
 * the forward zone enters the next chapter), while the explicit buttons give a
 * direct way to jump forward/back.
 */
function ChapterTransition({
  finishedLabel, nextLabel, hasNext, hasPrev, onNext, onPrev, onPrevChapter, onExit,
}: {
  finishedLabel: string;
  nextLabel: string | null;
  hasNext: boolean;
  hasPrev: boolean;
  onNext: () => void;
  onPrev: () => void;
  onPrevChapter: () => void;
  onExit: () => void;
}) {
  return (
    <div className="flex h-full w-full flex-col items-center justify-center gap-6 px-6 text-center text-white">
      <div>
        <div className="text-xs uppercase tracking-[0.15em] text-white/35">Finished</div>
        <div className="mt-1 text-base font-medium text-white/85">{finishedLabel}</div>
      </div>
      {hasNext && nextLabel ? (
        <div>
          <div className="text-xs uppercase tracking-[0.15em] text-white/35">Up next</div>
          <div className="mt-1 text-base font-medium text-primary">{nextLabel}</div>
        </div>
      ) : (
        <div className="text-sm text-white/50">You&apos;re all caught up.</div>
      )}
      <div className="flex flex-wrap items-center justify-center gap-2">
        <Button variant="secondary" onClick={(e) => { e.stopPropagation(); onPrev(); }} className="gap-1.5">
          <ChevronLeft className="h-4 w-4" />
          Back a page
        </Button>
        {hasPrev && (
          <Button variant="secondary" onClick={(e) => { e.stopPropagation(); onPrevChapter(); }}>
            Previous chapter
          </Button>
        )}
        {hasNext ? (
          <Button onClick={(e) => { e.stopPropagation(); onNext(); }} className="gap-1.5">
            Next chapter
            <ChevronRight className="h-4 w-4" />
          </Button>
        ) : (
          <Button variant="secondary" onClick={(e) => { e.stopPropagation(); onExit(); }}>
            Back to series
          </Button>
        )}
      </div>
    </div>
  );
}

/**
 * Locked/paid chapter view. Purchase happens on the source site (extensions
 * expose no in-app buy), so the button opens it in a new tab — window.open is
 * primary (the app's proven cross-wrapper path for web/mobile/exe) and the
 * anchor href is the backup when a wrapper blocks the popup. Living in the reader
 * means unlocking never requires exiting and re-entering.
 */
function LockedChapterScreen({
  chapterLabel, url, hasPrev, hasNext, checking, autoBuying, autoBuyError, onCheckNow, onPrev, onNext, onExit,
}: {
  chapterLabel: string;
  url: string | null;
  hasPrev: boolean;
  hasNext: boolean;
  checking: boolean;
  /** Auto-buy is buying this chapter on the source right now. */
  autoBuying: boolean;
  /** Why auto-buy couldn't buy it (which requirement failed), or null. */
  autoBuyError: string | null;
  onCheckNow: () => void;
  onPrev: () => void;
  onNext: () => void;
  onExit: () => void;
}) {
  return (
    <div className="flex h-full w-full flex-col items-center justify-center gap-6 px-6 text-center text-white">
      <Lock className="h-10 w-10 text-violet-400" />
      <div>
        <div className="text-xs uppercase tracking-[0.15em] text-white/35">Locked chapter</div>
        <div className="mt-1 text-base font-medium text-white/85">{chapterLabel}</div>
        <p className="mx-auto mt-2 max-w-xs text-sm text-white/50">
          This is a paid chapter. Buy it on the source site, then come back to this
          tab — it checks automatically and opens the chapter once it&apos;s unlocked.
        </p>
      </div>
      {autoBuying && (
        <div className="inline-flex items-center gap-2 rounded-lg border border-violet-400/30 bg-violet-500/10 px-4 py-2.5 text-sm text-violet-100">
          <span className="h-3.5 w-3.5 animate-spin rounded-full border-2 border-violet-200/30 border-t-violet-100" />
          Auto-buy is buying this chapter on the source…
        </div>
      )}
      {autoBuyError && (
        <div className="max-w-sm rounded-lg border border-amber-400/30 bg-amber-500/10 px-4 py-3 text-left text-sm text-amber-100">
          <div className="font-medium">Auto-buy couldn&apos;t buy this chapter</div>
          <div className="mt-1 text-amber-100/80">{autoBuyError}</div>
        </div>
      )}
      {url ? (
        <a
          href={url}
          target="_blank"
          rel="noopener noreferrer"
          onClick={(e) => {
            const w = window.open(url, "_blank", "noopener,noreferrer");
            if (w) e.preventDefault(); // popup handled it; otherwise let the link navigate
          }}
          className="inline-flex items-center gap-2 rounded-full bg-violet-500 px-5 py-2.5 text-sm font-medium text-white shadow-lg transition-colors hover:bg-violet-400"
        >
          <ExternalLink className="h-4 w-4" />
          Buy / unlock on source
        </a>
      ) : (
        <div className="text-sm text-white/40">No purchase link is available from the source.</div>
      )}
      <button
        type="button"
        onClick={onCheckNow}
        disabled={checking}
        className="inline-flex items-center gap-2 rounded-full border border-white/20 bg-white/[0.06] px-4 py-2 text-sm text-white/80 transition-colors hover:bg-white/[0.12] disabled:cursor-not-allowed disabled:opacity-60"
      >
        {checking ? (
          <>
            <span className="h-3.5 w-3.5 animate-spin rounded-full border-2 border-white/30 border-t-white/90" />
            Checking…
          </>
        ) : (
          "I bought it — check again"
        )}
      </button>
      <div className="flex flex-wrap items-center justify-center gap-2">
        {hasPrev && (
          <Button variant="secondary" onClick={onPrev} className="gap-1.5">
            <ChevronLeft className="h-4 w-4" />
            Previous
          </Button>
        )}
        {hasNext && (
          <Button variant="secondary" onClick={onNext} className="gap-1.5">
            Next
            <ChevronRight className="h-4 w-4" />
          </Button>
        )}
        <Button variant="ghost" onClick={onExit} className="text-white/70 hover:text-white">
          Back to series
        </Button>
      </div>
    </div>
  );
}

/**
 * Slide-in list of every chapter with a Read/jump button and read-state marks.
 * Works for both library reading (numbered chapters, progress/bookmarks) and
 * preview reading (source chapter order). Newest chapters at the top.
 */
function ChapterListDrawer({
  isPreview, previewOrder, previewChapterIndex, libraryChapters, currentNumber,
  onClose, onPickLibrary, onPickPreview,
}: {
  isPreview: boolean;
  previewOrder: PreviewChapter[] | null;
  previewChapterIndex: number;
  libraryChapters: ReaderChapter[] | null;
  currentNumber: number | null;
  onClose: () => void;
  onPickLibrary: (num: number) => void;
  onPickPreview: (idx: number) => void;
}) {
  const [query, setQuery] = useState("");
  const activeRef = useRef<HTMLButtonElement>(null);
  const q = query.trim().toLowerCase();

  // Newest first for display, regardless of the internal reading order.
  const libRows = useMemo(() => {
    const rows = [...(libraryChapters ?? [])].sort((a, b) => b.number - a.number);
    if (!q) return rows;
    return rows.filter((c) => String(c.number).includes(q) || (c.name ?? "").toLowerCase().includes(q));
  }, [libraryChapters, q]);
  const pvRows = useMemo(() => {
    const rows = [...(previewOrder ?? [])].sort((a, b) => b.index - a.index);
    if (!q) return rows;
    return rows.filter((c) => String(c.index + 1).includes(q) || (c.name ?? "").toLowerCase().includes(q));
  }, [previewOrder, q]);

  // Jump to the current chapter when the drawer opens.
  useEffect(() => {
    activeRef.current?.scrollIntoView({ block: "center" });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const rowCount = isPreview ? pvRows.length : libRows.length;

  return (
    <div className="absolute right-0 top-12 bottom-0 z-20 flex w-80 max-w-[90vw] flex-col bg-zinc-900/95 text-white backdrop-blur border-l border-white/10">
      <div className="flex items-center justify-between px-4 py-3 border-b border-white/10">
        <h2 className="text-sm font-semibold">Chapters</h2>
        <button onClick={onClose} className="rounded p-1 hover:bg-white/10"><X className="h-4 w-4" /></button>
      </div>
      <div className="border-b border-white/10 px-3 py-2">
        <div className="relative">
          <Search className="pointer-events-none absolute left-2.5 top-1/2 h-3.5 w-3.5 -translate-y-1/2 text-white/40" />
          <input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="Filter by number or title…"
            className="w-full rounded-md border border-white/10 bg-white/[0.05] py-1.5 pl-8 pr-2 text-sm text-white placeholder:text-white/35 focus:outline-none focus:ring-1 focus:ring-white/20"
          />
        </div>
      </div>
      <div className="flex-1 overflow-y-auto py-1">
        {rowCount === 0 ? (
          <div className="px-4 py-8 text-center text-xs text-white/40">No chapters match.</div>
        ) : isPreview
          ? pvRows.map((c) => {
              const active = c.index === previewChapterIndex;
              return (
                <button
                  key={c.index}
                  ref={active ? activeRef : undefined}
                  onClick={() => onPickPreview(c.index)}
                  className={`flex w-full items-center gap-2 px-4 py-2 text-left text-sm hover:bg-white/[0.06] ${active ? "bg-white/[0.08] font-medium" : ""}`}
                >
                  <span className="min-w-0 flex-1 truncate">{c.name || `Chapter ${c.index + 1}`}</span>
                  {active && <span className="shrink-0 text-[11px] text-primary">reading</span>}
                </button>
              );
            })
          : libRows.map((c) => {
              const active = c.number === currentNumber;
              return (
                // Every numbered chapter is selectable — undownloaded ones stream
                // live from the source (or show the buy screen when locked).
                <button
                  key={c.number}
                  ref={active ? activeRef : undefined}
                  onClick={() => onPickLibrary(c.number)}
                  className={`flex w-full items-center gap-2 px-4 py-2 text-left text-sm hover:bg-white/[0.06] ${active ? "bg-white/[0.08]" : ""}`}
                >
                  <span className="w-4 shrink-0">
                    {c.isCompleted
                      ? <Check className="h-3.5 w-3.5 text-emerald-400" />
                      : c.progress > 0
                        ? <span className="text-[10px] tabular-nums text-primary">{Math.round(c.progress * 100)}%</span>
                        : null}
                  </span>
                  <span className={`min-w-0 flex-1 truncate ${c.isCompleted ? "text-white/50" : ""} ${active ? "font-medium" : ""}`}>
                    {c.name || `Chapter ${c.number}`}
                  </span>
                  {c.locked
                    ? <Lock className="h-3 w-3 shrink-0 text-violet-400" />
                    : !c.filename && <span className="shrink-0 text-[10px] uppercase tracking-wide text-white/30" title="Not downloaded — streams live">web</span>}
                  {c.bookmarked && <Bookmark className="h-3 w-3 shrink-0 fill-pink-500 text-pink-500" />}
                  {active && <span className="shrink-0 text-[11px] text-primary">reading</span>}
                </button>
              );
            })}
      </div>
    </div>
  );
}

function ToggleRow({ label, checked, onChange }: { label: string; checked: boolean; onChange: (v: boolean) => void }) {
  return (
    <div className="flex items-center justify-between gap-3">
      <Label className="text-sm font-normal">{label}</Label>
      <Switch checked={checked} onCheckedChange={onChange} />
    </div>
  );
}

export default function ReaderPage() {
  return (
    <Suspense fallback={<div className="fixed inset-0 bg-black" />}>
      <ReaderInner />
    </Suspense>
  );
}
