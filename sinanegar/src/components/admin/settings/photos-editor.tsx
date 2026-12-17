"use client";

import { useEffect, useRef, useState } from "react";
import { savePhotos } from "@/app/actions/admin-settings";
import { faNum } from "@/lib/i18n";
import type { Pic } from "@/lib/types";
import { seedPic } from "@/content/photos";
import { SaveBar, useAction, useUnsaved } from "@/components/admin/client";
import { ImageInput } from "@/components/admin/upload";
import { Field, Pill, PlusIcon, TrashIcon } from "@/components/admin/ui";
import { CAPTION_MAX, type Frame, type FrameInput } from "@/components/admin/settings/words";

const toInput = (f: Frame): FrameInput => ({ seed: f.seed, media: f.media, fa: f.fa.trim(), en: f.en.trim(), hidden: f.hidden });
const stamp = (list: Frame[]) => JSON.stringify(list.map(toInput));

const stroke = { viewBox: "0 0 24 24", fill: "none", stroke: "currentColor", strokeWidth: 1.5, strokeLinecap: "round", strokeLinejoin: "round", "aria-hidden": true } as const;
const UpIcon = () => (
  <svg {...stroke}>
    <path d="M12 19V5M6 11l6-6 6 6" />
  </svg>
);
const DownIcon = () => (
  <svg {...stroke}>
    <path d="M12 5v14M6 13l6 6 6-6" />
  </svg>
);

let made = 0;

/**
 * «قاب‌ها و عکس‌ها»: every photograph of the site with the words under it. The order of the list is the order
 * of the album «قاب‌های ماندگار»; a built-in picture also has its page in «the Sinanegar book», where it stays
 * even when it is taken out of the album. Nothing is stored until «ذخیره» — one save for the whole list.
 */
export function PhotosEditor({ initial }: { initial: Frame[] }) {
  const [frames, setFrames] = useState<Frame[]>(initial);
  const [busy, setBusy] = useState<Record<string, boolean>>({});
  // each picker starts empty again once its picture has been taken into the list
  const [round, setRound] = useState<Record<string, number>>({});
  const [said, setSaid] = useState("");
  const [run, pending] = useAction();
  const list = useRef<HTMLOListElement>(null);
  const refocus = useRef<{ key: string; want: string } | null>(null);

  const dirty = stamp(frames) !== stamp(initial);
  useUnsaved(dirty && !pending);
  const bare = frames.some((f) => !f.seed && !f.media);
  const uploading = Object.values(busy).some(Boolean);

  // a row that moved (or a new one) takes the hand along
  useEffect(() => {
    const want = refocus.current;
    refocus.current = null;
    if (!want) return;
    const row = list.current?.querySelector<HTMLElement>(`[data-key="${want.key}"]`);
    (row?.querySelector<HTMLElement>(`${want.want}:not(:disabled)`) ?? row?.querySelector<HTMLElement>("button[data-move]:not(:disabled)"))?.focus();
    if (want.want === "input") row?.scrollIntoView({ block: "center" });
  });

  const patch = (key: string, next: Partial<Frame>) => setFrames((all) => all.map((f) => (f.key === key ? { ...f, ...next } : f)));
  const move = (key: string, by: -1 | 1) => {
    const from = frames.findIndex((f) => f.key === key);
    const to = from + by;
    if (from < 0 || to < 0 || to >= frames.length) return;
    const next = [...frames];
    next.splice(to, 0, next.splice(from, 1)[0]);
    setFrames(next);
    refocus.current = { key, want: `button[data-move="${by < 0 ? "up" : "down"}"]` };
    setSaid(`قاب به جای ${faNum(to + 1)} رفت.`);
  };
  const add = () => {
    const key = `new-${++made}`;
    setFrames((all) => [...all, { key, pic: null, fa: "", en: "", hidden: false, inBook: false }]);
    refocus.current = { key, want: "input" };
    setSaid("قاب تازه‌ای در پایان فهرست افزوده شد.");
  };
  const taken = (key: string, pic: Pic | null) => {
    if (!pic?.id) return;
    patch(key, { media: pic.id, pic });
    setRound((r) => ({ ...r, [key]: (r[key] ?? 0) + 1 }));
    setSaid("تصویر تازه گذاشته شد؛ با «ذخیره» در سایت می‌نشیند.");
  };

  const adder = (
    <button type="button" className="ad-btn ad-btn-line" onClick={add}>
      <PlusIcon />
      افزودن قاب تازه
    </button>
  );

  return (
    <form
      className="ad-st-frames"
      onSubmit={(e) => {
        e.preventDefault();
        if (!pending && !bare && !uploading) run(() => savePhotos(frames.map(toInput)));
      }}
    >
      <div className="ad-tools">
        <p className="ad-tools-note">
          {faNum(frames.length)} عکس · {faNum(frames.filter((f) => !f.hidden).length)} قاب در آلبوم
        </p>
        <span className="ad-spacer" />
        {adder}
      </div>

      <ol ref={list} className="ad-st-list">
        {frames.map((f, i) => {
          const pic = f.pic ?? (f.seed ? seedPic(f.seed) : null);
          const name = f.fa.trim() || `قاب ${faNum(i + 1)}`;
          return (
            <li key={f.key} data-key={f.key} className="ad-st-frame" data-hidden={f.hidden ? "" : undefined}>
              <span className="ad-st-folio" aria-hidden="true">
                {faNum(String(i + 1).padStart(2, "0"))}
              </span>

              <div className="ad-st-pic" data-empty={pic ? undefined : ""}>
                {/* eslint-disable-next-line @next/next/no-img-element */}
                {pic ? <img src={pic.src} srcSet={pic.srcset} sizes="12rem" width={pic.w} height={pic.h} alt={name} loading="lazy" decoding="async" /> : <span>هنوز تصویری ندارد</span>}
              </div>

              <div className="ad-st-swap">
                <span className="ad-label">{pic ? "تعویض تصویر" : "تصویر این قاب"}</span>
                <ImageInput key={round[f.key] ?? 0} label={`${pic ? "تعویض تصویر" : "تصویر"} «${name}»`} onChange={(p) => taken(f.key, p)} onBusy={(b) => setBusy((all) => (!!all[f.key] === b ? all : { ...all, [f.key]: b }))} />
                {f.seed && f.media ? (
                  <button
                    type="button"
                    className="ad-btn ad-btn-quiet ad-btn-small"
                    onClick={() => {
                      patch(f.key, { media: undefined, pic: null });
                      setSaid("تصویر نخست بازگشت.");
                    }}
                  >
                    بازگرداندن تصویر نخست
                  </button>
                ) : null}
              </div>

              <div className="ad-st-body">
                {f.inBook || f.media || !f.seed ? (
                  <p className="ad-st-marks">
                    {f.inBook ? <Pill tone="line">در کتاب سینانگار به‌کار رفته</Pill> : null}
                    {f.seed && f.media ? <Pill tone="accent">تصویر جایگزین</Pill> : null}
                    {f.seed ? null : <Pill tone="muted">{f.key.startsWith("new-") ? "قاب تازه" : "افزودۀ شما"}</Pill>}
                  </p>
                ) : null}
                <div className="ad-fields">
                  <Field label="متن زیر تصویر" half>
                    <input className="ad-input" maxLength={CAPTION_MAX} value={f.fa} onChange={(e) => patch(f.key, { fa: e.target.value })} />
                  </Field>
                  <Field label="متن زیر تصویر (انگلیسی)" half>
                    <input className="ad-input" dir="ltr" lang="en" maxLength={CAPTION_MAX} value={f.en} onChange={(e) => patch(f.key, { en: e.target.value })} />
                  </Field>
                </div>
                <div className="ad-st-row">
                  <label className="ad-check">
                    <input type="checkbox" checked={!f.hidden} onChange={(e) => patch(f.key, { hidden: !e.target.checked })} />
                    <span>در آلبوم «قاب‌های ماندگار»</span>
                  </label>
                  <span className="ad-spacer" />
                  <span className="ad-st-move">
                    <button type="button" data-move="up" aria-label={`بالا بردن «${name}»`} title="بالاتر" disabled={i === 0} onClick={() => move(f.key, -1)}>
                      <UpIcon />
                    </button>
                    <button type="button" data-move="down" aria-label={`پایین بردن «${name}»`} title="پایین‌تر" disabled={i === frames.length - 1} onClick={() => move(f.key, 1)}>
                      <DownIcon />
                    </button>
                  </span>
                  {f.seed ? null : (
                    <button
                      type="button"
                      className="ad-btn ad-btn-danger ad-btn-small"
                      onClick={() => {
                        setFrames((all) => all.filter((x) => x.key !== f.key));
                        setSaid(`قاب «${name}» از فهرست برداشته شد.`);
                      }}
                    >
                      <TrashIcon />
                      پاک‌کردن قاب
                    </button>
                  )}
                </div>
              </div>
            </li>
          );
        })}
      </ol>

      <div className="ad-tools">{adder}</div>
      <span className="sr" role="status" aria-live="polite">
        {said}
      </span>
      <SaveBar
        pending={pending}
        disabled={bare || uploading || !dirty}
        note={uploading ? "تصویر در راه است…" : bare ? "قابی بی‌تصویر مانده است: برایش تصویری بگذارید یا پاکش کنید." : dirty ? "تغییرهای ذخیره‌نشده" : "همه‌چیز ذخیره است"}
        tone={bare || dirty ? "dirty" : "ok"}
      />
    </form>
  );
}
