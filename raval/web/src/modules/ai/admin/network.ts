/** Names that never resolve on the internet (single-label names count too); ".bank" is a public TLD. */
const INTRANET_SUFFIXES = [".local", ".lan", ".internal", ".intranet", ".corp", ".home.arpa", ".localhost"];

function privateIPv4(a: number, b: number): boolean {
  return a === 10 || a === 127 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 169 && b === 254) || (a === 100 && b >= 64 && b <= 127);
}

/** The eight 16-bit groups of an IPv6 address as the URL parser writes it (no zone, IPv4 tail already in hex). */
function hextets(ip: string): number[] | null {
  const [head, tail] = ip.includes("::") ? ip.split("::") : [ip, null];
  const left = head ? head.split(":") : [];
  const right = tail ? tail.split(":") : [];
  const fill = tail === null ? 0 : 8 - left.length - right.length;
  if (fill < 0) return null;
  const parts = [...left, ...Array<string>(fill).fill("0"), ...right].map((h) => parseInt(h, 16));
  return parts.length === 8 && parts.every((n) => Number.isInteger(n) && n >= 0 && n <= 0xffff) ? parts : null;
}

function privateIPv6(ip: string): boolean {
  const h = hextets(ip);
  if (!h) return false;
  if (h.slice(0, 7).every((n) => n === 0) && h[7] === 1) return true; // ::1
  if (h.slice(0, 5).every((n) => n === 0) && h[5] === 0xffff) return privateIPv4(h[6] >> 8, h[6] & 0xff); // ::ffff:a.b.c.d
  return (h[0] & 0xffc0) === 0xfe80 || (h[0] & 0xffc0) === 0xfec0 || (h[0] & 0xfe00) === 0xfc00; // link-local, site-local, unique local
}

/**
 * Does a provider's address look like it is outside the bank's network? Private, loopback, link-local and
 * shared-space addresses, single-label names and intranet suffixes are inside. Mirrors the server's
 * ProviderStore.LooksExternal, which refuses to store such an address as internal unless the administrator confirms it.
 */
export function looksExternal(baseUrl: string | null | undefined): boolean {
  let url: URL;
  try {
    url = new URL((baseUrl ?? "").trim());
  } catch {
    return false;
  }
  const host = url.hostname.toLowerCase().replace(/\.$/, "");
  if (host.startsWith("[") && host.endsWith("]")) return !privateIPv6(host.slice(1, -1));
  const v4 = /^(\d+)\.(\d+)\.(\d+)\.(\d+)$/.exec(host);
  if (v4) return !privateIPv4(Number(v4[1]), Number(v4[2]));
  if (host === "localhost" || !host.includes(".")) return false;
  return !INTRANET_SUFFIXES.some((s) => host.endsWith(s));
}
