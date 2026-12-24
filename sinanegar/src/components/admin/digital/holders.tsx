"use client";

import { useActionState, useEffect } from "react";
import { setMemberAccess } from "@/app/actions/admin-members";
import { toast } from "@/components/admin/client";
import type { MemberState } from "@/components/admin/orders/words";

/**
 * Opens this work for one member, or closes it again: a form with one button (the action of the member's own
 * page, which redraws the page it was sent from).
 */
export function AccessButton({ member, item, open, name }: { member: string; item: string; open: boolean; name: string }) {
  const [state, action, pending] = useActionState<MemberState, FormData>(setMemberAccess, null);
  useEffect(() => {
    if (!state) return;
    if (!state.ok) toast(state.error, "bad");
    else toast(open ? `برای ${name} باز شد.` : `برای ${name} بسته شد.`);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state]);
  return (
    <form action={action}>
      <input type="hidden" name="member" value={member} />
      <input type="hidden" name="item" value={item} />
      <input type="hidden" name="open" value={open ? "1" : "0"} />
      <button type="submit" className={`ad-btn ad-btn-small ${open ? "ad-btn-line" : "ad-btn-quiet"}`} disabled={pending} aria-busy={pending || undefined} aria-label={open ? `بازکردن این اثر برای ${name}` : `بستن این اثر برای ${name}`}>
        {open ? "بازکردن" : "بستن"}
      </button>
    </form>
  );
}
