// A report's visual is of its spec's measures (server Visuals.Realign): what it keeps per measure column (m0 …) — goals, series
// and the measure chosen — follows its measure when the measures change, and goes with a measure removed; never staying on the
// column for whichever measure comes to hold it.
import type { QuerySpec, Visual } from "./api";

/** Where each measure column of `from` is in `to` ("m1" → "m0" …): a measure is its aggregation of its field (its label aside),
 * the n-th of equal ones the n-th; one removed — or of another dataset — is nowhere. */
export function measureMoves(from: QuerySpec, to: QuerySpec): Map<string, string> {
  const moves = new Map<string, string>();
  if (from.dataset !== to.dataset) return moves;
  const taken = to.measures.map(() => false);
  from.measures.forEach((a, i) => {
    const j = to.measures.findIndex((b, k) => !taken[k] && a.agg === b.agg && (a.field ?? "") === (b.field ?? ""));
    if (j < 0) return;
    taken[j] = true;
    moves.set(`m${i}`, `m${j}`);
  });
  return moves;
}

/** The visual set for the measures of `from`, for those of `to`. */
export function realignVisual(visual: Visual, from: QuerySpec, to: QuerySpec): Visual {
  const moves = measureMoves(from, to);
  const follow = <T,>(per?: Record<string, T>): Record<string, T> | undefined => {
    const kept = Object.entries(per ?? {}).flatMap(([k, v]) => (moves.has(k) ? [[moves.get(k)!, v] as const] : []));
    return kept.length ? Object.fromEntries(kept) : undefined;
  };
  const { measure, goals, series, ...rest } = visual;
  const next: Visual = { ...rest };
  const chosen = measure ? moves.get(measure) : undefined;
  if (chosen) next.measure = chosen;
  const g = follow(goals);
  if (g) next.goals = g;
  const s = follow(series);
  if (s) next.series = s;
  return next;
}

/** The measures a visual is of, as a key that changes with them (their aggregation and field, and the dataset). */
export const measuresKey = (spec: QuerySpec) => JSON.stringify([spec.dataset, spec.measures.map((m) => [m.agg, m.field ?? null])]);
