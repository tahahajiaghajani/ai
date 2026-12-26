"use client";

import { useState } from "react";
import { PartForm } from "@/components/admin/digital/part-form";
import { Uploader } from "@/components/admin/digital/uploader";

export type Way = "upload" | "link" | "text";
const WAYS: [Way, string][] = [
  ["upload", "بارگذاری پرونده"],
  ["link", "پیوند مستقیم"],
  ["text", "متن خواندنی"],
];

/**
 * «افزودن بخش»: the three ways a part comes to be. The ways are links (so the right form is drawn even before
 * the scripts arrive); once they have, switching keeps what is typed and a queue of uploads that is under way.
 */
export function Adder({ itemId, limit, initial }: { itemId: string; limit: number; initial: Way }) {
  const [way, setWay] = useState<Way>(initial);
  return (
    <div className="ad-dg-add">
      <nav aria-label="شیوۀ افزودن بخش">
        <ul className="ad-tabs">
          {WAYS.map(([k, label]) => (
            <li key={k}>
              <a
                href={`/admin/digital/${itemId}?add=${k}#add`}
                aria-current={way === k ? "true" : undefined}
                onClick={(e) => {
                  e.preventDefault();
                  setWay(k);
                }}
              >
                {label}
              </a>
            </li>
          ))}
        </ul>
      </nav>
      <div hidden={way !== "upload"}>
        <Uploader itemId={itemId} limit={limit} />
        <noscript>
          <p className="ad-hint">بارگذاری پرونده به اجرای اسکریپت‌های مرورگر نیاز دارد؛ «پیوند مستقیم» و «متن خواندنی» بدون آن نیز کار می‌کنند.</p>
        </noscript>
      </div>
      <div hidden={way !== "link"}>
        <PartForm itemId={itemId} way="link" limit={limit} />
      </div>
      <div hidden={way !== "text"}>
        <PartForm itemId={itemId} way="text" limit={limit} />
      </div>
    </div>
  );
}
