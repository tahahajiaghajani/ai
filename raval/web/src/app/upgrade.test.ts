import { afterEach, describe, expect, it, vi } from "vitest";
import { reloadAfterUpgrade } from "./upgrade";

describe("a page's file of an earlier release", () => {
  afterEach(() => {
    sessionStorage.clear();
    vi.useRealTimers();
  });

  it("makes the page load anew, once a minute at most", () => {
    vi.useFakeTimers({ now: 5_000_000 });
    const reload = vi.fn();
    reloadAfterUpgrade(reload);
    const missing = () => {
      const e = new Event("vite:preloadError", { cancelable: true });
      window.dispatchEvent(e);
      return e.defaultPrevented;
    };
    expect([missing(), reload.mock.calls.length]).toEqual([true, 1]);
    // missing again right after the reload: another reason, which the page's error shows
    vi.advanceTimersByTime(10_000);
    expect([missing(), reload.mock.calls.length]).toEqual([false, 1]);
    vi.advanceTimersByTime(60_000);
    expect([missing(), reload.mock.calls.length]).toEqual([true, 2]);
  });
});
