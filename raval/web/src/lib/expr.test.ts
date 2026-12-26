// today() of form expressions is Tehran's day on the one clock (lib/jalali), as the server's ExpressionEngine reads it:
// in a summer of daylight saving before 1401 the day starts at 19:30 UTC, not at 20:30.
import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import { evaluateExpr, HELPERS } from "./expr";

const CASES = "server/tests/Raval.Tests/Core/date-text-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const cases = JSON.parse(readFileSync(where, "utf8")) as { expressions: { expression: string; result: string | number }[] };

// addDays, diffDays and jalali read dates on Tehran's wall clock, as the server's ExpressionEngine (DateTextTests reads the
// same cases): never the browser's zone — Asia/Kabul (+04:30) is an unpatched Windows' Tehran summer.
describe("date helpers (date-text-cases.json)", () => {
  it("give the server's results whatever the browser's zone", () => {
    const zone = process.env.TZ;
    try {
      for (const tz of ["UTC", "Asia/Tehran", "America/Los_Angeles", "Pacific/Kiritimati", "Asia/Kabul"]) {
        process.env.TZ = tz;
        const wrong = cases.expressions
          .map((c) => ({ ...c, got: evaluateExpr(c.expression, {}) }))
          .filter((c) => c.got !== c.result)
          .map((c) => `${tz} ${c.expression}: ${JSON.stringify(c.got)}, the cases ${JSON.stringify(c.result)}`);
        expect(wrong).toEqual([]);
      }
    } finally {
      if (zone === undefined) delete process.env.TZ;
      else process.env.TZ = zone;
    }
  });
});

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
