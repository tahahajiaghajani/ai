"use client";

import { useActionState, useEffect, useState, type ReactNode } from "react";
import { partTool, removePart } from "@/app/actions/admin-parts";
import { faNum } from "@/lib/i18n";
import { Rich } from "@/components/ui/rich";
import { ConfirmButton, staying, toast } from "@/components/admin/client";
import { OutIcon, Pill, TrashIcon } from "@/components/admin/ui";
import { PartForm } from "@/components/admin/digital/part-form";
import { hostOf, lengthFa, PART_MARK, sizeFa, type PartRow, type PartState } from "@/components/admin/digital/words";

const arrow = (d: string) => (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d={d} />
  </svg>
);
const UP = arrow("M12 19V5M6 11l6-6 6 6");
const DOWN = arrow("M12 5v14M6 13l6 6 6-6");

/** One button of a row as a form of its own: it works before the scripts arrive, and says what the server answered. */
function Tool({ item, part, op, label, className, disabled = false, role, checked, children }: { item: string; part: string; op: string; label: string; className: string; disabled?: boolean; role?: "switch"; checked?: boolean; children?: ReactNode }) {
  const [state, action, pending] = useActionState<PartState, FormData>(partTool, null);
  useEffect(() => {
    if (!state) return;
    if (!state.ok) toast(state.error, "bad");
    else if (state.message) toast(state.message);
  }, [state]);
  // a switch already shows where it is going while the answer is on its way
  const on = role === "switch" ? (pending ? !checked : !!checked) : undefined;
  return (
    <form action={action}>
      <input type="hidden" name="item" value={item} />
      <input type="hidden" name="part" value={part} />
      <input type="hidden" name="op" value={op} />
      <button type="submit" className={className} role={role} aria-checked={on} aria-label={label} title={label} aria-busy={pending || undefined} disabled={disabled || (pending && role !== "switch")}>
        {children}
      </button>
    </form>
  );
}

/** where a part's content comes from, in a few words */
function Source({ p }: { p: PartRow }) {
  if (p.source === "upload")
    return (
      <>
        <span>پروندۀ بارگذاری‌شده</span>
        <span className="ad-file-name">{p.name}</span>
        {p.size ? <span>{sizeFa(p.size)}</span> : null}
      </>
    );
  if (p.source === "url")
    return (
      <>
        <span>پیوند مستقیم</span>
        <span className="ad-file-name">{hostOf(p.url) || p.url}</span>
      </>
    );
  return (
    <>
      <span>متن نوشته‌شده در پنل</span>
      <span>{faNum(p.body_fa.length)} نویسه</span>
      {p.body_en ? null : <span>بی‌برگردان انگلیسی</span>}
    </>
  );
}

/**
 * «بخش‌ها»: the parts of one work in the order a member meets them. Each row: its number, what it is, where it
 * comes from, its length; then «نمونه», one place up or down, a way for the manager to hear or open it, the
 * form that edits it (opened in place) and its deletion.
 */
export function PartsList({ itemId, parts, limit, editing }: { itemId: string; parts: PartRow[]; limit: number; editing: string }) {
  const [edit, setEdit] = useState(editing);
  const here = `/admin/digital/${itemId}`;
  return (
    <ol className="ad-dg-parts">
      {parts.map((p, i) => {
        const open = edit === p.id;
        return (
          <li key={p.id} id={`p-${p.id}`} data-open={open ? "" : undefined}>
            <span className="ad-dg-n ad-num" aria-hidden="true">
              {faNum(String(i + 1).padStart(2, "0"))}
            </span>
            <div className="ad-dg-what">
              <b>{p.title_fa}</b>
              {p.title_en ? (
                <small dir="ltr" lang="en" className="ad-dg-en">
                  {p.title_en}
                </small>
              ) : null}
              <small className="ad-dg-src">
                <Pill tone={p.kind === "audio" ? "ink" : p.kind === "file" ? "line" : "plain"}>{PART_MARK[p.kind]}</Pill>
                <Source p={p} />
                {p.title_en ? null : <span>بی‌عنوان انگلیسی</span>}
              </small>
            </div>
            <span className="ad-dg-len ad-num">{p.kind === "audio" ? lengthFa(p.seconds) || <span className="ad-muted" title="مدت این بخش دانسته نیست؛ در «ویرایش» بنویسید.">بی‌مدت</span> : null}</span>
            <div className="ad-dg-tools">
              <span className="ad-dg-sample" data-on={p.sample ? "" : undefined}>
                <span aria-hidden="true">نمونه</span>
                <Tool item={itemId} part={p.id} op={p.sample ? "unsample" : "sample"} role="switch" checked={p.sample} className="ad-switch" label={`نمونه (باز برای همه): ${p.title_fa}`} />
              </span>
              <span className="ad-dg-move">
                <Tool item={itemId} part={p.id} op="up" className="ad-btn ad-btn-quiet ad-btn-small ad-dg-ico" disabled={i === 0} label={`یک جا بالاتر: ${p.title_fa}`}>
                  {UP}
                </Tool>
                <Tool item={itemId} part={p.id} op="down" className="ad-btn ad-btn-quiet ad-btn-small ad-dg-ico" disabled={i === parts.length - 1} label={`یک جا پایین‌تر: ${p.title_fa}`}>
                  {DOWN}
                </Tool>
              </span>
              {p.kind === "text" ? null : (
                <a href={`/api/part/${p.id}`} target="_blank" rel="noopener noreferrer" className="ad-btn ad-btn-quiet ad-btn-small" onClick={staying} aria-label={`${p.kind === "audio" ? "شنیدن" : "بازکردن"}: ${p.title_fa}`}>
                  {p.kind === "audio" ? "شنیدن" : "بازکردن"}
                  <OutIcon />
                </a>
              )}
              <a
                href={open ? here : `${here}?edit=${p.id}#p-${p.id}`}
                className="ad-btn ad-btn-quiet ad-btn-small"
                aria-expanded={open}
                onClick={(e) => {
                  e.preventDefault();
                  setEdit(open ? "" : p.id);
                }}
              >
                {open ? "بستن" : "ویرایش"}
              </a>
              <ConfirmButton
                label={<TrashIcon />}
                className="ad-btn ad-btn-quiet ad-btn-small ad-dg-ico ad-dg-del"
                title={`بخش «${p.title_fa}» پاک شود؟`}
                text={p.source === "upload" ? "پروندۀ بارگذاری‌شدۀ این بخش نیز از مخزن پاک می‌شود. این کار بازگشت ندارد." : "این کار بازگشت ندارد."}
                confirm="پاک شود"
                action={() => removePart(p.id)}
              />
            </div>
            {p.kind === "text" && !open ? (
              <details className="ad-dg-read">
                <summary>خواندن متن</summary>
                <div className="ad-preview">
                  <Rich text={p.body_fa} className="prose" />
                </div>
              </details>
            ) : null}
            {open ? (
              <div className="ad-dg-edit">
                <PartForm key={p.id} itemId={itemId} way={p.kind === "text" ? "text" : "link"} part={p} limit={limit} closeHref={here} onClose={() => setEdit("")} />
              </div>
            ) : null}
          </li>
        );
      })}
    </ol>
  );
}
