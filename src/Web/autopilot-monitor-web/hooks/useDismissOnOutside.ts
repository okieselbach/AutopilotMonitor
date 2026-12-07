"use client";

import { useEffect, type RefObject } from "react";
import { useLatest } from "./useLatest";

/** While `open`, a mousedown outside `ref` or the Escape key calls `close` (popover menus). */
export function useDismissOnOutside(open: boolean, ref: RefObject<HTMLElement | null>, close: () => void) {
  const closeRef = useLatest(close);
  useEffect(() => {
    if (!open) return;
    const onMouseDown = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) closeRef.current();
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") closeRef.current();
    };
    document.addEventListener("mousedown", onMouseDown);
    document.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("mousedown", onMouseDown);
      document.removeEventListener("keydown", onKeyDown);
    };
  }, [open, ref, closeRef]);
}
