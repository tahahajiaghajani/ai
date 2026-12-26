"use client";

import { useRef } from "react";
import { toast } from "@/components/admin/client";

/**
 * The typed slip of a temporary password. It exists only in the answer of the action that made it: once the
 * page is left or reloaded it is gone, and nobody — the manager included — can read it again.
 */
export function PasswordSlip({ name, phone, password, fresh = false }: { name: string; phone: string; password: string; fresh?: boolean }) {
  const out = useRef<HTMLElement>(null);
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(password);
      toast("گذرواژه رونوشت شد.");
    } catch {
      // no clipboard here (an address without https): the text is selected instead, ready for Ctrl+C
      const el = out.current;
      if (el) window.getSelection()?.selectAllChildren(el);
      toast("گذرواژه برگزیده شد؛ آن را رونوشت کنید.");
    }
  };
  return (
    <div className="ad-pp-slip" role="status">
      <p className="ad-pp-slip-head">
        <span>{fresh ? "حساب تازه" : "گذرواژۀ تازه"}</span>
        <span>تنها یک بار</span>
      </p>
      <dl>
        <div>
          <dt>عضو</dt>
          <dd dir="auto">{name}</dd>
        </div>
        <div>
          <dt>شمارۀ همراه</dt>
          <dd className="ad-mono">{phone}</dd>
        </div>
        <div>
          <dt>گذرواژۀ موقت</dt>
          <dd>
            <code ref={out} className="ad-pp-slip-pass">
              {password}
            </code>
          </dd>
        </div>
      </dl>
      <button type="button" className="ad-btn ad-btn-line ad-btn-small" onClick={copy}>
        رونوشت گذرواژه
      </button>
      <p className="ad-pp-slip-foot">این گذرواژه دیگر نمایش داده نخواهد شد. همین حالا آن را به عضو برسانید؛ او پس از ورود می‌تواند در «حساب من» گذرواژۀ خودش را بگذارد.</p>
    </div>
  );
}
