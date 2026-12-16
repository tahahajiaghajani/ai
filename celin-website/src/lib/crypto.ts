import "server-only";
import { createCipheriv, createDecipheriv, createHash, createHmac, randomBytes, timingSafeEqual } from "node:crypto";
import { env } from "@/lib/env";

function derive(purpose: string, secret: string): Buffer {
  return createHash("sha256").update(`celin:${purpose}:${secret}`).digest();
}

/** Encryption and signing always use the current secret. */
function key(purpose: string): Buffer {
  const secret = env.appSecret;
  if (!secret) throw new Error("APP_SECRET is not set");
  return derive(purpose, secret);
}

/**
 * Every secret a stored value may have been encrypted with: the current one, APP_SECRET_PREVIOUS
 * (after a rotation) and the service-role key (the fallback before APP_SECRET was set).
 */
function decryptionKeys(): Buffer[] {
  return [...new Set([env.appSecret, env.appSecretPrevious, env.supabaseKey].filter(Boolean))].map((s) => derive("enc", s));
}

export function hasSecret(): boolean {
  return Boolean(env.appSecret);
}

/** AES-256-GCM → "v1.iv.tag.ciphertext" (base64url parts). */
export function encrypt(plain: string): string {
  const iv = randomBytes(12);
  const c = createCipheriv("aes-256-gcm", key("enc"), iv);
  const ct = Buffer.concat([c.update(plain, "utf8"), c.final()]);
  return ["v1", iv.toString("base64url"), c.getAuthTag().toString("base64url"), ct.toString("base64url")].join(".");
}

/** Tries each known secret; GCM authenticates, so a wrong key fails instead of returning garbage. */
export function decrypt(box: string | null | undefined): string {
  if (!box) return "";
  const [v, iv, tag, ct] = box.split(".");
  if (v !== "v1" || !iv || !tag || !ct) return "";
  for (const k of decryptionKeys()) {
    try {
      const d = createDecipheriv("aes-256-gcm", k, Buffer.from(iv, "base64url"));
      d.setAuthTag(Buffer.from(tag, "base64url"));
      return Buffer.concat([d.update(Buffer.from(ct, "base64url")), d.final()]).toString("utf8");
    } catch {
      // next secret
    }
  }
  return "";
}

export function sign(payload: string): string {
  return createHmac("sha256", key("sig")).update(payload).digest("base64url");
}

/**
 * HMACs of a payload under every known secret (current first). Used for values that are looked up by their
 * hash, such as membership and Pro codes, so they keep working after APP_SECRET is rotated (APP_SECRET_PREVIOUS).
 */
export function signAll(payload: string): string[] {
  const secrets = [...new Set([env.appSecret, env.appSecretPrevious, env.supabaseKey].filter(Boolean))];
  return secrets.map((s) => createHmac("sha256", derive("sig", s)).update(payload).digest("base64url"));
}

export function safeEqual(a: string, b: string): boolean {
  const x = createHash("sha256").update(a).digest();
  const y = createHash("sha256").update(b).digest();
  return timingSafeEqual(x, y);
}

export function sha256(s: string): string {
  return createHash("sha256").update(s).digest("hex");
}

export function randomToken(bytes = 18): string {
  return randomBytes(bytes).toString("base64url");
}

/**
 * Anonymous, stable visitor fingerprint for rate limits and logs (no raw IPs are stored), per address as ipBucket
 * counts it: an IPv6 address by its /64, so one host cannot get fresh limits by changing its address within it.
 */
export function hashIp(ip: string): string {
  return createHash("sha256").update(`ip:${env.appSecret}:${ipBucket(ip)}`).digest("hex").slice(0, 24);
}

/**
 * What one address is for the rate limits: an IPv6 address stands for its /64 prefix ("2001:db8:1:2::/64" — one
 * home or host gets a whole /64), an IPv4-mapped IPv6 address ("::ffff:198.51.100.7") for its IPv4 address, an IPv4
 * address with a port (a proxy that writes "198.51.100.7:5555") for the address alone, and anything else — an IPv4
 * address, or text that is not an address — as it is.
 */
export function ipBucket(ip: string): string {
  let a = ip.trim().toLowerCase();
  const v4port = /^(\d{1,3}(?:\.\d{1,3}){3}):\d{1,5}$/.exec(a);
  if (v4port) return v4port[1];
  const bracketed = /^\[([^\]]+)\](?::\d+)?$/.exec(a);
  if (bracketed) a = bracketed[1];
  a = a.replace(/%.*$/, "");
  const groups = a.includes(":") ? ipv6Groups(a) : null;
  if (!groups) return ip;
  if (groups.slice(0, 5).every((g) => g === 0) && groups[5] === 0xffff) return [groups[6] >> 8, groups[6] & 255, groups[7] >> 8, groups[7] & 255].join(".");
  return `${groups.slice(0, 4).map((g) => g.toString(16)).join(":")}::/64`;
}

/** The eight 16-bit groups of an IPv6 address ("::" and a trailing dotted IPv4 part allowed), or null. */
function ipv6Groups(a: string): number[] | null {
  const halves = a.split("::");
  if (halves.length > 2) return null;
  const part = (s: string): number[] | null => {
    if (!s) return [];
    const out: number[] = [];
    const items = s.split(":");
    for (let i = 0; i < items.length; i++) {
      const x = items[i];
      if (i === items.length - 1 && x.includes(".")) {
        const v4 = x.split(".");
        if (v4.length !== 4 || v4.some((o) => !/^\d{1,3}$/.test(o) || Number(o) > 255)) return null;
        const [p, q, r, t] = v4.map(Number);
        out.push((p << 8) | q, (r << 8) | t);
      } else if (/^[0-9a-f]{1,4}$/.test(x)) out.push(parseInt(x, 16));
      else return null;
    }
    return out;
  };
  const head = part(halves[0]);
  const tail = halves.length === 2 ? part(halves[1]) : [];
  if (!head || !tail) return null;
  if (halves.length === 1) return head.length === 8 ? head : null;
  const fill = 8 - head.length - tail.length;
  return fill >= 1 ? [...head, ...Array(fill).fill(0), ...tail] : null;
}
