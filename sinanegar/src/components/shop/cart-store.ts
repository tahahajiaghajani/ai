"use client";

import { useMemo, useSyncExternalStore } from "react";

/** The basket lives in the visitor's own browser (no account): item id and quantity only — never a price. */
export type CartLine = { id: string; qty: number };
const KEY = "sn-cart";
const EVENT = "sn:cart";

function read(): string {
  try {
    return localStorage.getItem(KEY) || "[]";
  } catch {
    return "[]";
  }
}

function parse(raw: string): CartLine[] {
  try {
    const v = JSON.parse(raw);
    if (!Array.isArray(v)) return [];
    return v
      .filter((x) => x && typeof x.id === "string" && Number.isFinite(x.qty))
      .map((x) => ({ id: x.id as string, qty: Math.min(99, Math.max(1, Math.floor(x.qty))) }))
      .slice(0, 40);
  } catch {
    return [];
  }
}

function write(lines: CartLine[]) {
  try {
    localStorage.setItem(KEY, JSON.stringify(lines));
  } catch {}
  window.dispatchEvent(new Event(EVENT));
}

function subscribe(fn: () => void) {
  window.addEventListener(EVENT, fn);
  window.addEventListener("storage", fn);
  return () => {
    window.removeEventListener(EVENT, fn);
    window.removeEventListener("storage", fn);
  };
}

export const cart = {
  add(id: string, qty = 1) {
    const lines = parse(read());
    const hit = lines.find((l) => l.id === id);
    if (hit) hit.qty = Math.min(99, hit.qty + qty);
    else lines.push({ id, qty });
    write(lines);
  },
  set(id: string, qty: number) {
    write(parse(read()).flatMap((l) => (l.id !== id ? [l] : qty > 0 ? [{ id, qty: Math.min(99, qty) }] : [])));
  },
  remove(id: string) {
    write(parse(read()).filter((l) => l.id !== id));
  },
  clear() {
    write([]);
  },
};

/** empty on the server and during hydration, then the stored basket */
export function useCart(): { lines: CartLine[]; count: number; ready: boolean } {
  const raw = useSyncExternalStore(subscribe, read, () => "");
  return useMemo(() => {
    const lines = raw ? parse(raw) : [];
    return { lines, count: lines.reduce((s, l) => s + l.qty, 0), ready: raw !== "" };
  }, [raw]);
}
