"use client";

import { useActionState, useEffect, useState } from "react";
import { saveShop } from "@/app/actions/admin-settings";
import type { ShopSettings } from "@/lib/settings";
import { SaveBar, useAnswer, useUnsaved } from "@/components/admin/client";
import { Block, Field, Notice } from "@/components/admin/ui";
import type { ShopState } from "@/components/admin/settings/words";

const stamp = (s: ShopSettings) => JSON.stringify([s.open, s.note.fa.trim(), s.note.en.trim()]);

/**
 * The shop's one switch. While it is off the catalogue stays where it is, but nothing can be put in a basket or
 * ordered, and the sentence below is shown in its place.
 */
export function ShopForm({ initial }: { initial: ShopSettings }) {
  const [state, action, pending] = useActionState<ShopState, FormData>(saveShop, null);
  const [v, setV] = useState<ShopSettings>(() => (state && !state.ok && state.typed ? state.typed : initial));
  useAnswer(state);
  useEffect(() => {
    if (state?.ok) setV(state.saved);
  }, [state]);
  const dirty = stamp(v) !== stamp(initial);
  useUnsaved(dirty && !pending);
  const note = (l: "fa" | "en") => (e: { target: { value: string } }) => setV((s) => ({ ...s, note: { ...s.note, [l]: e.target.value } }));

  return (
    <form action={action}>
      <div className="ad-st-state" data-off={initial.open ? undefined : ""}>
        <span>اکنون در سایت</span>
        <strong>{initial.open ? "ثبت سفارش باز است" : "ثبت سفارش بسته است"}</strong>
      </div>

      <Block title="ثبت سفارش">
        <label className="ad-check">
          <input type="checkbox" name="open" checked={v.open} onChange={(e) => setV((s) => ({ ...s, open: e.target.checked }))} />
          <span>ثبت سفارش باز است</span>
        </label>
        <p className="ad-hint ad-st-gloss">با بستن آن، کالاها و خدمات همچنان در فروشگاه دیده می‌شوند، ولی کسی نمی‌تواند چیزی به سبد بیفزاید یا سفارشی ثبت کند. سفارش‌های پیشین و پیگیری آن‌ها دست نمی‌خورد.</p>
      </Block>

      <Block title="یادداشت فروشگاه" note="هنگام بسته‌بودن نشان داده می‌شود">
        <div className="ad-fields">
          <Field label="یادداشت" half hint="برای نمونه: «تا پانزدهم فروردین سفارش نمی‌پذیریم.» خالی بماند، سایت تنها می‌نویسد: «ثبت سفارش در این روزها بسته است.»">
            <textarea className="ad-input" name="note_fa" rows={4} maxLength={400} value={v.note.fa} onChange={note("fa")} />
          </Field>
          <Field label="یادداشت (انگلیسی)" half hint="خالی بماند، صفحه‌های انگلیسی همان یادداشت فارسی را می‌آورند.">
            <textarea className="ad-input" name="note_en" rows={4} maxLength={400} dir="ltr" lang="en" value={v.note.en} onChange={note("en")} />
          </Field>
        </div>
      </Block>

      {state && !state.ok ? <Notice tone="warn" live title={state.error} /> : null}
      <SaveBar pending={pending} note={dirty ? "تغییرهای ذخیره‌نشده" : state?.ok ? "ذخیره شد" : undefined} tone={dirty ? "dirty" : "ok"} />
    </form>
  );
}
