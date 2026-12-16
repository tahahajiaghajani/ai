"use client";

import { useEffect, useState } from "react";

/**
 * The shop's chapters as typed tabs. In the server's HTML they are plain links to the chapters of one long page;
 * once the page is awake, choosing one leaves only that chapter on the page («همه» brings the rest back).
 */
export function ChapterTabs({ tabs, all, label }: { tabs: { id: string; label: string; count: string }[]; all: string; label: string }) {
  const [pick, setPick] = useState("");

  useEffect(() => {
    const fromHash = () => {
      const id = location.hash.slice(1);
      if (tabs.some((t) => t.id === id)) setPick(id);
    };
    fromHash();
    window.addEventListener("hashchange", fromHash);
    return () => window.removeEventListener("hashchange", fromHash);
  }, [tabs]);

  useEffect(() => {
    for (const t of tabs) {
      const el = document.getElementById(t.id);
      if (el) el.hidden = !!pick && pick !== t.id;
    }
  }, [pick, tabs]);

  const choose = (id: string) => (e: React.MouseEvent) => {
    e.preventDefault();
    setPick(id);
    history.replaceState(null, "", id ? `#${id}` : location.pathname + location.search);
  };

  return (
    <nav aria-label={label} className="shop-tabs">
      <ul className="tabs">
        <li>
          <a href="#shop-top" className="tab" aria-current={pick === "" ? "true" : undefined} onClick={choose("")}>
            {all}
          </a>
        </li>
        {tabs.map((t) => (
          <li key={t.id}>
            <a href={`#${t.id}`} className="tab" aria-current={pick === t.id ? "true" : undefined} onClick={choose(t.id)}>
              {t.label}
              <small>{t.count}</small>
            </a>
          </li>
        ))}
      </ul>
    </nav>
  );
}
