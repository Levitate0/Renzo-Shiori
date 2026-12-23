import { useEffect, useRef } from "react";

/**
 * Press-and-hold on a row (touch or mouse). Returns handlers to spread on the
 * element. The click that ends a hold is swallowed wherever it lands: the hold
 * usually changes the layout (select mode adds a toolbar), so that click would
 * hit a different row. Presses that start on a nested button or link are left
 * to it, and moving the pointer (a scroll) cancels.
 * Hub twin: tvClickable(onLongClick) in TvFocus.kt.
 */
export function useLongPress(onLongPress: (() => void) | undefined, ms = 500) {
  const timer = useRef<number | null>(null);
  const origin = useRef<{ x: number; y: number } | null>(null);
  const fired = useRef(false);
  const touch = useRef(false);

  const swallowNextClick = () => {
    const swallow = (ev: MouseEvent) => {
      ev.stopPropagation();
      ev.preventDefault();
    };
    window.addEventListener("click", swallow, { capture: true, once: true });
    // Some browsers send no click after a hold; don't eat a later, real one.
    window.setTimeout(() => window.removeEventListener("click", swallow, { capture: true }), 700);
  };

  const cancel = () => {
    if (timer.current != null) window.clearTimeout(timer.current);
    timer.current = null;
    origin.current = null;
  };
  useEffect(() => cancel, []);

  const handlers = {
    onPointerDown: (e: React.PointerEvent<HTMLElement>) => {
      fired.current = false;
      touch.current = e.pointerType === "touch";
      if (!onLongPress || e.button !== 0) return;
      const t = e.target as HTMLElement;
      if (t !== e.currentTarget && t.closest("button, a, input, [role=menuitem]")) return;
      origin.current = { x: e.clientX, y: e.clientY };
      timer.current = window.setTimeout(() => {
        timer.current = null;
        fired.current = true;
        swallowNextClick();
        navigator.vibrate?.(20);
        onLongPress();
      }, ms);
    },
    onPointerMove: (e: React.PointerEvent<HTMLElement>) => {
      const o = origin.current;
      if (o && Math.hypot(e.clientX - o.x, e.clientY - o.y) > 10) cancel();
    },
    onPointerUp: cancel,
    onPointerLeave: cancel,
    onPointerCancel: cancel,
    // A touch hold would also open the browser's menu (or iOS's callout).
    onContextMenu: (e: React.MouseEvent<HTMLElement>) => {
      if (onLongPress && (touch.current || fired.current)) e.preventDefault();
    },
  };

  return { handlers };
}
