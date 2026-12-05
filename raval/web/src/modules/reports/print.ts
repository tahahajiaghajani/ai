// Prints and images of reports and dashboards. They take data off the screen as the Excel file does, so they follow its
// rule («خروجی و چاپ» on the report or dashboard and on the data): without it the page offers none of them and its print
// is blank (reports.css, .rpt-no-export); with it the server allows and audits each one before the browser makes it.
import { useEffect, useRef } from "react";

/** A print the page started itself, after the server allowed and logged it: the browser's own «beforeprint» skips it. */
let ownPrint = false;

/** Prints the page once the server has allowed and logged it (a refusal throws, and nothing is printed). */
export async function printAfter(log: () => Promise<unknown>): Promise<void> {
  await log();
  ownPrint = true;
  try {
    window.print();
  } finally {
    ownPrint = false;
  }
}

/** Makes and saves an image once the server has allowed and logged it. */
export async function imageAfter(log: () => Promise<unknown>, save: () => void | Promise<void>): Promise<void> {
  await log();
  await save();
}

/**
 * Logs the prints the browser starts by itself (Ctrl+P, its menu) for a person who may print: the browser does not wait
 * for the server, so these are only audited. For anyone else `log` is null and the print is blank.
 */
export function usePrintLog(log: (() => Promise<unknown>) | null) {
  const latest = useRef(log);
  useEffect(() => { latest.current = log; });
  const on = log !== null;
  useEffect(() => {
    if (!on) return;
    const before = () => {
      if (!ownPrint) latest.current?.().catch(() => {});
    };
    window.addEventListener("beforeprint", before);
    return () => window.removeEventListener("beforeprint", before);
  }, [on]);
}
