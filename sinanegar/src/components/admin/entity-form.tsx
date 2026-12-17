"use client";

import { useActionState, useDeferredValue, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { deleteEntity, saveEntity } from "@/app/actions/admin";
import { ConfirmButton, SaveBar, toast, useUnsaved } from "@/components/admin/client";
import { ENTITY_PLACES } from "@/components/admin/nav";
import type { FormValue, FormValues, SaveState } from "@/components/admin/types";
import { Notice } from "@/components/admin/ui";
import { FileInput, ImageInput, ImagesInput } from "@/components/admin/upload";
import { Rich } from "@/components/ui/rich";
import { date, faNum, latinDigits, money } from "@/lib/i18n";
import { JALALI_MONTHS, isoToJalali, jalaliToIso } from "@/lib/jalali";
import { ENTITIES, SPEC_LABELS, type EntityKey, type Field } from "@/lib/schema";
import { SPEC_KEYS, type FileRef, type Pic } from "@/lib/types";

/**
 * The one form of the three collections, drawn from lib/schema.ts: every field type of the schema has its
 * control here, so a field added to the schema appears in the panel by itself.
 *   <EntityForm entity="items" id={row.id} initial={formValues(e, row, media)} />   (id null = a new entry)
 * It posts to the saveEntity action as a plain form (each control carries its own `name`); what the library
 * refuses is shown at the field it names.
 */

type Triple = [string, string, string];
const text = (v: FormValue | undefined) => (typeof v === "string" ? v : "");
const pics = (v: FormValue | undefined) => (Array.isArray(v) && typeof v[0] !== "string" ? (v as Pic[]) : []);
const triple = (v: FormValue | undefined): Triple => (Array.isArray(v) && v.length === 3 && typeof v[0] === "string" ? (v as Triple) : ["", "", ""]);
const record = (v: FormValue | undefined) => (v && typeof v === "object" && !Array.isArray(v) && !("src" in v) && !("url" in v) ? (v as Record<string, string>) : {});

/** what is compared to know whether something changed: pictures and files by their ids */
function stamp(values: FormValues): string {
  return JSON.stringify(values, (_, v) => (v && typeof v === "object" && !Array.isArray(v) && "id" in v && ("src" in v || "url" in v) ? (v as { id: string }).id : v));
}

/** the Jalali day typed in three boxes → `YYYY-MM-DD`, "" while incomplete, null when no such day exists */
function isoOf([y, m, d]: Triple): string | null {
  if (!y.trim() || !m || !d.trim()) return "";
  return jalaliToIso(Number(latinDigits(y)), Number(m), Number(latinDigits(d))) || null;
}

function todayTriple(): Triple {
  const j = isoToJalali(new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Tehran" }).format(new Date()));
  return j ? [faNum(j[0]), String(j[1]), faNum(j[2])] : ["", "", ""];
}

/** the one-line guide to the small markup of components/ui/rich.tsx */
function Markup() {
  return (
    <span className="ad-markup">
      سطر خالی = بند تازه · <code>## سرفصل</code> · <code>### زیرفصل</code> · <code>&gt; نقل‌قول</code> · <code>- فهرست</code> · <code>**پررنگ**</code> · <code>*کج*</code> · <code>[متن](https://…)</code> · <code>![زیرنویس](image:2)</code> = دومین تصویر از «تصویرهای بیشتر»
    </span>
  );
}

function RichControl({ id, name, value, onChange, max, ltr, gallery, describedBy }: { id: string; name: string; value: string; onChange: (v: string) => void; max?: number; ltr?: boolean; gallery: Pic[]; describedBy?: string }) {
  const [preview, setPreview] = useState(true);
  const shown = useDeferredValue(value);
  return (
    <>
      <div className="ad-rich" data-preview={preview ? "" : undefined}>
        <textarea id={id} name={name} className="ad-input" value={value} onChange={(e) => onChange(e.target.value)} maxLength={max} dir={ltr ? "ltr" : undefined} lang={ltr ? "en" : undefined} aria-describedby={describedBy} />
        {preview ? (
          <div className="ad-preview" dir={ltr ? "ltr" : undefined} lang={ltr ? "en" : undefined} aria-label="پیش‌نمایش">
            <small>پیش‌نمایش</small>
            {shown.trim() ? <Rich text={shown} gallery={gallery} className="prose" /> : <p className="ad-muted">آنچه می‌نویسید همین‌جا، به شکلی که در سایت می‌آید، دیده می‌شود.</p>}
          </div>
        ) : null}
      </div>
      <span className="ad-hint">
        <Markup />{" "}
        <button type="button" className="ad-link" aria-pressed={preview} onClick={() => setPreview(!preview)}>
          {preview ? "بستن پیش‌نمایش" : "نمایش پیش‌نمایش"}
        </button>
      </span>
    </>
  );
}

function DateControl({ id, name, value, onChange }: { id: string; name: string; value: Triple; onChange: (v: Triple) => void }) {
  const [y, m, d] = value;
  const iso = isoOf(value);
  const empty = !y && !m && !d;
  return (
    <>
      <div className="ad-date" role="group" aria-labelledby={`${id}-l`}>
        <input id={id} className="ad-input" name={`${name}__d`} value={d} onChange={(e) => onChange([y, m, e.target.value])} inputMode="numeric" maxLength={2} placeholder="روز" aria-label="روز" autoComplete="off" />
        <select className="ad-input" name={`${name}__m`} value={m} onChange={(e) => onChange([y, e.target.value, d])} aria-label="ماه">
          <option value="">ماه</option>
          {JALALI_MONTHS.map((label, i) => (
            <option key={label} value={i + 1}>
              {label}
            </option>
          ))}
        </select>
        <input className="ad-input" data-part="y" name={`${name}__y`} value={y} onChange={(e) => onChange([e.target.value, m, d])} inputMode="numeric" maxLength={4} placeholder="سال" aria-label="سال" autoComplete="off" />
        <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => onChange(todayTriple())}>
          امروز
        </button>
        {empty ? null : (
          <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => onChange(["", "", ""])}>
            پاک‌کردن
          </button>
        )}
      </div>
      {iso === null ? (
        <span className="ad-bad" role="alert">
          چنین روزی در تقویم خورشیدی نیست.
        </span>
      ) : iso ? (
        <span className="ad-hint">
          {date("fa", iso)} · <span className="ltr">{date("en", iso)}</span>
        </span>
      ) : empty ? null : (
        <span className="ad-hint">روز، ماه و سال را کامل کنید.</span>
      )}
    </>
  );
}

export function EntityForm({ entity, id, initial, justSaved = false }: { entity: EntityKey; id: string | null; initial: FormValues; justSaved?: boolean }) {
  const e = ENTITIES[entity];
  const place = ENTITY_PLACES[entity];
  const [state, action, pending] = useActionState<SaveState, FormData>(saveEntity, null);
  // a refusal that came back as a whole page (the form was posted before the scripts arrived, or without them) is redrawn with what was typed
  const [values, setValues] = useState<FormValues>(() => (state && !state.ok && state.typed ? { ...initial, ...state.typed } : initial));
  const [saved, setSaved] = useState(() => stamp(initial));
  // (a save posted as a plain page comes back with its answer already there)
  const [fresh, setFresh] = useState(justSaved || state?.ok === true);
  const [busy, setBusy] = useState<Record<string, boolean>>({});
  const sent = useRef<FormValues>(initial);
  const form = useRef<HTMLFormElement>(null);

  const now = useMemo(() => stamp(values), [values]);
  const dirty = now !== saved;
  const uploading = Object.values(busy).some(Boolean);
  const set = (name: string, v: FormValue) => setValues((old) => ({ ...old, [name]: v }));
  // «ذخیره شد» stays until the next change
  useEffect(() => {
    if (dirty) setFresh(false);
  }, [dirty]);
  const busyOf = (name: string) => (b: boolean) => setBusy((old) => (old[name] === b ? old : { ...old, [name]: b }));
  const visible = (f: Field) => !f.when || f.when[1].includes(text(values[f.when[0]]));

  // the answer of the action: a quiet word when it went through, the field to look at when it did not
  useEffect(() => {
    if (!state) return;
    if (state.ok) {
      const kept = { ...sent.current, slug: state.slug };
      setSaved(stamp(kept));
      setValues((old) => (text(old.slug) === text(sent.current.slug) ? { ...old, slug: state.slug } : old));
      setFresh(true);
      toast(state.message);
      return;
    }
    toast(state.error, "bad");
    const el = state.field ? form.current?.querySelector<HTMLElement>(`#f-${state.field}`) : null;
    el?.scrollIntoView({ block: "center" });
    el?.focus({ preventScroll: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state?.at]);

  // unsaved work is not lost by a slip: closing the tab asks, and so does a link that leads elsewhere
  useUnsaved(dirty);

  // Ctrl+S (⌘S) saves, as in anything one writes in
  useEffect(() => {
    const key = (ev: KeyboardEvent) => {
      if (!(ev.ctrlKey || ev.metaKey) || ev.altKey || ev.key.toLowerCase() !== "s") return;
      ev.preventDefault();
      form.current?.requestSubmit();
    };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, []);

  const error = (name: string) => (state && !state.ok && state.field === name ? state.error : null);
  const loose = state && !state.ok && !(state.field && fieldNames(e.groups).includes(state.field)) ? state.error : null;
  const gallery = pics(values.gallery);

  function control(f: Field): ReactNode {
    const fid = `f-${f.name}`;
    const bad = error(f.name);
    const v = values[f.name];
    const dir = f.ltr ? "ltr" : undefined;
    const lang = f.ltr ? "en" : undefined;
    const hintId = f.hint || bad ? `${fid}-h` : undefined;
    const common = { id: fid, name: f.name, className: "ad-input", dir, lang, "aria-describedby": hintId, "aria-invalid": bad ? true : undefined, "aria-required": f.required || undefined };
    let body: ReactNode;
    let count: ReactNode = null;
    let plainLabel = true;

    switch (f.type) {
      case "text":
        body = <input {...common} value={text(v)} onChange={(ev) => set(f.name, ev.target.value)} maxLength={f.max} autoComplete="off" />;
        break;
      case "tags":
        body = <input {...common} value={text(v)} onChange={(ev) => set(f.name, ev.target.value)} autoComplete="off" />;
        break;
      case "area": {
        const n = text(v).length;
        if (f.max) count = <small data-over={n > f.max * 0.95 ? "" : undefined}>{`${faNum(n)} / ${faNum(f.max)}`}</small>;
        body = <textarea {...common} value={text(v)} onChange={(ev) => set(f.name, ev.target.value)} maxLength={f.max} rows={4} />;
        break;
      }
      case "rich":
        body = <RichControl id={fid} name={f.name} value={text(v)} onChange={(x) => set(f.name, x)} max={f.max} ltr={f.ltr} gallery={gallery} describedBy={hintId} />;
        break;
      case "slug":
        body = (
          <div className="ad-affix">
            <span>{place.site}/</span>
            <input {...common} dir="ltr" value={text(v)} onChange={(ev) => set(f.name, ev.target.value)} maxLength={f.max} autoComplete="off" spellCheck={false} />
          </div>
        );
        break;
      case "int": {
        // the same cleaning as the server's: digits of either script, «٬» or «,» between thousands; anything else
        // («۲۷۵.۵۰۰», «۲۷۵/۵۰۰», a word) is said at once instead of being read as another amount
        const digits = latinDigits(text(v)).replace(/[,٬\s]/g, "");
        const n = /^\d+$/.test(digits) ? Number(digits) : NaN;
        body = (
          <>
            <input {...common} value={text(v)} onChange={(ev) => set(f.name, ev.target.value)} inputMode="numeric" maxLength={14} autoComplete="off" />
            {/price/.test(f.name) && digits ? (
              <span className="ad-hint">{Number.isFinite(n) ? (n === 0 ? "رایگان" : money("fa", n)) : "تنها رقم بنویسید؛ جداکنندۀ هزارگان «٬» یا «,» آزاد است."}</span>
            ) : null}
          </>
        );
        break;
      }
      case "select":
        body = (
          <select {...common} value={text(v)} onChange={(ev) => set(f.name, ev.target.value)}>
            {(f.options ?? []).map(([k, label]) => (
              <option key={k} value={k}>
                {label}
              </option>
            ))}
          </select>
        );
        break;
      case "bool":
        plainLabel = false;
        body = (
          <label className="ad-check">
            <input id={fid} type="checkbox" name={f.name} checked={v === true} onChange={(ev) => set(f.name, ev.target.checked)} aria-describedby={hintId} />
            <span>{f.label}</span>
          </label>
        );
        break;
      case "image":
        plainLabel = false;
        body = <ImageInput name={f.name} label={f.label} initial={(initial[f.name] as Pic | null) ?? null} onChange={(p) => set(f.name, p)} onBusy={busyOf(f.name)} />;
        break;
      case "images":
        plainLabel = false;
        body = <ImagesInput name={f.name} label={f.label} initial={pics(initial[f.name])} onChange={(p) => set(f.name, p)} onBusy={busyOf(f.name)} />;
        break;
      case "file":
        plainLabel = false;
        body = <FileInput name={f.name} label={f.label} initial={(initial[f.name] as FileRef | null) ?? null} onChange={(x) => set(f.name, x)} onBusy={busyOf(f.name)} />;
        break;
      case "date":
        plainLabel = false;
        body = <DateControl id={fid} name={f.name} value={triple(v)} onChange={(x) => set(f.name, x)} />;
        break;
      case "specs": {
        plainLabel = false;
        const s = record(v);
        body = (
          <div className="ad-specs" role="group" aria-label={f.label}>
            {SPEC_KEYS.map((k, i) => (
              <label key={k} className="ad-spec">
                <span>{SPEC_LABELS[k].fa}</span>
                <input id={i === 0 ? fid : undefined} className="ad-input" name={`${f.name}.${k}`} value={s[k] ?? ""} onChange={(ev) => set(f.name, { ...s, [k]: ev.target.value })} maxLength={200} autoComplete="off" />
              </label>
            ))}
          </div>
        );
        break;
      }
    }

    const showLabel = f.type !== "bool" && f.type !== "specs";
    return (
      <div key={f.name} className={`ad-field${f.half ? " ad-half" : ""}`} data-bad={bad ? "" : undefined}>
        {showLabel ? (
          plainLabel ? (
            <label className="ad-label" htmlFor={fid}>
              {f.label}
              {f.required ? <em aria-hidden="true">*</em> : null}
              {count}
            </label>
          ) : (
            <span className="ad-label" id={`${fid}-l`}>
              {f.label}
            </span>
          )
        ) : null}
        {body}
        {bad ? (
          <span id={hintId} className="ad-bad" role="alert">
            {bad}
          </span>
        ) : f.hint ? (
          <span id={hintId} className="ad-hint">
            {f.hint}
          </span>
        ) : null}
      </div>
    );
  }

  let folio = 0;
  return (
    <form
      ref={form}
      action={action}
      noValidate
      onSubmit={(ev) => {
        if (uploading) {
          ev.preventDefault();
          return toast("تا پایان فرستادن تصویرها و پرونده‌ها شکیبا باشید.", "bad");
        }
        sent.current = values;
      }}
    >
      <input type="hidden" name="entity" value={entity} />
      <input type="hidden" name="id" value={id ?? ""} />
      {id && entity === "items" ? <input type="hidden" name="stock__was" value={text(initial.stock)} /> : null}
      {/* without scripts nothing can point at the refused field: the page says it at its head */}
      {state && !state.ok ? (
        <noscript>
          <Notice tone="warn">{state.error}</Notice>
        </noscript>
      ) : null}
      {e.groups.map((g) => {
        const fields = g.fields.filter(visible);
        if (!fields.length) return null;
        folio += 1;
        const gid = `g-${folio}`;
        return (
          <section key={g.title} className="ad-group" aria-labelledby={gid}>
            <h2 id={gid}>
              <i aria-hidden="true">{faNum(String(folio).padStart(2, "0"))}</i>
              {g.title}
            </h2>
            <div className="ad-fields">{fields.map(control)}</div>
          </section>
        );
      })}

      {loose ? (
        <Notice tone="warn" live>
          {loose}
        </Notice>
      ) : null}

      <SaveBar
        pending={pending}
        disabled={uploading}
        label={id ? "ذخیره" : `ذخیرۀ ${e.one}`}
        tone={uploading ? undefined : fresh && !dirty ? "ok" : dirty ? "dirty" : undefined}
        note={uploading ? "در حال فرستادن پرونده…" : fresh && !dirty ? (values.published === false ? "ذخیره شد — اکنون در سایت پنهان است." : "ذخیره شد.") : dirty ? "تغییرهای ذخیره‌نشده" : ""}
      >
        {id ? <ConfirmButton label="پاک‌کردن" title={`این ${e.one} پاک شود؟`} text={entity === "items" ? "از سایت و پنل برداشته می‌شود و تصویرها و پرونده‌هایش نیز پاک می‌شوند. اثر دیجیتالی که برای عضوی باز است پاک نمی‌شود؛ برای برداشتن آن از فروشگاه، «در سایت نمایش داده شود» را خاموش کنید. این کار بازگشت ندارد." : "از سایت و پنل برداشته می‌شود و تصویرها و پرونده‌هایش نیز پاک می‌شوند. این کار بازگشت ندارد."} confirm="بله، پاک شود" action={() => deleteEntity(entity, id)} className="ad-btn ad-btn-quiet ad-btn-small" /> : null}
      </SaveBar>
    </form>
  );
}

const fieldNames = (groups: { fields: Field[] }[]) => groups.flatMap((g) => g.fields.map((f) => f.name));
