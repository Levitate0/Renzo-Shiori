/**
 * Account-wide "auto-buy paid chapters" switch, kept in the per-user
 * `preferences` blob under `autoBuyPaidChapters` (read server-side by
 * UserPriorityPrefsExtensions.GetAutoBuyPaidChapters). A series can override it.
 * Callers send only this key (pass null as the existing blob): the server
 * merges it into the stored preferences.
 */
export function parseAutoBuyPref(json?: string | null): boolean {
  if (!json) return false;
  try {
    const p = JSON.parse(json) as Record<string, unknown>;
    return typeof p === "object" && !!p && p.autoBuyPaidChapters === true;
  } catch {
    return false;
  }
}

export function mergeAutoBuyPref(existingJson: string | null | undefined, enabled: boolean): string {
  let base: Record<string, unknown> = {};
  if (existingJson) {
    try {
      const parsed = JSON.parse(existingJson) as Record<string, unknown>;
      if (typeof parsed === "object" && parsed) base = parsed;
    } catch {
      // Malformed existing blob — start fresh rather than lose the update.
    }
  }
  return JSON.stringify({ ...base, autoBuyPaidChapters: enabled });
}

/** Auto-buy's limits, as the server reads them (UserPriorityPrefsExtensions). */
export const AUTO_BUY_LIMIT_DEFAULTS = { autoBuyMaxCoins: 100, autoBuyMaxPerDay: 20 } as const;
export type AutoBuyLimitKey = keyof typeof AUTO_BUY_LIMIT_DEFAULTS;

export function parseAutoBuyLimit(json: string | null | undefined, key: AutoBuyLimitKey): number {
  try {
    const v = json ? (JSON.parse(json) as Record<string, unknown>)[key] : undefined;
    return typeof v === "number" && Number.isInteger(v) && v > 0 ? v : AUTO_BUY_LIMIT_DEFAULTS[key];
  } catch {
    return AUTO_BUY_LIMIT_DEFAULTS[key];
  }
}
