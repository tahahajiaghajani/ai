"use client";

import { useActionState, useDeferredValue, useEffect, useState } from "react";
import { savePartForm } from "@/app/actions/admin-parts";
import { clock } from "@/lib/part-types";
import { faNum } from "@/lib/i18n";
import { Rich } from "@/components/ui/rich";
import { toast } from "@/components/admin/client";
import { Field, Notice } from "@/components/admin/ui";
import { ReplaceFile } from "@/components/admin/digital/uploader";
import { sizeFa, type PartRow, type PartState } from "@/components/admin/digital/words";

type Values = { kind: string; title_fa: string; title_en: string; url: string; length: string; body_fa: string; body_en: string; sample: string };

const blank = (kind: string): Values => ({ kind, title_fa: "", title_en: "", url: "", length: "", body_fa: "", body_en: "", sample: "" });
const of = (p: PartRow): Values => ({ kind: p.kind, title_fa: p.title_fa, title_en: p.title_en, url: p.source === "url" ? p.url : "", length: p.seconds ? clock(p.seconds) : "", body_fa: p.body_fa, body_en: p.body_en, sample: p.sample ? "on" : "" });

/** a text in the small markup of components/ui/rich.tsx, with what it becomes on the site beside it */
function RichBox({ id, name, value, onChange, ltr = false, required = false }: { id: string; name: string; value: string; onChange: (v: string) => void; ltr?: boolean; required?: boolean }) {
  const shown = useDeferredValue(value);
  return (
    <div className="ad-rich ad-dg-rich" data-preview="">
      <textarea id={id} name={name} className="ad-input" value={value} onChange={(e) => onChange(e.target.value)} maxLength={200000} required={required} dir={ltr ? "ltr" : undefined} lang={ltr ? "en" : undefined} />
      <div className="ad-preview" dir={ltr ? "ltr" : undefined} lang={ltr ? "en" : undefined} aria-label="پیش‌نمایش">
        <small>پیش‌نمایش</small>
        {shown.trim() ? <Rich text={shown} className="prose" /> : <p className="ad-muted">آنچه می‌نویسید همین‌جا، به شکلی که در سایت می‌آید، دیده می‌شود.</p>}
      </div>
    </div>
  );
}

const MARKUP = (
  <span className="ad-markup">
    سطر خالی = بند تازه · <code>## سرفصل</code> · <code>### زیرفصل</code> · <code>&gt; نقل‌قول</code> · <code>- فهرست</code> · <code>**پررنگ**</code> · <code>*کج*</code> · <code>[متن](https://…)</code>
  </span>
);

/**
 * The form of one part. Three faces: a new part behind a direct link (`way="link"`), a new text to read on the
 * site (`way="text"`), or a part that exists (`part`): its titles, its length, «نمونه», and what it is made of.
 * It is a plain form with an action, so it also saves before the scripts arrive.
 */
export function PartForm({ itemId, way, part, limit, closeHref, onClose }: { itemId: string; way: "link" | "text"; part?: PartRow; limit: number; closeHref?: string; onClose?: () => void }) {
  const [state, action, pending] = useActionState<PartState, FormData>(savePartForm, null);
  const start = part ? of(part) : blank(way === "text" ? "text" : "audio");
  // a form that was posted as a plain page and refused is redrawn with what was typed
  const [v, setV] = useState<Values>(() => (state && !state.ok && state.typed ? { ...start, ...state.typed } : start));
  const set = (k: keyof Values) => (val: string) => setV((now) => ({ ...now, [k]: val }));
  const bad = (f: string) => (state && !state.ok && state.field === f ? state.error : null);

  useEffect(() => {
    if (!state) return;
    if (!state.ok) return toast(state.error, "bad");
    toast(part ? "ذخیره شد." : "بخش تازه افزوده شد.");
    if (part) onClose?.();
    else setV(blank(v.kind === "text" ? "text" : v.kind));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state]);

  const text = v.kind === "text";
  const uploaded = part?.source === "upload";
  const idp = part ? `p${part.id.slice(0, 8)}` : way;

  return (
    <form action={action} className="ad-fields ad-dg-form" aria-label={part ? `ویرایش بخش: ${part.title_fa}` : text ? "افزودن متن خواندنی" : "افزودن بخش با پیوند مستقیم"}>
      <input type="hidden" name="item" value={itemId} />
      {part ? <input type="hidden" name="id" value={part.id} /> : null}
      {text || uploaded ? <input type="hidden" name="kind" value={v.kind} /> : null}

      <Field label="عنوان بخش" required error={bad("title_fa")} half>
        <input className="ad-input" name="title_fa" value={v.title_fa} onChange={(e) => set("title_fa")(e.target.value)} required maxLength={200} placeholder={text ? "مثلاً: پیش‌گفتار" : "مثلاً: فصل یکم"} autoComplete="off" />
      </Field>
      <Field label="عنوان بخش (انگلیسی)" error={bad("title_en")} hint="اختیاری؛ در نسخۀ انگلیسی سایت می‌آید." half>
        <input className="ad-input ltr" dir="ltr" lang="en" name="title_en" value={v.title_en} onChange={(e) => set("title_en")(e.target.value)} maxLength={200} autoComplete="off" />
      </Field>

      {uploaded && part ? (
        <div className="ad-field">
          <span className="ad-label">پروندۀ این بخش</span>
          <div className="ad-file ad-dg-filed">
            <span className="ad-file-name">{part.name}</span>
            <small>{sizeFa(part.size)}</small>
            <ReplaceFile itemId={itemId} partId={part.id} kind={part.kind === "audio" ? "audio" : "file"} limit={limit} />
          </div>
          <span className="ad-hint">پروندۀ تازه جای پروندۀ کنونی را می‌گیرد (تا {sizeFa(limit)})؛ عنوان، جایگاه و «نمونه» می‌ماند.</span>
        </div>
      ) : null}

      {!text && !uploaded ? (
        <>
          <Field label="گونۀ پرونده" required error={bad("kind")} half>
            <select className="ad-input" name="kind" value={v.kind} onChange={(e) => set("kind")(e.target.value)}>
              <option value="audio">شنیدنی (MP3، M4A، OGG)</option>
              <option value="file">پرونده (PDF یا EPUB)</option>
            </select>
          </Field>
          <Field label="پیوند مستقیم پرونده" required error={bad("url")} hint="نشانی کامل پرونده‌ای که جای دیگری نگه‌داری می‌شود، با https://. این نشانی در هیچ صفحه‌ای نوشته نمی‌شود." half>
            <input className="ad-input ltr" dir="ltr" name="url" type="url" inputMode="url" value={v.url} onChange={(e) => set("url")(e.target.value)} required maxLength={800} placeholder="https://…" autoComplete="off" spellCheck={false} />
          </Field>
        </>
      ) : null}

      {v.kind === "audio" ? (
        <Field label="مدت" error={bad("length")} hint={uploaded ? "هنگام بارگذاری از خودِ پرونده خوانده شده است؛ اگر نادرست است درستش کنید." : "دقیقه:ثانیه، مانند ۴۲:۱۰ یا ۱:۰۵:۳۰."} half>
          <input className="ad-input ltr ad-dg-len-in" dir="ltr" name="length" value={v.length} onChange={(e) => set("length")(e.target.value)} maxLength={10} inputMode="numeric" placeholder="0:00" autoComplete="off" />
        </Field>
      ) : null}

      {text ? (
        <>
          <div className="ad-field" data-bad={bad("body_fa") ? "" : undefined}>
            <label className="ad-label" htmlFor={`${idp}-fa`}>
              متن<em aria-hidden="true">*</em>
              <span className="ad-dg-count">{v.body_fa ? `${faNum(v.body_fa.length)} نویسه` : ""}</span>
            </label>
            <RichBox id={`${idp}-fa`} name="body_fa" value={v.body_fa} onChange={set("body_fa")} required />
            {bad("body_fa") ? (
              <span className="ad-bad" role="alert">
                {bad("body_fa")}
              </span>
            ) : (
              <span className="ad-hint">{MARKUP}</span>
            )}
          </div>
          <div className="ad-field">
            <label className="ad-label" htmlFor={`${idp}-en`}>
              متن (انگلیسی)
            </label>
            <RichBox id={`${idp}-en`} name="body_en" value={v.body_en} onChange={set("body_en")} ltr />
            <span className="ad-hint">اختیاری؛ اگر خالی بماند، در نسخۀ انگلیسی همان متن فارسی می‌آید.</span>
          </div>
        </>
      ) : null}

      <label className="ad-check ad-dg-check">
        <input type="checkbox" name="sample" checked={v.sample === "on"} onChange={(e) => set("sample")(e.target.checked ? "on" : "")} />
        <span>
          نمونه
          <small>بخش نمونه برای هر بازدیدکننده باز است، بی‌آنکه عضو باشد یا اثر برایش باز شده باشد.</small>
        </span>
      </label>

      {state && !state.ok && !state.field ? <Notice tone="warn" live title={state.error} /> : null}
      <div className="ad-dg-foot">
        <button type="submit" className="ad-btn" disabled={pending} aria-busy={pending || undefined}>
          {pending ? "در حال ذخیره…" : part ? "ذخیره" : "افزودن بخش"}
        </button>
        {part && closeHref ? (
          <a
            href={closeHref}
            className="ad-btn ad-btn-quiet"
            onClick={(e) => {
              if (!onClose) return;
              e.preventDefault();
              onClose();
            }}
          >
            انصراف
          </a>
        ) : null}
      </div>
    </form>
  );
}
