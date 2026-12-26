"use client";

import Link from "next/link";
import { useActionState, useEffect, useState } from "react";
import { setMemberAccess } from "@/app/actions/admin-members";
import { toast } from "@/components/admin/client";
import { Empty } from "@/components/admin/ui";
import { fold, type MemberState } from "@/components/admin/orders/words";

/** one digital work of the shop as the member's page shows it (everything already in words) */
export type AccessRow = { id: string; title: string; kind: string; price: string; open: boolean; how: string; orderId: string | null; notes: string[] };

/**
 * The switch of one work. It is a form with one button, so it also works before the scripts arrive; while the
 * answer is on its way the switch already shows where it is going.
 */
function AccessSwitch({ member, row }: { member: string; row: AccessRow }) {
  const [state, action, pending] = useActionState<MemberState, FormData>(setMemberAccess, null);
  useEffect(() => {
    if (state && !state.ok) toast(state.error, "bad");
  }, [state]);
  const on = pending ? !row.open : row.open;
  return (
    <form action={action} className="ad-pp-switch">
      <input type="hidden" name="member" value={member} />
      <input type="hidden" name="item" value={row.id} />
      <input type="hidden" name="open" value={row.open ? "0" : "1"} />
      <span aria-hidden="true" data-on={on ? "" : undefined}>
        {on ? "باز" : "بسته"}
      </span>
      <button type="submit" role="switch" className="ad-switch" aria-checked={on} aria-busy={pending || undefined} aria-label={`باز برای این عضو: ${row.title}`} title={row.open ? "بستن این اثر برای عضو" : "بازکردن این اثر برای عضو"} />
    </form>
  );
}

/** «آثار باز برای این عضو»: every digital work with its switch; a quick filter once the list is long */
export function AccessList({ member, rows }: { member: string; rows: AccessRow[] }) {
  const [q, setQ] = useState("");
  const [only, setOnly] = useState<"all" | "open" | "closed">("all");
  const needle = fold(q);
  const list = rows.filter((r) => (only === "all" || (only === "open") === r.open) && (!needle || fold(`${r.title} ${r.kind}`).includes(needle)));
  const many = rows.length > 6;
  return (
    <>
      {many ? (
        <div className="ad-tools ad-pp-quick">
          <input className="ad-input" type="search" value={q} onChange={(e) => setQ(e.target.value)} placeholder="یافتن اثر با نام" aria-label="یافتن اثر با نام" />
          <div role="group" aria-label="نمایش">
            {(
              [
                ["all", "همه"],
                ["open", "بازها"],
                ["closed", "بسته‌ها"],
              ] as const
            ).map(([k, label]) => (
              <button key={k} type="button" className="ad-btn ad-btn-quiet ad-btn-small" aria-pressed={only === k} onClick={() => setOnly(k)}>
                {label}
              </button>
            ))}
          </div>
        </div>
      ) : null}
      {list.length ? (
        <ul className="ad-pp-works">
          {list.map((r) => (
            <li key={r.id} data-open={r.open ? "" : undefined}>
              <div>
                <b>{r.title}</b>
                <small>
                  <span>{r.kind}</span>
                  <span>{r.price}</span>
                  {r.notes.map((n) => (
                    <em key={n}>{n}</em>
                  ))}
                </small>
              </div>
              <p>
                {r.open ? (
                  r.orderId ? (
                    <Link className="ad-link" href={`/admin/orders/${r.orderId}`}>
                      {r.how}
                    </Link>
                  ) : (
                    r.how
                  )
                ) : null}
              </p>
              <AccessSwitch member={member} row={r} />
            </li>
          ))}
        </ul>
      ) : (
        <Empty title="اثری با این گزینش نیست." />
      )}
    </>
  );
}
