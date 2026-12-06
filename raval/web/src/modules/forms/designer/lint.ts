// Quick checks while designing (the server's FormLinter is authoritative at publish): keys, options, grids,
// patterns and expressions — syntax and the subset the browser's interpreter (lib/expr.ts) runs.
import { CONTEXT_HELPER_NAMES, CONTEXT_VARS, helperName, HELPERS, parse } from "@/lib/expr";
import {
  CHOICE_TYPES, FIELD_TYPE_LABELS, fieldEntries, flattenFields, isContainer, KEY_PATTERN, NUMERIC_TYPES, RESERVED_KEYS, SCALAR_TYPES, takesDefaultExpr,
  type Component, type FieldComponent, type FormSchema,
} from "@/components/forms/schema";
import type { LintIssue } from "../api";

const BINARY = new Set(["+", "-", "*", "/", "%", "==", "!=", "===", "!==", "<", "<=", ">", ">=", "&&", "||", "??"]);

/** Whether a name an expression reads needs no field: a context variable or a helper's own name (server: FormLinter). */
export const knownName = (id: string) => (CONTEXT_VARS as readonly string[]).includes(id) || Object.prototype.hasOwnProperty.call(HELPERS, id);

/** What an unknown name is not (server: FormLinter.UnknownName): a $-name is no variable, a helper's name is called. */
export function unknownName(id: string): string {
  if (id.startsWith("$")) return `متغیر شناخته‌شده‌ای نیست؛ متغیرها: ${CONTEXT_VARS.join("، ")}.`;
  const helper = helperName(id);
  return helper ? `فیلدی با این کلید نیست؛ تابع ${helper}() با پرانتز صدا زده می‌شود.` : "فیلدی با این کلید نیست.";
}

/** Syntax and subset of an expression, and the variables it reads. */
export function checkExpression(src: string): { error?: string; identifiers: string[] } {
  const ids = new Set<string>();
  let node: any;
  try {
    node = parse(src);
  } catch (e: any) {
    return { error: "خطای نگارشی: " + (e?.message ?? ""), identifiers: [] };
  }
  const walk = (n: any): string | undefined => {
    switch (n?.type) {
      case "Literal": return undefined;
      case "Identifier": ids.add(n.name); return undefined;
      case "ArrayExpression": for (const e of n.elements ?? []) { const err = e && walk(e); if (err) return err; } return undefined;
      case "MemberExpression": return walk(n.object) ?? (n.computed ? walk(n.property) : undefined);
      case "UnaryExpression": return ["!", "-", "+"].includes(n.operator) ? walk(n.argument) : `عملگر «${n.operator}» پشتیبانی نمی‌شود.`;
      case "BinaryExpression": case "LogicalExpression":
        return BINARY.has(n.operator) ? walk(n.left) ?? walk(n.right) : `عملگر «${n.operator}» پشتیبانی نمی‌شود.`;
      case "ConditionalExpression": return walk(n.test) ?? walk(n.consequent) ?? walk(n.alternate);
      case "CallExpression":
        if (n.callee?.type !== "Identifier") return "فقط تابع‌های تعریف‌شده (مثل sum یا round) را می‌توان صدا زد.";
        if (!helperName(n.callee.name)) return `تابع «${n.callee.name}» شناخته نیست.`;
        for (const a of n.arguments ?? []) { const err = walk(a); if (err) return err; }
        return undefined;
      case "Compound": return "فقط یک عبارت مجاز است.";
      default: return `ساختار «${n?.type}» در عبارت پشتیبانی نمی‌شود.`;
    }
  };
  const error = walk(node);
  return { error, identifiers: [...ids].filter((i) => !["undefined", "null", "true", "false", "NaN", "Infinity"].includes(i)) };
}

export function quickLint(schema: FormSchema): LintIssue[] {
  const issues: LintIssue[] = [];
  const err = (key: string | undefined, message: string) => issues.push({ severity: "error", key, message });
  const warn = (key: string | undefined, message: string) => issues.push({ severity: "warning", key, message });
  const seen = new Set<string>();
  const known = new Set(flattenFields(schema.components ?? []).map((f) => f.key));

  const expr = (src: string | undefined, key: string, what: string, extra: string[] = []) => {
    if (!src || !src.trim()) return;
    const r = checkExpression(src);
    if (r.error) return err(key, `${what} «${key}»: ${r.error}`);
    for (const id of r.identifiers) if (!known.has(id) && !extra.includes(id) && !knownName(id)) warn(key, `${what} «${key}» به «${id}» اشاره می‌کند که ${unknownName(id)}`);
  };

  const field = (f: FieldComponent, inGrid: boolean, siblings: string[] = []) => {
    const rowVars = inGrid ? ["row", ...siblings] : [];
    if (!f.label?.trim() && !["divider", "html"].includes(f.type)) warn(f.key, `فیلد «${f.key}» عنوان ندارد.`);
    if (CHOICE_TYPES.includes(f.type) && !f.optionsSource && !(f.options?.length)) err(f.key, `«${f.label}» گزینه ندارد.`);
    if (f.options?.length) {
      const values = f.options.map((o) => o.value);
      if (values.some((v) => !String(v ?? "").trim())) err(f.key, `یکی از گزینه‌های «${f.label}» مقدار ندارد.`);
      const dup = values.find((v, i) => values.indexOf(v) !== i);
      if (dup !== undefined) err(f.key, `مقدار «${dup}» در گزینه‌های «${f.label}» تکراری است.`);
    }
    if (f.type === "lookup" && !f.optionsSource?.formKey) err(f.key, `منبع «${f.label}» (فرم مرجع) مشخص نیست.`);
    if (f.optionsSource && (f.type === "lookup" || CHOICE_TYPES.includes(f.type))) {
      if (!f.optionsSource.formKey) { if (f.type !== "lookup") err(f.key, `فرم مرجع «${f.label}» مشخص نیست.`); }
      else if (!f.optionsSource.valueField) err(f.key, `فیلد مقدار منبع «${f.label}» مشخص نیست.`);
      if (f.optionsSource.dependsOn?.field && !known.has(f.optionsSource.dependsOn.field)) err(f.key, `فیلد وابستهٔ «${f.label}» در این فرم نیست.`);
    }
    if (f.type === "calc" && !f.calc?.trim()) err(f.key, `فیلد محاسباتی «${f.label}» فرمول ندارد.`);
    expr(f.visibleIf, f.key, "شرط نمایش", rowVars);
    expr(f.requiredIf, f.key, "شرط الزامی بودن", rowVars);
    expr(f.readOnlyIf, f.key, "شرط فقط‌خواندنی", rowVars);
    expr(f.calc, f.key, "فرمول", rowVars);
    expr(f.validation?.expr, f.key, "قاعدهٔ اعتبارسنجی", ["value", ...rowVars]);
    if (f.defaultExpr?.trim()) {
      if (inGrid || !takesDefaultExpr(f.type))
        warn(f.key, `عبارت پیش‌فرض «${f.label}» نادیده گرفته می‌شود (${inGrid ? "ستون جدول" : FIELD_TYPE_LABELS[f.type] ?? f.type} با عبارت پر نمی‌شود).`);
      else expr(f.defaultExpr, f.key, "مقدار پیش‌فرض");
    }
    if (f.validation?.pattern) {
      try { new RegExp(f.validation.pattern); } catch { err(f.key, `الگوی «${f.label}» عبارت منظم درستی نیست.`); }
    }
    const v = f.validation;
    if (v && v.min !== undefined && v.max !== undefined && v.min > v.max) err(f.key, `در «${f.label}» حداقل از حداکثر بزرگ‌تر است.`);
    if ((f.unique || f.indexed) && !SCALAR_TYPES.includes(f.type)) err(f.key, `«${f.label}» نمی‌تواند یکتا یا نمایه‌دار باشد.`);
    if (f.type === "grid") {
      if (inGrid) return err(f.key, "جدول درون جدول مجاز نیست.");
      if (!f.components?.length) err(f.key, `جدول «${f.label}» ستون ندارد.`);
      const cols = new Set<string>();
      for (const c of f.components ?? []) {
        if (!KEY_PATTERN.test(c.key ?? "") || RESERVED_KEYS.has(c.key)) err(f.key, `کلید ستون «${c.key}» در جدول «${f.label}» درست نیست.`);
        if (cols.has(c.key)) err(f.key, `کلید ستون «${c.key}» در جدول «${f.label}» تکراری است.`);
        cols.add(c.key);
        if (["grid", "html", "divider", "autonumber", "lookup"].includes(c.type)) err(f.key, `نوع «${c.type}» در ستون جدول مجاز نیست.`);
        field(c, true, (f.components ?? []).map((x) => x.key));
      }
      for (const t of f.totals ?? []) {
        const col = f.components?.find((c) => c.key === t);
        if (!col || !(NUMERIC_TYPES.includes(col.type) || col.type === "calc")) err(f.key, `جمع ستون «${t}» فقط برای ستون‌های عددی ممکن است.`);
      }
    }
  };

  const walk = (list: Component[]) => {
    for (const c of list ?? []) {
      if (!c.key) { err(undefined, "یک جزء کلید ندارد."); continue; }
      if (!KEY_PATTERN.test(c.key)) err(c.key, `کلید «${c.key}» باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد (مثل loanAmount).`);
      else if (RESERVED_KEYS.has(c.key)) err(c.key, `کلید «${c.key}» رزرو شده است؛ نام دیگری انتخاب کنید.`);
      else if (CONTEXT_HELPER_NAMES.includes(c.key))
        warn(c.key, `کلید «${c.key}» هم‌نام تابع ${c.key}() است؛ در عبارت‌ها «${c.key}» مقدار این فیلد است و ${c.key}(…) همان تابع.`);
      if (seen.has(c.key)) err(c.key, `کلید «${c.key}» تکراری است.`);
      seen.add(c.key);
      if (isContainer(c)) {
        expr(c.visibleIf, c.key, "شرط نمایش");
        if (c.type === "section") walk(c.components);
        else if (c.type === "columns") c.columns?.forEach((col) => walk(col.components));
        else c.tabs?.forEach((t) => walk(t.components));
      } else if (!["html", "divider"].includes(c.type)) field(c as FieldComponent, false);
    }
  };
  walk(schema.components ?? []);
  if (fieldEntries(schema.components ?? []).length === 0) warn(undefined, "فرم هیچ فیلدی ندارد.");
  return issues;
}
