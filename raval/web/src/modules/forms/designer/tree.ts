// Operations on the schema tree for the designer. A "list" is a place components live in:
// "root", a section's key, "<columnsKey>#<index>" or "<tabsKey>#<tabKey>". Every operation returns a new schema.
import {
  CONTAINER_LABELS, FIELD_TYPE_LABELS, isContainer, KEY_PATTERN, RESERVED_KEYS,
  type Component, type ContainerType, type FieldComponent, type FieldType, type FormSchema,
} from "@/components/forms/schema";

export type ListId = string;

const clone = <T,>(x: T): T => JSON.parse(JSON.stringify(x));

/** Lists inside a container (section: one; columns: one per column; tabs: one per tab). */
export function innerLists(c: Component): { id: ListId; label: string; components: Component[] }[] {
  if (c.type === "section") return [{ id: c.key, label: c.label ?? "", components: c.components ?? [] }];
  if (c.type === "columns") return (c.columns ?? []).map((col, i) => ({ id: `${c.key}#${i}`, label: `ستون ${i + 1}`, components: col.components ?? [] }));
  if (c.type === "tabs") return (c.tabs ?? []).map((t) => ({ id: `${c.key}#${t.key}`, label: t.label, components: t.components ?? [] }));
  return [];
}

/** Every list of the schema, depth first (root first). */
export function allLists(schema: FormSchema): { id: ListId; components: Component[]; owner?: string }[] {
  const out: { id: ListId; components: Component[]; owner?: string }[] = [{ id: "root", components: schema.components }];
  const walk = (list: Component[]) => {
    for (const c of list) if (isContainer(c)) for (const l of innerLists(c)) { out.push({ id: l.id, components: l.components, owner: c.key }); walk(l.components); }
  };
  walk(schema.components);
  return out;
}

/** The (mutable) array of a list inside `schema` — used on clones only. */
function listRef(schema: FormSchema, id: ListId): Component[] | null {
  if (id === "root") return schema.components;
  const [key, sub] = id.split("#");
  const c = findComponent(schema, key);
  if (!c || !isContainer(c)) return null;
  if (c.type === "section") return (c.components ??= []);
  if (c.type === "columns") { const col = c.columns?.[Number(sub)]; return col ? (col.components ??= []) : null; }
  const tab = c.tabs?.find((t) => t.key === sub);
  return tab ? (tab.components ??= []) : null;
}

export function getList(schema: FormSchema, id: ListId): Component[] {
  return allLists(schema).find((l) => l.id === id)?.components ?? [];
}

export function findComponent(schema: FormSchema, key: string): Component | undefined {
  const walk = (list: Component[]): Component | undefined => {
    for (const c of list) {
      if (c.key === key) return c;
      if (isContainer(c)) for (const l of innerLists(c)) { const hit = walk(l.components); if (hit) return hit; }
    }
    return undefined;
  };
  return walk(schema.components ?? []);
}

/** Where a component sits: its list and index. */
export function locate(schema: FormSchema, key: string): { list: ListId; index: number } | null {
  for (const l of allLists(schema)) {
    const index = l.components.findIndex((c) => c.key === key);
    if (index >= 0) return { list: l.id, index };
  }
  return null;
}

/** Whether `list` lies inside the component `key` (a container cannot be dropped into itself). */
export function isInside(schema: FormSchema, list: ListId, key: string): boolean {
  const c = findComponent(schema, key);
  if (!c || !isContainer(c)) return false;
  const ids = new Set<string>();
  const walk = (comp: Component) => { if (isContainer(comp)) for (const l of innerLists(comp)) { ids.add(l.id); l.components.forEach(walk); } };
  walk(c);
  return ids.has(list);
}

export function insert(schema: FormSchema, list: ListId, index: number, comp: Component): FormSchema {
  const next = clone(schema);
  const target = listRef(next, list) ?? next.components;
  target.splice(Math.max(0, Math.min(index, target.length)), 0, comp);
  return next;
}

export function remove(schema: FormSchema, key: string): FormSchema {
  const next = clone(schema);
  const at = locate(next, key);
  if (at) listRef(next, at.list)!.splice(at.index, 1);
  return next;
}

export function move(schema: FormSchema, key: string, list: ListId, index: number): FormSchema {
  const at = locate(schema, key);
  if (!at || isInside(schema, list, key)) return schema;
  const comp = findComponent(schema, key)!;
  let to = index;
  if (at.list === list && at.index < index) to -= 1;
  if (at.list === list && at.index === to) return schema;
  return insert(remove(schema, key), list, to, clone(comp));
}

/** Replaces a component (by its current key; the replacement may carry a new key). */
export function update(schema: FormSchema, key: string, next: Component): FormSchema {
  const out = clone(schema);
  const at = locate(out, key);
  if (at) listRef(out, at.list)![at.index] = clone(next);
  return out;
}

/** Every key used in the schema (fields, containers, grid columns, tab keys). */
export function allKeys(schema: FormSchema): Set<string> {
  const keys = new Set<string>();
  const walk = (list: Component[]) => {
    for (const c of list) {
      keys.add(c.key);
      if (c.type === "grid") (c as FieldComponent).components?.forEach((col) => keys.add(col.key));
      if (isContainer(c)) for (const l of innerLists(c)) walk(l.components);
    }
  };
  walk(schema.components ?? []);
  return keys;
}

export function uniqueKey(base: string, keys: Set<string>): string {
  let b = base.replace(/[^A-Za-z0-9]/g, "");
  if (!b || !/^[a-z]/.test(b)) b = "field" + b;
  if (RESERVED_KEYS.has(b)) b += "Field";
  if (!keys.has(b) && KEY_PATTERN.test(b)) return b;
  for (let i = 2; ; i++) if (!keys.has(b + i)) return b + i;
}

/** A new component with sensible defaults for its type. */
export function newComponent(type: FieldType | ContainerType, keys: Set<string>): Component {
  const key = uniqueKey(type === "section" ? "section" : type === "columns" ? "columns" : type === "tabs" ? "tabs" : type, keys);
  keys.add(key);
  if (type === "section") return { type, key, label: CONTAINER_LABELS.section, components: [] };
  if (type === "columns") return { type, key, columns: [{ width: 12, components: [] }, { width: 12, components: [] }] };
  if (type === "tabs") return { type, key, tabs: [{ key: "tab1", label: "زبانهٔ ۱", components: [] }, { key: "tab2", label: "زبانهٔ ۲", components: [] }] };
  const f: FieldComponent = { type, key, label: FIELD_TYPE_LABELS[type] };
  switch (type) {
    case "select": case "radio": case "multiselect": case "checkboxes":
      f.options = [{ value: "o1", label: "گزینهٔ ۱" }, { value: "o2", label: "گزینهٔ ۲" }];
      break;
    case "grid":
      f.components = [{ type: "text", key: "title", label: "شرح" }, { type: "number", key: "qty", label: "تعداد" }];
      break;
    case "currency": f.showWords = true; break;
    case "html": f.content = "متن راهنما"; f.label = "متن ثابت"; break;
    case "divider": f.label = ""; break;
    case "image": case "signature": f.accept = "image/*"; break;
    case "lookup": f.optionsSource = { type: "form", formKey: "", valueField: "", labelField: "" }; break;
    case "calc": f.calc = ""; break;
    case "rating": f.validation = { max: 5 }; break;
    case "slider": f.validation = { min: 0, max: 100 }; break;
  }
  return f;
}

/** A copy with fresh keys (duplicate). */
export function duplicate(comp: Component, keys: Set<string>): Component {
  const c = clone(comp);
  const rekey = (x: Component) => {
    x.key = uniqueKey(x.key.replace(/\d+$/, ""), keys);
    keys.add(x.key);
    if (isContainer(x)) for (const l of innerLists(x)) l.components.forEach(rekey);
  };
  rekey(c);
  if ("label" in c && c.label) (c as any).label = c.label + " (رونوشت)";
  return c;
}

/** Appends generated components, renaming keys that already exist. */
export function appendAll(schema: FormSchema, comps: Component[]): FormSchema {
  const keys = allKeys(schema);
  const rename = (x: Component) => {
    if (keys.has(x.key)) x.key = uniqueKey(x.key, keys);
    keys.add(x.key);
    if (isContainer(x)) for (const l of innerLists(x)) l.components.forEach(rename);
  };
  const copy = clone(comps);
  copy.forEach(rename);
  return { ...clone(schema), components: [...clone(schema.components), ...copy] };
}
