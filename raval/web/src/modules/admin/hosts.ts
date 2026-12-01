// The allow-list of hosts the server may call (process settings «connectorAllowedHosts»): the process connectors and the
// automation webhooks compare a URL's host, in lower case, with each entry exactly or as «*.domain» (server:
// Connectors.CheckUrl, WebhookSender.CheckUrl). An entry with a scheme, a path or a port would never match.

/** An entry as the server matches it: a pasted URL keeps only its host. */
export function normalizeHost(raw: string): string {
  let h = raw.trim().toLowerCase();
  h = h.replace(/^[a-z][a-z0-9+.-]*:\/\//, ""); // scheme
  h = h.split(/[/?#]/)[0]; // path, query, fragment
  h = h.replace(/^[^@]*@/, ""); // user name and password
  if (h.startsWith("[")) return h.includes("]") ? h.slice(0, h.indexOf("]") + 1) : h; // IPv6 literal (its port follows the bracket)
  return h.replace(/:\d*$/, "").replace(/\.+$/, ""); // port, trailing dot
}

/** The entries normalised, without empty ones and repeats, in the order given. */
export function normalizeHosts(list: readonly string[]): string[] {
  const out: string[] = [];
  for (const raw of list) {
    const h = normalizeHost(raw);
    if (h && !out.includes(h)) out.push(h);
  }
  return out;
}

/** Whether a normalised entry can match a host: a name (or an IPv4 address), «*.» and a domain, or an IPv6 literal. */
export function isHostPattern(h: string): boolean {
  if (/^\[[0-9a-f:.]+\]$/.test(h)) return true;
  const name = h.startsWith("*.") ? h.slice(2) : h;
  return name.length > 0 && !/[\s*:/?#@[\]\\]/.test(name) && name.split(".").every((label) => label.length > 0);
}
