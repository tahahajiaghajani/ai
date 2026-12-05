// Goals of a report's measures (its saved Visual, server Visuals.cs): a target — green when it is met —, the red line beyond
// it — amber between the two, red beyond; without one, red as soon as the target is missed —, higher or lower being better,
// the gauge's scale, and table cell rules (above or below a value → a status colour). Pure: options, tiles and tables share it.
import type { CellRule, Goal } from "../api";

export type GoalStatus = "good" | "warning" | "critical";

/** Where a value stands against its goal; null without a target. */
export function goalStatus(v: number | null | undefined, goal?: Goal | null): GoalStatus | null {
  if (v === null || v === undefined || !goal || goal.target === null || goal.target === undefined) return null;
  const lower = goal.better === "lower";
  if (lower ? v <= goal.target : v >= goal.target) return "good";
  if (goal.critical === null || goal.critical === undefined) return "critical";
  return (lower ? v > goal.critical : v < goal.critical) ? "critical" : "warning";
}

const meets = (v: number, r: CellRule) => (r.op === "gt" ? v > r.value : r.op === "gte" ? v >= r.value : r.op === "lt" ? v < r.value : v <= r.value);

/** A table cell's colour: the first of its measure's rules the value meets, else where it stands against the target. */
export function cellStatus(v: number | null | undefined, goal?: Goal | null): GoalStatus | null {
  if (v === null || v === undefined || !goal) return null;
  for (const r of goal.rules ?? []) if (meets(v, r)) return r.color;
  return goalStatus(v, goal);
}

/** A round number at or above v (1, 2, 5 … ×10ⁿ steps of its first digit). */
export function niceCeil(v: number): number {
  if (v <= 0) return 1;
  const p = 10 ** Math.floor(Math.log10(v));
  return Math.ceil(v / p) * p;
}

/** The gauge's scale: the goal's own, else from zero to a round number above the value, the target and the red line (a ratio's
 * ends at 100% unless something passes it). */
export function gaugeScale(v: number, goal: Goal | null | undefined, percent: boolean): { min: number; max: number } {
  const min = goal?.min ?? 0;
  const top = Math.max(v, goal?.target ?? -Infinity, goal?.critical ?? -Infinity);
  const max = goal?.max ?? (percent && top <= 1 ? 1 : niceCeil(top * 1.25));
  return { min, max: max > min ? max : min + 1 };
}

/** The gauge track's colours from its start, as ECharts reads them ([end as a fraction of the scale, status]): red to the red
 * line, amber to the target, green beyond — mirrored when lower is better. Null without a target. */
export function gaugeBands(goal: Goal | null | undefined, min: number, max: number): [number, GoalStatus][] | null {
  if (!goal || goal.target === null || goal.target === undefined) return null;
  const at = (x: number) => Math.min(1, Math.max(0, (x - min) / (max - min)));
  const t = at(goal.target);
  const c = goal.critical === null || goal.critical === undefined ? null : at(goal.critical);
  if (goal.better === "lower") return c === null ? [[t, "good"], [1, "critical"]] : [[t, "good"], [c, "warning"], [1, "critical"]];
  return c === null ? [[t, "critical"], [1, "good"]] : [[c, "critical"], [t, "warning"], [1, "good"]];
}

/** The same checks as the server's (Visuals.Clean): a Persian message for the first one a goal fails, else null. */
export function goalError(goal: Goal): string | null {
  const lower = goal.better === "lower";
  const { target, critical, min, max } = goal;
  if (target != null && critical != null && (lower ? critical <= target : critical >= target))
    return lower ? "وقتی کمتر بهتر است، مرز قرمز باید بالاتر از هدف باشد." : "مرز قرمز باید پایین‌تر از هدف باشد.";
  if (min != null && max != null && min >= max) return "ابتدای دامنهٔ عقربه باید کمتر از انتهای آن باشد.";
  return null;
}
