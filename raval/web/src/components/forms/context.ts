// The context form expressions read in the browser (lib/expr: ExprContext — the person, their unit and roles, the day).
// The server decides with the same values when it saves (Core/Expressions/ExprContext.cs); the browser previews defaults,
// conditions, calculations and rules with its copy, fetched from GET /api/forms/context only for a form whose expressions
// read the person (server: FormValidator.NeedsPerson). Otherwise there is no person and the day is Tehran's today.
import { useMemo } from "react";
import { useQuery } from "@tanstack/react-query";
import { api } from "@/app/api";
import { readsPerson, type ExprContext } from "@/lib/expr";
import { isContainer, type Component, type FieldComponent, type FormSchema } from "./schema";

/** Whether any expression of the form reads the person: the conditions, calculations, rules and default expressions of its
 *  fields (grid columns too) and the conditions of its containers. */
export function needsPerson(schema: FormSchema | null | undefined): boolean {
  const field = (f: FieldComponent): boolean =>
    [f.visibleIf, f.requiredIf, f.readOnlyIf, f.calc, f.validation?.expr, f.defaultExpr].some(readsPerson) || (f.components ?? []).some(field);
  const walk = (list: Component[] | undefined): boolean =>
    (list ?? []).some((c) => {
      if (!isContainer(c)) return field(c as FieldComponent);
      if (readsPerson(c.visibleIf)) return true;
      if (c.type === "section") return walk(c.components);
      if (c.type === "columns") return (c.columns ?? []).some((col) => walk(col.components));
      return (c.tabs ?? []).some((t) => walk(t.components));
    });
  return walk(schema?.components);
}

export const formContextKey = ["forms-context"] as const;

/** The context of a form's expressions: the signed-in person's when they read the person — `ready` once it has loaded (or
 *  failed to: then no person, as the server's anonymous context) — otherwise none (null: no person, Tehran's today). */
export function useFormContext(schema: FormSchema | null | undefined): { context: ExprContext | null; ready: boolean } {
  const needed = useMemo(() => needsPerson(schema), [schema]);
  const q = useQuery({
    queryKey: formContextKey,
    queryFn: () => api.get<ExprContext>("/forms/context"),
    enabled: needed,
    staleTime: 60_000,
  });
  if (!needed) return { context: null, ready: true };
  return { context: q.data ?? null, ready: !q.isPending };
}
