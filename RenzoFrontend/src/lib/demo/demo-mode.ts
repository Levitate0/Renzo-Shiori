"use client";

import { demoGet } from "./demo-fixtures";

/**
 * Tour demo mode. While the walkthrough runs, every API call is answered from
 * placeholder data (demo-fixtures.ts) instead of the server, and every image
 * is a generated placeholder, so the tour can open each page with example
 * series, sources and users without showing anyone's real library. Writes are
 * dropped, so nothing a click does during the tour reaches the server.
 *
 * Hub twin: core/.../demo/DemoMode.kt.
 */
/** Set while a tour is running (the walkthrough keeps its step here). */
export const TOUR_STATE_KEY = "renzo:tour";

// A page load in the middle of a tour starts in demo mode straight away, so
// no real data is fetched before the walkthrough resumes.
let active = (() => {
  try { return typeof window !== "undefined" && sessionStorage.getItem(TOUR_STATE_KEY) !== null; } catch { return false; }
})();

export const DEMO_MODE_EVENT = "renzo:demo-mode";

export function isDemoMode(): boolean {
  return active;
}

export function setDemoMode(on: boolean): void {
  if (active === on) return;
  active = on;
  if (typeof window !== "undefined") window.dispatchEvent(new CustomEvent(DEMO_MODE_EVENT, { detail: on }));
}

// Sign-in and session calls stay real: the tour runs as the signed-in user.
const PASS_THROUGH = ["/api/auth/me", "/api/auth/status", "/api/auth/refresh", "/api/auth/image-token", "/api/system/version"];

/**
 * The placeholder answer for an API call, or `undefined` to let it reach the
 * server. `{ value }` wraps the answer so an intended `undefined` (a dropped
 * write) is told apart from "not handled".
 */
export function demoResponse(method: string, endpoint: string): { value: unknown } | undefined {
  if (!active) return undefined;
  const [path = "", query = ""] = endpoint.split("?");
  if (PASS_THROUGH.includes(path)) return undefined;
  if (method.toUpperCase() !== "GET") return { value: undefined };
  return { value: demoGet(path, new URLSearchParams(query)) };
}

function hue(text: string): number {
  let h = 0;
  for (const c of text) h = (h * 31 + c.charCodeAt(0)) % 360;
  return h;
}

function svg(w: number, h: number, label: string, sub: string, seed: string): string {
  const a = hue(seed);
  const esc = (s: string) => s.replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);
  const body =
    `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}" viewBox="0 0 ${w} ${h}">` +
    `<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1">` +
    `<stop offset="0" stop-color="hsl(${a},45%,32%)"/><stop offset="1" stop-color="hsl(${(a + 50) % 360},50%,14%)"/>` +
    `</linearGradient></defs><rect width="100%" height="100%" fill="url(#g)"/>` +
    `<text x="50%" y="48%" fill="#fff" fill-opacity=".9" font-family="sans-serif" font-size="${Math.round(w / 9)}" font-weight="600" text-anchor="middle">${esc(label)}</text>` +
    `<text x="50%" y="58%" fill="#fff" fill-opacity=".55" font-family="sans-serif" font-size="${Math.round(w / 16)}" text-anchor="middle">${esc(sub)}</text></svg>`;
  return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(body)}`;
}

/** A generated placeholder for any image URL the app would load. */
export function demoImage(url: string): string {
  const page = /[?&]page=(\d+)/.exec(url);
  if (page) return svg(800, 1200, `Page ${Number(page[1] ?? 0) + 1}`, "Example chapter", url.replace(/[?&]page=\d+/, ""));
  const cover = /\/demo\/cover\/([^/?]+)/.exec(url);
  if (cover) return svg(300, 450, decodeURIComponent(cover[1] ?? ""), "Placeholder cover", cover[1] ?? "");
  const icon = /\/demo\/icon\/([^/?]+)/.exec(url);
  if (icon) return svg(128, 128, decodeURIComponent(icon[1] ?? "").slice(0, 2).toUpperCase(), "", icon[1] ?? "");
  return svg(300, 450, "Example", "Placeholder image", url);
}
