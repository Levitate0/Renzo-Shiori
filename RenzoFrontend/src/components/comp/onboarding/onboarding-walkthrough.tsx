"use client";

import React, { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import {
  Library,
  Search as SearchIcon,
  Compass,
  BookOpen,
  DownloadCloud,
  Palette,
  ShieldCheck,
  Rocket,
  ChevronLeft,
  ChevronRight,
  X,
  ListFilter,
  EyeOff,
  LayoutGrid,
  Plus,
  MousePointerClick,
  ListOrdered,
  Plug,
  BookOpenText,
  Bell,
  History,
  Sparkles,
  List,
  Activity,
  Users,
  UserRound,
  Settings,
  CircleUser,
} from "lucide-react";
import { usePathname, useRouter } from "next/navigation";
import { useQueryClient } from "@tanstack/react-query";
import { Button } from "@/components/ui/button";
import { RenzoBanner } from "@/components/comp/layout/renzo-banner";
import { useAuth } from "@/contexts/auth-context";
import { useSetupWizard } from "@/components/providers/setup-wizard-provider";
import { hasSeenOnboarding, markOnboarded, REPLAY_WALKTHROUGH_EVENT } from "@/lib/utils/onboarding";
import { setDemoMode, TOUR_STATE_KEY } from "@/lib/demo/demo-mode";
import { setDemoViewer } from "@/lib/demo/demo-fixtures";

interface Step {
  icon: React.ReactNode;
  title: string;
  body: string;
  /** What each control in the highlighted area does. */
  points?: string[];
  /** Page the step is shown on; the tour opens it first. */
  route?: string;
  /** data-tour id to spotlight; when present + on-screen the window anchors to it. */
  target?: string;
}

const SPOTLIGHT_PAD = 8; // px of breathing room around a highlighted element
const GAP = 12; // px between the highlighted element and the window
const TARGET_WAIT_MS = 4000; // how long a step waits for its page to draw the target

/** The example series every page of the tour opens (demo-fixtures.ts). */
const DEMO_SERIES = "00000000-0000-4000-8000-000000000001";

function readTourState(): { step?: number; returnTo?: string } | null {
  try {
    return JSON.parse(sessionStorage.getItem(TOUR_STATE_KEY) ?? "null") as { step?: number; returnTo?: string } | null;
  } catch {
    return null;
  }
}

/** "/library/?a=1" and "/library?a=1" are the same page (trailingSlash export). */
const samePage = (a: string, b: string) => a.replace(/\/(?=\?|$)/, "") === b.replace(/\/(?=\?|$)/, "");

/** First visible element carrying the given data-tour id (breakpoint-safe). */
function findTarget(id: string): HTMLElement | null {
  if (typeof document === "undefined") return null;
  for (const el of Array.from(document.querySelectorAll<HTMLElement>(`[data-tour="${id}"]`))) {
    const r = el.getBoundingClientRect();
    if (r.width > 4 && r.height > 4) return el;
  }
  return null;
}

/**
 * The walkthrough: a guided tour that opens every page the account can use and
 * spotlights its controls in anchored windows. While it runs the app shows
 * placeholder series, sources and users (demo-mode.ts) and nothing is saved,
 * so the tour looks the same for every account and never shows real data.
 * Shows once per account (see {@link hasSeenOnboarding}); re-openable from the
 * account menu. Hub twin: ui/onboarding/WalkthroughOverlay.kt.
 */
export function OnboardingWalkthrough() {
  const { user, canManage, canAdmin, canOwner, isLoading } = useAuth();
  const { isWizardActive } = useSetupWizard();
  const router = useRouter();
  const pathname = usePathname();
  const queryClient = useQueryClient();

  const [open, setOpen] = useState(false);
  const [step, setStep] = useState(0);
  const [rect, setRect] = useState<DOMRect | null>(null);
  const [pos, setPos] = useState<{ top: number; left: number; arrow: number; placement: "top" | "bottom" | "center" }>({
    top: 0,
    left: 0,
    arrow: 0,
    placement: "center",
  });
  const winRef = useRef<HTMLDivElement | null>(null);
  const dismissedRef = useRef(false);
  const returnToRef = useRef<string>("/library");

  const steps = useMemo<Step[]>(() => {
    const series = `/library/series?id=${DEMO_SERIES}`;
    const list: Step[] = [
      {
        icon: <Compass className="h-7 w-7" />,
        title: "Move around",
        route: "/library",
        target: "nav",
        body: "Every page lives here: on a wide screen as tabs, on a phone behind the ☰ menu. The tour now opens each one in turn.",
      },
      {
        icon: <SearchIcon className="h-7 w-7" />,
        title: "Find anything",
        route: "/library",
        target: "search",
        body: "Search filters the page you're on. On Browse it searches every source you've switched on. ⌘/Ctrl+K jumps here from anywhere.",
      },
      {
        icon: <Library className="h-7 w-7" />,
        title: "Library",
        route: "/library",
        target: "series-card",
        body: "Everything you follow, as covers. These are example series; yours appear here. Click a cover to open the series.",
      },
      {
        icon: <ListFilter className="h-7 w-7" />,
        title: "Filter the library",
        route: "/library",
        target: "library-filters",
        body: "Narrow the grid down. Next to this box sit the other filters:",
        points: [
          "Status: All, Active, Paused, Unassigned or Completed, each with its count",
          "Collections, genres and sources",
        ],
      },
      {
        icon: <EyeOff className="h-7 w-7" />,
        title: "18+ titles",
        route: "/library",
        target: "adult-toggle",
        body: "Hides or shows adult titles. The same switch is on Browse, and it remembers your choice.",
      },
      {
        icon: <LayoutGrid className="h-7 w-7" />,
        title: "Arrange the grid",
        route: "/library",
        target: "library-view",
        body: "How the library is laid out:",
        points: [
          ...(canOwner ? ["My library / All libraries: see every account's series"] : []),
          "Sort alphabetically or by last change",
          "Card size",
          "Track all: link every series to your tracker at once",
        ],
      },
      {
        icon: <Plus className="h-7 w-7" />,
        title: "Add a series",
        route: "/library",
        target: "add-series",
        body: "Search your sources by title, pick the sources to follow, and new chapters download on their own.",
      },
      {
        icon: <MousePointerClick className="h-7 w-7" />,
        title: "A series page",
        route: series,
        target: "series-actions",
        body: "Everything about one series. The buttons:",
        points: [
          "Read: picks up where you left off",
          "Collect: add it to your own collections",
          "Track: sync progress to AniList, MyAnimeList and others",
          ...(canManage
            ? [
                "Pause downloads",
                "Hide decimals: hide .5 chapters",
                "Prioritize free: take a free copy from another source first",
                "Auto-buy: buy paid chapters when you reach them",
              ]
            : []),
          ...(canManage ? ["More: refresh, verify files, mark 18+, delete"] : []),
        ],
      },
      {
        icon: <ListOrdered className="h-7 w-7" />,
        title: "Chapters",
        route: series,
        target: "series-chapters",
        body: "Every chapter from every source in one list. Click one to read it. You can also mark chapters read or unread, and see which are downloaded or still missing.",
      },
      {
        icon: <Plug className="h-7 w-7" />,
        title: "Sources for this series",
        route: series,
        target: "series-sources",
        body: canManage
          ? "Where chapters come from. Drag to set which source is tried first, switch sources off, add more, and see recent downloads below."
          : "Where chapters come from, in the order they're tried, and the latest downloads.",
      },
      {
        icon: <BookOpen className="h-7 w-7" />,
        title: "The reader",
        route: `/reader?seriesId=${DEMO_SERIES}&chapter=7`,
        target: "reader-top",
        body: "Tap the page to show or hide these bars.",
        points: ["Back to the series", "Switch source, if this one is having trouble", "Chapter list", "Reader settings: paged or long strip, fit, direction, tap zones, keys"],
      },
      {
        icon: <BookOpenText className="h-7 w-7" />,
        title: "Turn pages",
        route: `/reader?seriesId=${DEMO_SERIES}&chapter=7`,
        target: "reader-bottom",
        body: "Previous and next chapter, and a slider to jump to any page. Progress saves as you read and syncs to your trackers.",
      },
      {
        icon: <Bell className="h-7 w-7" />,
        title: "Updates",
        route: "/updates",
        target: "updates-header",
        body: canManage
          ? "New chapters and newly added series, newest first. Update now checks every source straight away."
          : "New chapters and newly added series, newest first.",
      },
      {
        icon: <Bell className="h-7 w-7" />,
        title: "Grouped by day",
        route: "/updates",
        target: "feed-group",
        body: "Click a row to read that chapter. Rows from one series fold together, and you can open them up.",
      },
      {
        icon: <History className="h-7 w-7" />,
        title: "History",
        route: "/history",
        target: "feed-group",
        body: "What you've read, by day. Click a row to go back to that chapter.",
      },
      {
        icon: <Sparkles className="h-7 w-7" />,
        title: "Browse",
        route: "/cloud-latest",
        target: "browse-filters",
        body: "The latest series from your sources.",
        points: ["Pick one source or all of them", "Show or hide 18+", "Status and tag filters", "Card size"],
      },
      {
        icon: <Sparkles className="h-7 w-7" />,
        title: "Open a series",
        route: "/cloud-latest",
        target: "browse-card",
        body: "Click a cover for its details. From there you can read a preview straight from the source, or add it to your library.",
      },
      {
        icon: <List className="h-7 w-7" />,
        title: "Queue",
        route: "/queue",
        target: "queue-filters",
        body: "Your downloads from the last 7 days, newest first. The pills show all of them, or only completed, failed or queued ones.",
      },
      {
        icon: <List className="h-7 w-7" />,
        title: "Queue actions",
        route: "/queue",
        target: "queue-actions",
        body: "Clear completed downloads, retry or clear failed ones, and open Jobs to see the server's background work.",
      },
      {
        icon: <Activity className="h-7 w-7" />,
        title: "Status",
        route: "/status",
        target: "status-tiles",
        body: "Series that have gone quiet for too long and sources that keep failing. The tabs below list each one with the reason.",
      },
      {
        icon: <Plug className="h-7 w-7" />,
        title: "Sources",
        route: "/providers",
        target: "sources-tabs",
        body: "The sites your chapters come from.",
        points: [
          "Sources: install them and switch them on for you",
          "Default priority order: which source is tried first for new series",
          ...(canManage ? ["Health: how each source is doing", "Migrate: move series off a source that died"] : []),
        ],
      },
      {
        icon: <Plug className="h-7 w-7" />,
        title: "Switch sources on",
        route: "/providers",
        target: "sources-list",
        body: "Turn a source on to use it in Search and Browse. Each source has its own settings, such as language or image quality.",
      },
      ...(canAdmin
        ? [
            {
              icon: <Users className="h-7 w-7" />,
              title: "Users",
              route: "/users",
              target: "users-add",
              body: "Add someone and send them an invite link. Everyone gets their own library, progress and theme.",
            },
            {
              icon: <Users className="h-7 w-7" />,
              title: "Manage people",
              route: "/users",
              target: "users-list",
              body: "Change someone's role (User, Manager, Admin), pause their account, resend an invite, or remove them.",
            },
          ]
        : []),
      {
        icon: <UserRound className="h-7 w-7" />,
        title: "Your account",
        route: "/account",
        target: "section-nav",
        body: "Settings for you alone:",
        points: [
          "Account: picture, email, password",
          "Content preferences: languages, 18+",
          "Devices: where you're signed in, and TV pairing",
          "Site logins: accounts on sources with paid chapters",
          "Scrobbler: connect AniList, MyAnimeList and others",
        ],
      },
      {
        icon: <Palette className="h-7 w-7" />,
        title: "Appearance",
        route: "/appearance",
        target: "appearance-themes",
        body: "Pick a theme or your own accent colour. It saves to your account, so every device you use gets it.",
      },
      ...(canOwner
        ? [
            {
              icon: <Settings className="h-7 w-7" />,
              title: "Server settings",
              route: "/settings",
              target: "section-nav",
              body: "Only the owner sees this. It holds downloads, schedules, storage folders, sign-in and email, proxies, and extension repositories.",
            },
          ]
        : []),
      {
        icon: <DownloadCloud className="h-7 w-7" />,
        title: "Read offline",
        body: "In the Renzo Hub app (Android, Android TV and desktop) you can save chapters or whole series, read without a connection, and sync your progress when you're back online.",
      },
      {
        icon: <CircleUser className="h-7 w-7" />,
        title: "Account menu",
        route: "/library",
        target: "account",
        body: canAdmin
          ? "Users, your account, settings, appearance and sign out are all here, and Take a tour brings this tour back."
          : "Your account, appearance and sign out are all here, and Take a tour brings this tour back.",
      },
    ];
    if (canAdmin) {
      list.push({
        icon: <ShieldCheck className="h-7 w-7" />,
        title: "That's the tour",
        route: "/library",
        body: "Get started brings your own library back. Invite people from Users; each gets their own library, progress and theme.",
      });
    }
    return list;
  }, [canManage, canAdmin, canOwner]);

  const total = steps.length + 1; // +1 welcome
  const isWelcome = step === 0;
  const isLast = step === total - 1;
  const content = isWelcome ? undefined : steps[step - 1];
  const targetId = content?.target;

  // Placeholder data on, every cached real answer dropped, so each page the
  // tour opens shows example content only.
  const begin = useCallback((at = 0, returnTo?: string) => {
    returnToRef.current = returnTo ?? window.location.pathname + window.location.search;
    setDemoViewer(user ?? null);
    setDemoMode(true);
    void queryClient.resetQueries();
    setStep(at);
    setOpen(true);
  }, [user, queryClient]);

  // Auto-open once per account, after the server setup wizard is done; or
  // carry on a tour a page load interrupted.
  useEffect(() => {
    if (isLoading || isWizardActive || dismissedRef.current || open || !user) return;
    const saved = readTourState();
    if (saved) begin(saved.step ?? 0, saved.returnTo);
    else if (!hasSeenOnboarding(user)) begin();
  }, [user, isLoading, isWizardActive, open, begin]);

  useEffect(() => {
    if (open) sessionStorage.setItem(TOUR_STATE_KEY, JSON.stringify({ step, returnTo: returnToRef.current }));
  }, [open, step]);

  // Replay on demand (account menu).
  useEffect(() => {
    const onReplay = () => {
      dismissedRef.current = false;
      begin();
    };
    window.addEventListener(REPLAY_WALKTHROUGH_EVENT, onReplay);
    return () => window.removeEventListener(REPLAY_WALKTHROUGH_EVENT, onReplay);
  }, [begin]);

  const close = useCallback(() => {
    dismissedRef.current = true;
    sessionStorage.removeItem(TOUR_STATE_KEY);
    setOpen(false);
    setDemoMode(false);
    void queryClient.resetQueries();
    router.push(returnToRef.current.startsWith("/reader") || !returnToRef.current ? "/library" : returnToRef.current);
    void markOnboarded(user);
  }, [user, queryClient, router]);

  // Open the page the step belongs to.
  const route = open ? content?.route : undefined;
  useEffect(() => {
    if (!route) return;
    if (!samePage(window.location.pathname + window.location.search, route)) router.push(route);
  }, [route, router]);

  const next = useCallback(() => {
    setStep((s) => (s >= total - 1 ? (close(), s) : s + 1));
  }, [total, close]);
  const back = useCallback(() => setStep((s) => Math.max(0, s - 1)), []);

  // Track the highlighted element's rect (recompute on resize/scroll).
  useEffect(() => {
    if (!open || !targetId) {
      setRect(null);
      return;
    }
    let raf = 0;
    let scrolled = false;
    const measure = () => {
      raf = 0;
      const el = findTarget(targetId);
      if (el && !scrolled) {
        scrolled = true;
        const r = el.getBoundingClientRect();
        if (r.top < 0 || r.bottom > window.innerHeight) el.scrollIntoView({ block: "center" });
      }
      setRect(el ? el.getBoundingClientRect() : null);
    };
    const onMove = () => {
      if (!raf) raf = requestAnimationFrame(measure);
    };
    setRect(null);
    // The page may still be opening or loading: keep looking for a while, and
    // follow the target if the layout shifts under it.
    const started = Date.now();
    const poll = window.setInterval(() => {
      if (Date.now() - started > TARGET_WAIT_MS) window.clearInterval(poll);
      onMove();
    }, 150);
    window.addEventListener("resize", onMove);
    window.addEventListener("scroll", onMove, true);
    return () => {
      window.clearInterval(poll);
      if (raf) cancelAnimationFrame(raf);
      window.removeEventListener("resize", onMove);
      window.removeEventListener("scroll", onMove, true);
    };
  }, [open, targetId, step, pathname]);

  // Place the window relative to the highlighted rect (or center it).
  useLayoutEffect(() => {
    if (!open) return;
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const win = winRef.current;
    const w = win?.offsetWidth ?? Math.min(360, vw - 24);
    const h = win?.offsetHeight ?? 240;
    const margin = 12;

    if (!rect) {
      setPos({ top: Math.max(margin, (vh - h) / 2), left: Math.max(margin, (vw - w) / 2), arrow: 0, placement: "center" });
      return;
    }
    // Prefer below the target, flip above if it would run off the bottom. A
    // target too tall for either (a whole column) gets the window over its
    // lower edge instead, without an arrow.
    const below = rect.bottom + GAP;
    const fitsBelow = below + h + margin <= vh;
    const fitsAbove = rect.top - GAP - h >= margin;
    const targetCx = rect.left + rect.width / 2;
    const left = Math.min(Math.max(margin, targetCx - w / 2), vw - w - margin);
    if (!fitsBelow && !fitsAbove) {
      setPos({ top: Math.max(margin, vh - h - margin * 2), left, arrow: 0, placement: "center" });
      return;
    }
    const top = fitsBelow ? below : rect.top - GAP - h;
    const arrow = Math.min(Math.max(16, targetCx - left), w - 16);
    setPos({ top, left, arrow, placement: fitsBelow ? "bottom" : "top" });
  }, [rect, open, step, total]);

  // Keyboard: Esc skips, arrows navigate.
  useEffect(() => {
    if (!open) return;
    // Captured first, so the reader underneath doesn't also turn a page.
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") close();
      else if (e.key === "ArrowRight") next();
      else if (e.key === "ArrowLeft") back();
      else return;
      e.preventDefault();
      e.stopPropagation();
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, [open, close, next, back]);

  if (!open) return null;

  const spotlight = rect
    ? {
        top: rect.top - SPOTLIGHT_PAD,
        left: rect.left - SPOTLIGHT_PAD,
        width: rect.width + SPOTLIGHT_PAD * 2,
        height: rect.height + SPOTLIGHT_PAD * 2,
      }
    : null;

  const anchored = pos.placement !== "center";

  return (
    <div className="fixed inset-0 z-[100]" role="dialog" aria-modal="true" aria-label="Welcome walkthrough">
      {/* Backdrop — dims everything and swallows taps, so a stray click can't
          end a long tour or press a button underneath. When a target is spotlit
          the dimming is drawn by the spotlight's big box-shadow instead. */}
      <div className={`absolute inset-0 ${spotlight ? "" : "bg-black/70"}`} />

      {/* Spotlight cut-out around the highlighted element. */}
      {spotlight && (
        <div
          className="pointer-events-none absolute rounded-xl ring-2 ring-primary/70 transition-all duration-200"
          style={{
            top: spotlight.top,
            left: spotlight.left,
            width: spotlight.width,
            height: spotlight.height,
            boxShadow: "0 0 0 9999px rgba(0,0,0,0.72)",
          }}
        />
      )}

      {/* The window */}
      <div
        ref={winRef}
        className="absolute w-[min(400px,calc(100vw-24px))] overflow-hidden rounded-2xl border border-border bg-card shadow-2xl transition-[top,left] duration-200"
        style={{ top: pos.top, left: pos.left }}
        onClick={(e) => e.stopPropagation()}
      >
        {/* Arrow pointing at the target (anchored steps only). */}
        {anchored && (
          <div
            className="absolute h-3 w-3 rotate-45 border-border bg-card"
            style={
              pos.placement === "bottom"
                ? { top: -6, left: pos.arrow - 6, borderLeftWidth: 1, borderTopWidth: 1 }
                : { bottom: -6, left: pos.arrow - 6, borderRightWidth: 1, borderBottomWidth: 1 }
            }
          />
        )}

        <button
          type="button"
          onClick={close}
          aria-label="Skip"
          className="absolute right-3 top-3 z-10 inline-flex h-8 w-8 items-center justify-center rounded-full text-muted-foreground transition-colors hover:bg-foreground/10 hover:text-foreground"
        >
          <X className="h-4 w-4" />
        </button>

        <div className="px-5 pb-4 pt-5">
          {isWelcome ? (
            <div className="flex flex-col items-center text-center">
              <RenzoBanner className="h-11 sm:h-12" />
              <h2 className="mt-5 text-lg font-semibold tracking-tight">
                Welcome{user?.username ? `, ${user.username}` : ""}!
              </h2>
              <p className="mt-2 break-words text-sm leading-relaxed text-muted-foreground">
                Your self-hosted library for manga, manhwa &amp; manhua. This tour opens every page
                and shows what each button does, using example series. Your own library is hidden
                until the tour ends, and nothing you click is saved.
              </p>
            </div>
          ) : (
            content && (
              <div>
                {/* Icon beside the title keeps the window short enough to sit
                    clear of the controls it points at. */}
                <div className="flex items-center gap-3 pr-8">
                  <div className="flex h-9 w-9 shrink-0 items-center justify-center rounded-xl bg-primary/10 text-primary [&>svg]:h-5 [&>svg]:w-5">
                    {content.icon}
                  </div>
                  <h2 className="text-base font-semibold tracking-tight">{content.title}</h2>
                </div>
                <p className="mt-2.5 break-words text-sm leading-relaxed text-muted-foreground">{content.body}</p>
                {content.points && (
                  <ul className="mt-2 space-y-1 text-sm leading-snug text-muted-foreground">
                    {content.points.map((p) => (
                      <li key={p} className="flex gap-2">
                        <span className="mt-[7px] h-1 w-1 shrink-0 rounded-full bg-primary" />
                        <span className="break-words">{p}</span>
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            )
          )}
        </div>

        {/* Footer */}
        <div className="flex items-center justify-between gap-3 border-t border-border px-4 py-3">
          <button
            type="button"
            onClick={close}
            className="text-xs font-medium text-muted-foreground underline-offset-2 transition-colors hover:text-foreground hover:underline"
          >
            {isLast ? " " : "Skip"}
          </button>

          <span className="text-xs tabular-nums text-muted-foreground" aria-label={`Step ${step + 1} of ${total}`}>
            {step + 1} / {total}
          </span>

          <div className="flex items-center gap-2">
            {step > 0 && (
              <Button variant="ghost" size="sm" onClick={back} className="gap-1 px-2">
                <ChevronLeft className="h-4 w-4" />
                Back
              </Button>
            )}
            <Button size="sm" onClick={next} className="gap-1">
              {isLast ? (
                <>
                  <Rocket className="h-4 w-4" />
                  Get started
                </>
              ) : (
                <>
                  Next
                  <ChevronRight className="h-4 w-4" />
                </>
              )}
            </Button>
          </div>
        </div>
      </div>
    </div>
  );
}
