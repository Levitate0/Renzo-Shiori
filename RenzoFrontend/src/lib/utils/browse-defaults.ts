"use client";

import { userService } from "@/lib/api/services/userService";
import { parseThemePrefs, serializeThemePrefs, type BrowseDefaults } from "@/lib/utils/theme-prefs";

/** The account's saved Browse filters, or null when none (or an empty set) was saved. */
export function readBrowseDefaults(preferences?: string | null): BrowseDefaults | null {
  const d = parseThemePrefs(preferences).browseDefaults;
  if (!d || typeof d !== "object") return null;
  const strings = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : []);
  const statuses = Array.isArray(d.excludeStatuses) ? d.excludeStatuses.filter((x): x is number => Number.isInteger(x)) : [];
  const out = { sourceId: typeof d.sourceId === "string" && d.sourceId ? d.sourceId : null, genres: strings(d.genres), excludeGenres: strings(d.excludeGenres), excludeStatuses: statuses };
  return out.sourceId || out.genres.length || out.excludeGenres.length || out.excludeStatuses.length ? out : null;
}

/** Saves (or, for an empty set, removes) the defaults. Only this key: the server merges it into the blob. */
export async function saveBrowseDefaults(d: BrowseDefaults): Promise<void> {
  const empty = !d.sourceId && d.genres.length === 0 && d.excludeGenres.length === 0 && !d.excludeStatuses?.length;
  await userService.updateMe({ preferences: serializeThemePrefs({ browseDefaults: empty ? null : d }) });
}
