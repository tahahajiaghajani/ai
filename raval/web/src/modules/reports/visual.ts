// A report's visual is of its spec's measures (server Visuals.Realign): what it keeps per measure column (m0 …) — goals, series,
// colours and the measure chosen — follows its measure when the measures change, and goes with a measure removed; never staying
// on the column for whichever measure comes to hold it. The colours of a grouping's values stay with their values.
import type { MeasureSpec, QuerySpec, SavedVisual, Visual } from "./api";
import type { ChartSettings } from "./charts/options";
import { formulaRefs, formulaText, isFormula, renumber, tryParse } from "./formula";

const emptyCondition = (c: any) =>
  c === null || c === undefined || (typeof c === "object" && (Object.keys(c).length === 0 || (Object.keys(c).length === 1 && (c.all?.length === 0 || c.any?.length === 0))));

/** What a measure of a field is (its label and format aside): its aggregation of its field, of the rows its condition keeps,
 * shown as it is, as a share or a running total. */
const identity = (m: MeasureSpec) =>
  JSON.stringify([m.agg, m.field ?? "", m.window ?? "", emptyCondition(m.filter) ? "" : JSON.stringify(m.filter)]);

/** Where each measure column of `from` is in `to` ("m1" → "m0" …), as the server's Visuals.Moves: a measure is what it aggregates
 * (its label aside), the n-th of equal ones the n-th; a formula is its arithmetic over the measures it reads, wherever they are
 * now (a formula whose measure went is gone too); one removed — or of another dataset — is nowhere. */
export function measureMoves(from: QuerySpec, to: QuerySpec): Map<string, string> {
  const moves = new Map<string, string>();
  if (from.dataset !== to.dataset) return moves;
  const taken = to.measures.map(() => false);
  const map = new Map<number, number>();
  const match = (i: number, same: (b: MeasureSpec) => boolean) => {
    const j = to.measures.findIndex((b, k) => !taken[k] && same(b));
    if (j < 0) return false;
    taken[j] = true;
    map.set(i, j);
    moves.set(`m${i}`, `m${j}`);
    return true;
  };
  from.measures.forEach((a, i) => {
    if (!isFormula(a)) match(i, (b) => !isFormula(b) && identity(b) === identity(a));
  });
  // formulas over the measures matched (a formula may read another: until no more match)
  for (let more = true; more; ) {
    more = false;
    from.measures.forEach((a, i) => {
      const node = isFormula(a) && !map.has(i) ? tryParse(a.formula) : null;
      if (!node || formulaRefs(node).some((r) => !map.has(r))) return;
      const text = formulaText(renumber(node, (r) => map.get(r)!));
      if (match(i, (b) => { const other = isFormula(b) ? tryParse(b.formula) : null; return !!other && formulaText(other) === text; })) more = true;
    });
  }
  return moves;
}

/** The visual set for the measures of `from`, for those of `to`. */
export function realignVisual(visual: Visual, from: QuerySpec, to: QuerySpec): Visual {
  const moves = measureMoves(from, to);
  const follow = <T,>(per?: Record<string, T>): Record<string, T> | undefined => {
    const kept = Object.entries(per ?? {}).flatMap(([k, v]) => (moves.has(k) ? [[moves.get(k)!, v] as const] : []));
    return kept.length ? Object.fromEntries(kept) : undefined;
  };
  const { measure, goals, series, colors, ...rest } = visual;
  const next: Visual = { ...rest };
  const chosen = measure ? moves.get(measure) : undefined;
  if (chosen) next.measure = chosen;
  const g = follow(goals);
  if (g) next.goals = g;
  const s = follow(series);
  if (s) next.series = s;
  const c = follow(colors);
  if (c) next.colors = c;
  return next;
}

/** How a chart draws a report as its visual says: the measure chosen, stacked, goals, series and colours. */
export const chartSettings = (visual: Visual | undefined): ChartSettings => ({
  measure: visual?.measure,
  stacked: visual?.stacked,
  goals: visual?.goals,
  series: visual?.series,
  colors: visual?.colors,
  categoryColors: visual?.categoryColors,
});

/** The measures a visual is of, as a key that changes with them (what each aggregates or works out, and the dataset). */
export const measuresKey = (spec: QuerySpec) =>
  JSON.stringify([spec.dataset, spec.measures.map((m) => (isFormula(m) ? [m.agg, tryParse(m.formula) ? formulaText(tryParse(m.formula)!) : m.formula ?? ""] : identity(m)))]);

/** A saved report's visual as its editor saves it over `saved` (the visual its run came with): the values' colours shown and
 * taken back to their default go as null, so the server drops them and keeps those of values this person was not shown
 * (server Visuals.KeepUnseenValueColors). */
export function visualToSave(visual: Visual, saved: Visual): SavedVisual {
  const gone = Object.keys(saved.categoryColors ?? {}).filter((key) => !visual.categoryColors?.[key]);
  if (gone.length === 0) return visual;
  return { ...visual, categoryColors: { ...visual.categoryColors, ...Object.fromEntries(gone.map((key) => [key, null])) } };
}
