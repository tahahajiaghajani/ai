// The allow-list of hosts the server may call (process settings «connectorAllowedHosts»): the process connectors and the
// automation webhooks compare a URL's host, in lower case, with each entry exactly or as «*.domain» (server:
// ProcessSettingsRules.Allows, for both). An entry with a scheme, a path or a port would never match.

/** An IPv6 address, in brackets or not (the server: IPAddress.TryParse); a zone («%eth0») is not one. */
function isIpv6(h: string): boolean {
  const inner = h.length > 2 && h.startsWith("[") && h.endsWith("]") ? h.slice(1, -1) : h;
  if (!inner.includes(":") || !/^[0-9a-f:.]+$/i.test(inner)) return false;
  try {
    new URL(`http://[${inner}]/`); // the URL parser refuses what is no IPv6 address («1:2:3»)
    return true;
  } catch {
    return false;
  }
}

/** An entry as the server matches it: a pasted URL keeps only its host. */
export function normalizeHost(raw: string): string {
  let h = raw.trim().toLowerCase();
  h = h.replace(/^[a-z][a-z0-9+.-]*:\/\//, ""); // scheme
  h = h.split(/[/?#]/)[0]; // path, query, fragment
  h = h.replace(/^[^@]*@/, ""); // user name and password
  if (h.startsWith("[")) return h.includes("]") ? h.slice(0, h.indexOf("]") + 1) : h; // IPv6 literal (its port follows the bracket)
  if (isIpv6(h)) return `[${h}]`; // an IPv6 address without brackets: no port to cut, written as in a URL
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

/** Whether a normalised entry can match a host: a name (or an IPv4 address), «*.» and a domain, or an IPv6 address. */
export function isHostPattern(h: string): boolean {
  if (h.startsWith("[") || (h.match(/:/g) ?? []).length >= 2) return isIpv6(h);
  const name = h.startsWith("*.") ? h.slice(2) : h;
  return name.length > 0 && !/[\s*:/?#@[\]\\]/.test(name) && name.split(".").every((label) => label.length > 0);
}
