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

/** An address range written as address/prefix (server: IsAddressRange): an IPv4 address (or its first parts) or an
 * IPv6 address, a slash and the prefix length. The server matches no ranges. */
export function isAddressRange(entry: string): boolean {
  return /^([0-9]{1,3}(\.[0-9]{1,3}){0,3}|\[?[0-9a-f.]*:[0-9a-f:.]*\]?)\/[0-9]{1,3}$/.test(entry.trim().toLowerCase());
}

/** An entry as the server matches it: a pasted URL keeps only its host; an address range stays whole (refused as one). */
export function normalizeHost(raw: string): string {
  let h = raw.trim().toLowerCase();
  if (isAddressRange(h)) return h;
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

/** Why the server would refuse these normalised entries (its HostError, in one text), or null when it takes them all. */
export function hostsError(list: readonly string[]): string | null {
  const bad = list.filter((h) => !isHostPattern(h));
  const ranges = bad.filter(isAddressRange);
  const others = bad.filter((h) => !isAddressRange(h));
  const quoted = (hs: string[]) => hs.map((h) => `«${h}»`).join("، ");
  const texts = [
    others.length ? `${quoted(others)} نام میزبان نیست؛ مانند esb.bank.local یا ‎*.bank.local بنویسید.` : "",
    ranges.length ? `${quoted(ranges)} بازهٔ نشانی است؛ این فهرست بازه نمی‌پذیرد، میزبان‌ها را یکی‌یکی بنویسید.` : "",
  ].filter(Boolean);
  return texts.length ? texts.join(" ") : null;
}
