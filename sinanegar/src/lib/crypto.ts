import "server-only";
import { createCipheriv, createDecipheriv, createHash, createHmac, randomBytes, timingSafeEqual } from "node:crypto";
import { env } from "@/lib/env";

const b64 = (b: Buffer) => b.toString("base64url");

export function sha256(s: string): string {
  return createHash("sha256").update(s).digest("hex");
}

/** constant-time comparison of two strings of any length */
export function safeEqual(a: string, b: string): boolean {
  return timingSafeEqual(createHash("sha256").update(a).digest(), createHash("sha256").update(b).digest());
}

function key(purpose: string): Buffer {
  const secret = env.appSecret;
  if (!secret) throw new Error("no_secret");
  return createHmac("sha256", secret).update(`sinanegar:${purpose}`).digest();
}

export function sign(data: string, purpose: string): string {
  return b64(createHmac("sha256", key(purpose)).update(data).digest());
}

/** AES-256-GCM; used for the bot tokens kept in the settings table */
export function seal(plain: string): string {
  const iv = randomBytes(12);
  const c = createCipheriv("aes-256-gcm", key("seal"), iv);
  const data = Buffer.concat([c.update(plain, "utf8"), c.final()]);
  return `v1.${b64(iv)}.${b64(c.getAuthTag())}.${b64(data)}`;
}

/** null when the text was sealed with another secret or was tampered with */
export function unseal(sealed: string): string | null {
  try {
    const [v, iv, tag, data] = sealed.split(".");
    if (v !== "v1" || !iv || !tag || !data) return null;
    const d = createDecipheriv("aes-256-gcm", key("seal"), Buffer.from(iv, "base64url"));
    d.setAuthTag(Buffer.from(tag, "base64url"));
    return Buffer.concat([d.update(Buffer.from(data, "base64url")), d.final()]).toString("utf8");
  } catch {
    return null;
  }
}

export function randomCode(len: number, alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ"): string {
  const bytes = randomBytes(len);
  let out = "";
  for (let i = 0; i < len; i++) out += alphabet[bytes[i] % alphabet.length];
  return out;
}
