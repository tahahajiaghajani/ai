/**
 * A tiny in-memory stand-in for the Supabase client: enough of the query builder (select / insert / update /
 * delete with eq, neq, is, not … is, in, lt, gte, contains, or(…) with eq/neq/lt/lte/gt/gte/in/is, quoted values and nested
 * and(…), order (one or more columns), limit, range, maybeSingle, single, select-after-write, upsert), optional unique
 * indexes, column defaults, `on delete cascade`, a hook that holds a request back (to play two requests in a chosen
 * order) and rpc for the server code under test. Unknown columns in a
 * write fail like PostgREST (PGRST204) when the table declares its columns, so "before the migration" paths can be
 * tested too. Like hosted Supabase (PostgREST max-rows), a read returns at most `maxRows` rows per request, silently —
 * code that may read more pages with range (src/lib/db.ts allRows).
 */
type Row = Record<string, unknown>;
type Filter = (r: Row) => boolean;

export class FakeDb {
  tables: Record<string, Row[]> = {};
  /** PostgREST's max-rows: the most rows one read returns (no error, no hint) */
  maxRows = 1000;
  /** tables that do not exist yet (a database before their SQL file): every request fails like PostgREST (PGRST205) */
  missingTables = new Set<string>();
  /** how many reads each table answered (to see that a long list was read page by page) */
  reads: Record<string, number> = {};
  columns: Record<string, string[]> = {};
  /**
   * Unique indexes by table, optionally partial (`where`): an insert whose columns equal those of a row already there
   * (both kept by `where`) fails like Postgres (23505).
   */
  uniques: Record<string, { name: string; cols: string[]; where?: (r: Row) => boolean }[]> = {};
  rpcs: Record<string, (args: Record<string, unknown>) => { data: unknown; error: { message: string; code?: string } | null }> = {};
  /** foreign keys `on delete cascade`: deleting rows of a table also deletes the rows of `table` whose `col` names them */
  cascades: Record<string, { table: string; col: string }[]> = {};
  calls: { table: string; op: string; values?: Row }[] = [];
  /** values an insert gets for the columns it leaves out (the database's defaults, e.g. created_at = now()) */
  defaults: Record<string, () => Row> = {};
  /**
   * Called before each request runs: a promise returned holds the request back until it settles (it then runs on the
   * data as it is by then). `trace` lists the filters ("is.revoked_at.null", "eq.user_id", "lt.expires_at", …).
   */
  hold: ((q: { table: string; op: string; cols: string; trace: string[]; values: Row | Row[] | null }) => Promise<unknown> | undefined) | null = null;
  /** objects removed from storage (bucket/path) */
  removed: string[] = [];
  storage = {
    from: (bucket: string) => ({
      remove: async (paths: string[]) => {
        this.removed.push(...paths.map((p) => `${bucket}/${p}`));
        return { data: [], error: null };
      },
    }),
  };

  table(name: string): Row[] {
    return (this.tables[name] ??= []);
  }

  from(name: string) {
    return new Query(this, name);
  }

  rpc(name: string, args: Record<string, unknown> = {}) {
    const fn = this.rpcs[name];
    return Promise.resolve(fn ? fn(args) : { data: null, error: { message: `Could not find the function public.${name}`, code: "PGRST202" } });
  }
}

class Query implements PromiseLike<{ data: unknown; error: { message: string; code?: string } | null; count?: number }> {
  private op: "select" | "insert" | "update" | "delete" | "upsert" = "select";
  private values: Row | Row[] | null = null;
  private filters: Filter[] = [];
  private cols = "*";
  private returning = false;
  private one: "single" | "maybe" | null = null;
  private limitN: number | null = null;
  private offset = 0;
  private orderBy: { col: string; asc: boolean }[] = [];
  private counting = false;
  private head = false;
  private trace: string[] = [];
  private signal: AbortSignal | null = null;

  constructor(
    private db: FakeDb,
    private name: string,
  ) {}

  select(cols = "*", opts: { count?: string; head?: boolean } = {}) {
    if (this.op === "select") this.cols = cols;
    else this.returning = true;
    this.counting = Boolean(opts.count);
    this.head = Boolean(opts.head);
    return this;
  }
  insert(v: Row | Row[]) {
    this.op = "insert";
    this.values = v;
    return this;
  }
  /** upsert on the first column of the row's natural key ("key" when present, otherwise "id") */
  upsert(v: Row) {
    this.op = "upsert";
    this.values = v;
    return this;
  }
  contains(col: string, vs: unknown[]) {
    this.trace.push(`cs.${col}`);
    this.filters.push((r) => Array.isArray(r[col]) && vs.every((x) => (r[col] as unknown[]).includes(x)));
    return this;
  }
  update(v: Row) {
    this.op = "update";
    this.values = v;
    return this;
  }
  delete() {
    this.op = "delete";
    return this;
  }
  eq(col: string, v: unknown) {
    this.trace.push(`eq.${col}`);
    this.filters.push((r) => value(r, col) === v);
    return this;
  }
  neq(col: string, v: unknown) {
    this.trace.push(`neq.${col}`);
    this.filters.push((r) => value(r, col) !== v);
    return this;
  }
  lte(col: string, v: number) {
    this.trace.push(`lte.${col}`);
    this.filters.push((r) => Number(value(r, col)) <= v);
    return this;
  }
  /** before: numbers, or timestamps written as ISO strings (null never matches, as in SQL) */
  lt(col: string, v: number | string) {
    this.trace.push(`lt.${col}`);
    this.filters.push((r) => {
      const x = value(r, col);
      if (x === null || x === undefined) return false;
      return typeof v === "number" ? Number(x) < v : Date.parse(String(x)) < Date.parse(v);
    });
    return this;
  }
  /** at or after: numbers, or timestamps written as ISO strings (null never matches, as in SQL) */
  gte(col: string, v: number | string) {
    this.trace.push(`gte.${col}`);
    this.filters.push((r) => {
      const x = value(r, col);
      if (x === null || x === undefined) return false;
      return typeof v === "number" ? Number(x) >= v : Date.parse(String(x)) >= Date.parse(v);
    });
    return this;
  }
  is(col: string, v: unknown) {
    this.trace.push(`is.${col}.${v}`);
    this.filters.push((r) => (r[col] ?? null) === v);
    return this;
  }
  /** not(col, "is", null): the column is set (the only negation the code under test uses) */
  not(col: string, op: string, v: unknown) {
    if (op !== "is") throw new Error(`fake-db: not.${op} is not supported`);
    this.trace.push(`not.${col}.is.${v}`);
    this.filters.push((r) => (r[col] ?? null) !== v);
    return this;
  }
  in(col: string, vs: unknown[]) {
    this.trace.push(`in.${col}`);
    this.filters.push((r) => vs.includes(r[col]));
    return this;
  }
  or(expr: string) {
    this.trace.push(`or.${expr}`);
    this.filters.push(logicTree("or", expr));
    return this;
  }
  order(col: string, o: { ascending?: boolean } = {}) {
    this.orderBy.push({ col, asc: o.ascending !== false });
    return this;
  }
  limit(n: number) {
    this.limitN = n;
    return this;
  }
  /** rows from..to, both included (supabase-js: offset and limit) */
  range(from: number, to: number) {
    this.offset = from;
    this.limitN = to - from + 1;
    return this;
  }
  maybeSingle() {
    this.one = "maybe";
    return this;
  }
  /** like supabase-js: once the signal fires, the request answers with an error (a held one gives up waiting) */
  abortSignal(signal: AbortSignal) {
    this.signal = signal;
    return this;
  }
  single() {
    this.one = "single";
    return this;
  }

  private pick(r: Row): Row {
    if (this.cols === "*" || !this.cols) return { ...r };
    const out: Row = {};
    for (const c of this.cols.split(",").map((x) => x.trim())) out[c] = r[c] ?? null;
    return out;
  }

  private unknownColumn(v: Row): string | null {
    const known = this.db.columns[this.name];
    if (!known) return null;
    return Object.keys(v).find((k) => !known.includes(k)) ?? null;
  }

  private run(): { data: unknown; error: { message: string; code?: string } | null; count?: number } {
    if (this.db.missingTables.has(this.name)) return { data: null, error: { message: `Could not find the table 'public.${this.name}' in the schema cache`, code: "PGRST205" } };
    const t = this.db.table(this.name);
    const match = (r: Row) => this.filters.every((f) => f(r));
    let rows: Row[];
    if (this.op === "insert") {
      const list = Array.isArray(this.values) ? this.values : [this.values!];
      for (const v of list) {
        const bad = this.unknownColumn(v);
        if (bad) return { data: null, error: { message: `Could not find the '${bad}' column`, code: "PGRST204" } };
        const keeps = (u: { where?: (r: Row) => boolean }, r: Row) => !u.where || u.where(r);
        const clash = (this.db.uniques[this.name] ?? []).find((u) => keeps(u, v) && t.some((r) => keeps(u, r) && u.cols.every((c) => (r[c] ?? null) === (v[c] ?? null))));
        if (clash) return { data: null, error: { message: `duplicate key value violates unique constraint "${clash.name}"`, code: "23505" } };
      }
      const defaults = this.db.defaults[this.name];
      rows = list.map((v) => ({ id: crypto.randomUUID(), ...(defaults ? defaults() : {}), ...v }));
      t.push(...rows);
      this.db.calls.push({ table: this.name, op: "insert" });
    } else if (this.op === "upsert") {
      const v = this.values as Row;
      const bad = this.unknownColumn(v);
      if (bad) return { data: null, error: { message: `Could not find the '${bad}' column`, code: "PGRST204" } };
      const k = "key" in v ? "key" : "id";
      const cur = t.find((r) => r[k] === v[k]);
      if (cur) Object.assign(cur, v);
      else t.push({ ...v });
      rows = [cur ?? v];
    } else if (this.op === "update") {
      const bad = this.unknownColumn(this.values as Row);
      if (bad) return { data: null, error: { message: `Could not find the '${bad}' column`, code: "PGRST204" } };
      rows = t.filter(match);
      for (const r of rows) Object.assign(r, this.values);
      this.db.calls.push({ table: this.name, op: "update", values: this.values as Row });
    } else if (this.op === "delete") {
      rows = t.filter(match);
      this.db.tables[this.name] = t.filter((r) => !match(r));
      for (const { table, col } of this.db.cascades[this.name] ?? []) {
        const gone = new Set(rows.map((r) => r.id));
        this.db.tables[table] = this.db.table(table).filter((r) => !gone.has(r[col]));
      }
    } else {
      if (this.cols !== "*" && this.db.columns[this.name]) {
        const missing = this.cols.split(",").map((x) => x.trim()).find((c) => !this.db.columns[this.name].includes(c));
        if (missing) return { data: null, error: { message: `column ${missing} does not exist`, code: "42703" } };
      }
      rows = t.filter(match);
      this.db.reads[this.name] = (this.db.reads[this.name] ?? 0) + 1;
    }
    if (this.orderBy.length) {
      const cmp = (x: unknown, y: unknown) => (typeof x === "number" && typeof y === "number" ? x - y : String(x) < String(y) ? -1 : String(x) > String(y) ? 1 : 0);
      rows = [...rows].sort((a, b) => {
        for (const { col, asc } of this.orderBy) {
          const d = cmp(a[col], b[col]);
          if (d) return asc ? d : -d;
        }
        return 0;
      });
    }
    const total = rows.length;
    if (this.op === "select") rows = rows.slice(this.offset, this.limitN === null ? undefined : this.offset + this.limitN).slice(0, this.db.maxRows);
    else if (this.limitN !== null) rows = rows.slice(0, this.limitN);
    if (this.counting) return { data: this.head ? null : rows.map((r) => this.pick(r)), error: null, count: total };
    const out = this.op === "select" || this.returning ? rows.map((r) => this.pick(r)) : null;
    if (this.one) {
      if (!out || out.length === 0) return this.one === "single" ? { data: null, error: { message: "no rows", code: "PGRST116" } } : { data: null, error: null };
      return { data: out[0], error: null };
    }
    return { data: out, error: null };
  }

  then<A, B>(ok?: ((v: { data: unknown; error: { message: string; code?: string } | null; count?: number }) => A | PromiseLike<A>) | null, fail?: ((e: unknown) => B | PromiseLike<B>) | null) {
    const signal = this.signal;
    const answer = () => (signal?.aborted ? { data: null, error: { message: `${(signal.reason as Error | undefined)?.name ?? "AbortError"}: The operation was aborted`, code: "" } } : this.run());
    const wait = this.db.hold?.({ table: this.name, op: this.op, cols: this.cols, trace: this.trace, values: this.values });
    if (wait) {
      const gaveUp = signal ? new Promise<void>((done) => (signal.aborted ? done() : signal.addEventListener("abort", () => done(), { once: true }))) : null;
      return (gaveUp ? Promise.race([wait, gaveUp]) : wait).then(answer).then(ok, fail);
    }
    return Promise.resolve(answer()).then(ok, fail);
  }
}

/** Compares a stored value with a filter's text: timestamps as times, numbers as numbers, anything else as text. */
function compare(x: unknown, v: string): number {
  const iso = /^\d{4}-\d{2}-\d{2}T/;
  if (typeof x === "string" && iso.test(x) && iso.test(v)) return Date.parse(x) - Date.parse(v);
  if (typeof x === "number") return x - Number(v);
  const a = String(x);
  return a < v ? -1 : a > v ? 1 : 0;
}

/** One condition of a PostgREST logic tree ("created_at.lt.\"2026-…\"", "id.in.(a,b)", "and(…)"). */
function logicTree(kind: "or" | "and", body: string): Filter {
  const parts = body.split(/,(?![^(]*\))/);
  const tests = parts.map((p): Filter => {
    const nested = /^(and|or)\((.*)\)$/.exec(p);
    if (nested) return logicTree(nested[1] as "and" | "or", nested[2]);
    const m = /^([\w>-]+)\.(eq|neq|lt|lte|gt|gte|in|is)\.(.+)$/.exec(p);
    if (!m) throw new Error(`fake-db: cannot read the filter ${p}`);
    const [, col, op, raw] = m;
    const val = raw.replace(/^"(.*)"$/, "$1");
    return (r: Row) => {
      const x = value(r, col);
      if (op === "is") return (x ?? null) === (val === "null" ? null : val === "true" ? true : val === "false" ? false : val);
      if (op === "in") return val.replace(/^\(|\)$/g, "").split(",").includes(String(x));
      if (x === null || x === undefined) return false;
      if (op === "eq") return String(x) === val;
      if (op === "neq") return String(x) !== val;
      const d = compare(x, val);
      return op === "lt" ? d < 0 : op === "lte" ? d <= 0 : op === "gt" ? d > 0 : d >= 0;
    };
  });
  return kind === "or" ? (r) => tests.some((t) => t(r)) : (r) => tests.every((t) => t(r));
}

/** A column, or a JSON field written as PostgREST does ("image->>path"). */
function value(r: Row, col: string): unknown {
  const m = /^(\w+)->>(\w+)$/.exec(col);
  if (!m) return r[col];
  const obj = r[m[1]] as Record<string, unknown> | null | undefined;
  const v = obj?.[m[2]];
  return v === undefined || v === null ? null : String(v);
}

/** A cookie jar for next/headers' cookies(). */
export class FakeJar {
  store = new Map<string, string>();
  /** the options each cookie was last set with (httpOnly, maxAge, …) */
  options = new Map<string, Record<string, unknown>>();
  get(name: string) {
    const value = this.store.get(name);
    return value === undefined ? undefined : { name, value };
  }
  set(name: string, value: string, opts: Record<string, unknown> = {}) {
    this.store.set(name, value);
    this.options.set(name, opts);
  }
  delete(name: string) {
    this.store.delete(name);
    this.options.delete(name);
  }
}
