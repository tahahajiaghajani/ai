// today() of form expressions is Tehran's day on the one clock (lib/jalali), as the server's ExpressionEngine reads it:
// in a summer of daylight saving before 1401 the day starts at 19:30 UTC, not at 20:30.
import { afterEach, describe, expect, it, vi } from "vitest";
import { HELPERS } from "./expr";

describe("today()", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("is Tehran's day on the embedded clock", () => {
    vi.useFakeTimers();
    for (const [now, day] of [
      ["2021-06-16T19:29:59Z", "2021-06-16"], ["2021-06-16T19:30:00Z", "2021-06-17"],   // +04:30
      ["2025-12-05T20:29:59Z", "2025-12-05"], ["2025-12-05T20:30:00Z", "2025-12-06"],   // +03:30
    ]) {
      vi.setSystemTime(new Date(now));
      expect(HELPERS.today(), now).toBe(day);
    }
  });
});
