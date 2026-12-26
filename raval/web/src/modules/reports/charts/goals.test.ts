// A measure's goal: where a value stands (green, amber, red), the gauge's scale and track, table cell rules, and the same
// checks as the server's. Run: npx vitest run src/modules/reports
import { describe, expect, it } from "vitest";
import type { Goal } from "../api";
import { cellStatus, gaugeBands, gaugeScale, goalError, goalStatus } from "./goals";

// SLA compliance against a 95% target, red below 90%
const sla: Goal = { target: 0.95, critical: 0.9 };
// average days to a decision: 5 at most, red beyond 8
const days: Goal = { target: 5, critical: 8, better: "lower" };

describe("a value against its goal", () => {
  it("is green once the target is met, amber up to the red line, red beyond it", () => {
    expect(goalStatus(0.97, sla)).toBe("good");
    expect(goalStatus(0.95, sla)).toBe("good");
    expect(goalStatus(0.92, sla)).toBe("warning");
    expect(goalStatus(0.9, sla)).toBe("warning");
    expect(goalStatus(0.85, sla)).toBe("critical");
  });

  it("mirrors it when lower is better", () => {
    expect(goalStatus(4, days)).toBe("good");
    expect(goalStatus(5, days)).toBe("good");
    expect(goalStatus(6.5, days)).toBe("warning");
    expect(goalStatus(9, days)).toBe("critical");
  });

  it("is red as soon as the target is missed when there is no red line, and has no status without a target", () => {
    expect(goalStatus(0.94, { target: 0.95 })).toBe("critical");
    expect(goalStatus(6, { target: 5, better: "lower" })).toBe("critical");
    expect(goalStatus(0.5, { critical: 0.9 })).toBeNull();
    expect(goalStatus(0.5, undefined)).toBeNull();
    expect(goalStatus(null, sla)).toBeNull();
  });
});

describe("table cell rules", () => {
  const rules: Goal = { rules: [{ op: "lt", value: 10, color: "critical" }, { op: "gte", value: 100, color: "good" }] };

  it("take the first rule the value meets", () => {
    expect(cellStatus(5, rules)).toBe("critical");
    expect(cellStatus(100, rules)).toBe("good");
    expect(cellStatus(50, rules)).toBeNull();
    const ordered: Goal = { rules: [{ op: "gt", value: 0, color: "warning" }, { op: "gt", value: 10, color: "critical" }] };
    expect(cellStatus(20, ordered)).toBe("warning");
  });

  it("fall back to the target, and leave a cell without a value alone", () => {
    expect(cellStatus(50, { ...rules, target: 40 })).toBe("good");
    expect(cellStatus(30, { ...rules, target: 40, critical: 20 })).toBe("warning");
    expect(cellStatus(null, rules)).toBeNull();
    expect(cellStatus(5, undefined)).toBeNull();
  });

  it("compare as written: «at least» and «at most» include the value", () => {
    const at = (op: "gt" | "gte" | "lt" | "lte", v: number) => cellStatus(v, { rules: [{ op, value: 10, color: "good" }] });
    expect([at("gt", 10), at("gte", 10), at("lt", 10), at("lte", 10)]).toEqual([null, "good", null, "good"]);
    expect([at("gt", 11), at("lt", 9)]).toEqual(["good", "good"]);
  });
});

describe("a gauge's scale", () => {
  it("is the goal's own when it gives one", () => {
    expect(gaugeScale(37, { target: 40, min: 10, max: 60 }, false)).toEqual({ min: 10, max: 60 });
  });

  it("otherwise reaches past the value, the target and the red line (a ratio's ends at 100%)", () => {
    expect(gaugeScale(37, undefined, false)).toEqual({ min: 0, max: 50 });
    expect(gaugeScale(37, { target: 120 }, false)).toEqual({ min: 0, max: 200 });
    expect(gaugeScale(4, days, false)).toEqual({ min: 0, max: 10 });
    expect(gaugeScale(0.92, sla, true)).toEqual({ min: 0, max: 1 });
    expect(gaugeScale(1.3, { target: 1.1 }, true)).toEqual({ min: 0, max: 2 });
  });

  it("never ends where it starts", () => {
    expect(gaugeScale(0, { min: 5 }, false)).toEqual({ min: 5, max: 6 });
  });
});

describe("a gauge's track", () => {
  it("is red to the red line, amber to the target and green beyond", () => {
    const bands = gaugeBands(sla, 0, 1)!;
    expect(bands.map(([, s]) => s)).toEqual(["critical", "warning", "good"]);
    expect(bands[0][0]).toBeCloseTo(0.9);
    expect(bands[1][0]).toBeCloseTo(0.95);
    expect(bands[2][0]).toBe(1);
  });

  it("is green first when lower is better", () => {
    expect(gaugeBands(days, 0, 10)).toEqual([[0.5, "good"], [0.8, "warning"], [1, "critical"]]);
    expect(gaugeBands({ target: 5, better: "lower" }, 0, 10)).toEqual([[0.5, "good"], [1, "critical"]]);
  });

  it("follows the scale's start and stays on it when the goal is beyond it", () => {
    expect(gaugeBands({ target: 50, critical: 30 }, 20, 120)).toEqual([[0.1, "critical"], [0.3, "warning"], [1, "good"]]);
    expect(gaugeBands({ target: 200 }, 0, 100)).toEqual([[1, "critical"], [1, "good"]]);
  });

  it("has no colours without a target", () => {
    expect(gaugeBands({ critical: 0.9 }, 0, 1)).toBeNull();
    expect(gaugeBands(undefined, 0, 1)).toBeNull();
  });
});

describe("a goal's checks", () => {
  it("say what is wrong in Persian, as the server does", () => {
    expect(goalError({ target: 0.9, critical: 0.95 })).toBe("مرز قرمز باید پایین‌تر از هدف باشد.");
    expect(goalError({ target: 5, critical: 3, better: "lower" })).toBe("وقتی کمتر بهتر است، مرز قرمز باید بالاتر از هدف باشد.");
    expect(goalError({ min: 10, max: 10 })).toBe("ابتدای دامنهٔ عقربه باید کمتر از انتهای آن باشد.");
  });

  it("let a sound goal through", () => {
    expect(goalError(sla)).toBeNull();
    expect(goalError(days)).toBeNull();
    expect(goalError({ min: 0, max: 100, rules: [{ op: "lt", value: 3, color: "critical" }] })).toBeNull();
    expect(goalError({})).toBeNull();
  });
});
