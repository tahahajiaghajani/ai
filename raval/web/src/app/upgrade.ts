// A tab open since before an upgrade asks for a page's file of the earlier release, which the server no longer has: the
// page is loaded anew, from the release served now, instead of showing an error.

const KEY = "raval:reloaded";

/** Once a minute at most: a file that is missing for another reason must not make the page reload for ever. */
export function reloadAfterUpgrade(reload: () => void = () => location.reload()): void {
  window.addEventListener("vite:preloadError", (e) => {
    try {
      if (Date.now() - Number(sessionStorage.getItem(KEY) ?? 0) < 60_000) return;
      sessionStorage.setItem(KEY, String(Date.now()));
    } catch {
      return; // storage blocked: nothing would end the reloads
    }
    e.preventDefault();
    reload();
  });
}
