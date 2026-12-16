/**
 * Shape of the per-user appearance preferences persisted server-side (as a JSON
 * string on the User entity) and applied on login so a user's theme follows
 * their account across devices. Kept tiny and forward-compatible.
 */
export interface ThemePrefs {
  /**
   * Legacy light/dark/system mode from before the app went dark-only.
   * Kept only so old accounts' saved preferences JSON still parses; no
   * longer read or written anywhere.
   */
  theme?: "light" | "dark" | "system";
  /** Named theme preset id (renzo/amoled/midnight/…); drives the palette. */
  preset?: string;
  /** Accent preset id, or "custom". */
  accent?: string;
  /** Custom accent as "H S% L%" (only meaningful when accent === "custom"). */
  accentCustom?: string;
  /** Highest first-run walkthrough version this user has completed/skipped. */
  onboardedVersion?: number;
  /** Browse filters a new session starts with (null in a write removes them). */
  browseDefaults?: BrowseDefaults | null;
}

export interface BrowseDefaults {
  sourceId: string | null;
  genres: string[];
  excludeGenres: string[];
  /** SeriesStatus values hidden from Browse (absent in defaults saved before 2026-12-15). */
  excludeStatuses?: number[];
}

export function parseThemePrefs(json?: string | null): ThemePrefs {
  if (!json) return {};
  try {
    const p = JSON.parse(json);
    return typeof p === "object" && p ? (p as ThemePrefs) : {};
  } catch {
    return {};
  }
}

export function serializeThemePrefs(p: ThemePrefs): string {
  return JSON.stringify(p);
}
