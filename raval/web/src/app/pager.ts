// Page numbers that are read, not drawn: AntD's pager writes the number of each page into the item's title (the
// browser's tooltip, in the system font) and aria-label (what a screen reader says) itself, in Latin digits
// (rc-pagination's Pager: String(page)) — no prop of the pager, of Table or of ConfigProvider changes them. The theme's
// font draws the numbers on the items with Persian digits (theme.ts); this gives the two attributes Persian digits, for
// every pager of the app (App.tsx watches the page for as long as the app runs).
import { faDigits } from "@/lib/persian";

const PAGER = ".ant-pagination";
const READ = ["title", "aria-label"];
const READ_IN_PAGER = READ.map((a) => `${PAGER} [${a}]`).join(", ");

/** The read attributes of an element inside a pager, with Persian digits (a no-op for one that has none to change). */
function fix(el: Element) {
  for (const name of READ) {
    const value = el.getAttribute(name);
    if (value && /[0-9]/.test(value)) el.setAttribute(name, faDigits(value));
  }
}

/** Every pager inside (or around) this node. */
function fixWithin(node: Element) {
  if (node.closest(PAGER)) fix(node);
  node.querySelectorAll(READ_IN_PAGER).forEach(fix);
}

/**
 * Gives the titles and aria-labels of every pager under root — those there now and those AntD writes later (a new
 * table, another page, an updated item) — Persian digits. Returns the function that stops watching.
 */
export function persianPagerDigits(root: Element = document.body): () => void {
  fixWithin(root);
  const observer = new MutationObserver((records) => {
    for (const r of records) {
      if (r.type === "attributes") {
        if (r.target instanceof Element && r.target.closest(PAGER)) fix(r.target);
      } else r.addedNodes.forEach((n) => n instanceof Element && fixWithin(n));
    }
  });
  observer.observe(root, { subtree: true, childList: true, attributes: true, attributeFilter: READ });
  return () => observer.disconnect();
}
