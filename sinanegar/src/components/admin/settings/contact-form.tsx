"use client";

import { useActionState, useEffect, useState } from "react";
import { saveContact } from "@/app/actions/admin-settings";
import { channels } from "@/lib/contact";
import type { Contact } from "@/lib/types";
import { SaveBar, useAnswer, useUnsaved } from "@/components/admin/client";
import { Block, Field, Notice } from "@/components/admin/ui";
import { tidyContact, type ContactState } from "@/components/admin/settings/words";

const stamp = (c: Contact) => JSON.stringify(tidyContact(c));

/** the channels the footer of every page repeats (the rest are on the contact page only) */
const FOOT = new Set(["address", "landline", "mobile", "email", "instagram", "telegram", "bale", "whatsapp"]);

/**
 * «تماس با ما». Beside the fields stands the list exactly as the site will draw it (the same `channels()` the
 * pages use): a field left empty has no line there — neither its value nor its title.
 */
export function ContactForm({ initial }: { initial: Contact }) {
  const [state, action, pending] = useActionState<ContactState, FormData>(saveContact, null);
  // a refusal that came back to a plain post (no scripts) is redrawn with what was typed
  const [v, setV] = useState<Contact>(() => (state && !state.ok && state.typed ? state.typed : initial));
  useAnswer(state);
  // what was stored is what the fields show afterwards (trimmed, links completed)
  useEffect(() => {
    if (state?.ok) setV(state.saved);
  }, [state]);
  const dirty = stamp(v) !== stamp(initial);
  useUnsaved(dirty && !pending);

  const set = (k: Exclude<keyof Contact, "address" | "hours">) => (e: { target: { value: string } }) => setV((c) => ({ ...c, [k]: e.target.value }));
  const setL = (k: "address" | "hours", l: "fa" | "en") => (e: { target: { value: string } }) => setV((c) => ({ ...c, [k]: { ...c[k], [l]: e.target.value } }));
  const bad = (field: string) => (state && !state.ok && state.field === field ? state.error : null);
  const shown = channels(tidyContact(v), "fa");

  return (
    <form action={action} className="ad-st-split" noValidate>
      <div className="ad-st-main">
        <Notice title="خانه‌ای که خالی بماند، در سایت نیست.">هر راه تماسی که این‌جا ننویسید در هیچ صفحه‌ای نمی‌آید: نه نوشته‌اش و نه عنوانش. اگر تنها ایمیل را بنویسید، سایت تنها ایمیل را نشان می‌دهد.</Notice>

        <Block title="نشانی و ساعت کار">
          <div className="ad-fields">
            <Field label="نشانی" half>
              <textarea className="ad-input" name="address_fa" rows={3} maxLength={400} value={v.address.fa} onChange={setL("address", "fa")} />
            </Field>
            <Field label="نشانی (انگلیسی)" half hint="خالی بماند، صفحۀ انگلیسی همان نشانی فارسی را می‌آورد.">
              <textarea className="ad-input" name="address_en" rows={3} maxLength={400} dir="ltr" lang="en" value={v.address.en} onChange={setL("address", "en")} />
            </Field>
            <Field label="پیوند نقشه" error={bad("map")} hint="نشانی کامل دفتر روی نقشه (نشان، بلد، Google Maps)؛ نشانی نوشته‌شده به آن پیوند می‌خورد. بدون نشانی، دیده نمی‌شود.">
              <input className="ad-input" name="map" type="url" inputMode="url" dir="ltr" maxLength={500} placeholder="https://" autoComplete="off" spellCheck={false} value={v.map} onChange={set("map")} />
            </Field>
            <Field label="ساعت کار" half>
              <input className="ad-input" name="hours_fa" maxLength={200} value={v.hours.fa} onChange={setL("hours", "fa")} />
            </Field>
            <Field label="ساعت کار (انگلیسی)" half>
              <input className="ad-input" name="hours_en" maxLength={200} dir="ltr" lang="en" value={v.hours.en} onChange={setL("hours", "en")} />
            </Field>
          </div>
        </Block>

        <Block title="تلفن و ایمیل">
          <div className="ad-fields">
            <Field label="تلفن ثابت" half error={bad("landline")} hint="با پیش‌شماره؛ مانند ۰۲۱۱۲۳۴۵۶۷۸. همان‌گونه که می‌نویسید نشان داده می‌شود.">
              <input className="ad-input" name="landline" type="tel" inputMode="tel" dir="ltr" maxLength={40} autoComplete="off" value={v.landline} onChange={set("landline")} />
            </Field>
            <Field label="تلفن همراه" half error={bad("mobile")} hint="مانند ۰۹۱۲۱۲۳۴۵۶۷.">
              <input className="ad-input" name="mobile" type="tel" inputMode="tel" dir="ltr" maxLength={40} autoComplete="off" value={v.mobile} onChange={set("mobile")} />
            </Field>
            <Field label="ایمیل" error={bad("email")}>
              <input className="ad-input" name="email" type="email" inputMode="email" dir="ltr" maxLength={200} autoComplete="off" spellCheck={false} placeholder="info@example.com" value={v.email} onChange={set("email")} />
            </Field>
          </div>
        </Block>

        <Block title="شبکه‌ها و پیام‌رسان‌ها" note="شناسه یا نشانی کامل">
          <div className="ad-fields">
            <Field label="اینستاگرام" half error={bad("instagram")} hint="شناسه (با یا بی @) یا نشانی کامل صفحه.">
              <input className="ad-input" name="instagram" dir="ltr" maxLength={200} autoComplete="off" spellCheck={false} placeholder="sinanegar" value={v.instagram} onChange={set("instagram")} />
            </Field>
            <Field label="تلگرام" half error={bad("telegram")} hint="شناسۀ کانال یا حساب، یا نشانی t.me آن.">
              <input className="ad-input" name="telegram" dir="ltr" maxLength={200} autoComplete="off" spellCheck={false} placeholder="sinanegar" value={v.telegram} onChange={set("telegram")} />
            </Field>
            <Field label="پیام‌رسان بله" half error={bad("bale")} hint="شناسۀ کانال یا حساب، یا نشانی ble.ir آن.">
              <input className="ad-input" name="bale" dir="ltr" maxLength={200} autoComplete="off" spellCheck={false} placeholder="sinanegar" value={v.bale} onChange={set("bale")} />
            </Field>
            <Field label="واتساپ" half error={bad("whatsapp")} hint="شمارۀ همراه (مانند ۰۹۱۲۱۲۳۴۵۶۷) یا پیوند کامل گفت‌وگو.">
              <input className="ad-input" name="whatsapp" dir="ltr" maxLength={200} autoComplete="off" spellCheck={false} value={v.whatsapp} onChange={set("whatsapp")} />
            </Field>
          </div>
        </Block>

        {state && !state.ok && !state.field ? <Notice tone="warn" live title={state.error} /> : null}
        <SaveBar pending={pending} note={dirty ? "تغییرهای ذخیره‌نشده" : state?.ok ? "ذخیره شد" : undefined} tone={dirty ? "dirty" : "ok"} />
      </div>

      <aside className="ad-st-side" aria-label="پیش‌نمایش">
        <div className="ad-st-proof">
          <h2>
            آنچه سایت نشان می‌دهد
            <small>پیش‌نمایش زنده</small>
          </h2>
          {shown.length ? (
            <dl>
              {shown.map((ch) => (
                <div key={ch.key}>
                  <dt>{ch.label}</dt>
                  <dd>
                    {ch.href ? (
                      <a className="ad-link" href={ch.href} target="_blank" rel="noopener noreferrer" dir={ch.ltr ? "ltr" : undefined}>
                        {ch.text}
                      </a>
                    ) : (
                      <span dir={ch.ltr ? "ltr" : undefined}>{ch.text}</span>
                    )}
                    {FOOT.has(ch.key) ? null : <small>تنها در صفحۀ تماس</small>}
                  </dd>
                </div>
              ))}
            </dl>
          ) : (
            <p className="ad-muted">هنوز چیزی نوشته نشده است؛ سایت هیچ راه تماسی نشان نمی‌دهد و جای خالی هم نمی‌گذارد.</p>
          )}
          <p className="ad-hint">این فهرست در صفحۀ «تماس با ما» می‌آید و جز ساعت کار، در پایین همۀ صفحه‌ها نیز. صفحه‌های انگلیسی، نشانی و ساعت کار انگلیسی را می‌آورند.</p>
        </div>
      </aside>
    </form>
  );
}
