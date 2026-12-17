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

const derive = (secret: string, purpose: string): Buffer => createHmac("sha256", secret).update(`sinanegar:${purpose}`).digest();

/** the key of the members' sessions: APP_SECRET and nothing else (lib/env.ts says why) */
function key(purpose: string): Buffer {
  const secret = env.appSecret;
  if (!secret) throw new Error("no_secret");
  return derive(secret, purpose);
}

export function sign(data: string, purpose: string): string {
  return b64(createHmac("sha256", key(purpose)).update(data).digest());
}

/**
 * The manager's session is signed with a key made of the admin password and APP_SECRET together: changing either
 * ends every open session, and the panel also opens (to say what is missing) on a site that has no APP_SECRET yet.
 * Only the manager ever holds such a cookie, so it tells nobody anything about the password.
 */
export function signAdmin(data: string): string {
  const password = env.adminPassword;
  if (!password) throw new Error("no_secret");
  return b64(createHmac("sha256", derive(`${password}\u0000${env.appSecret}`, "admin-session")).update(data).digest());
}

/**
 * The key that seals the bot tokens in the settings table. They never leave the server, so the admin password
 * may stand in while there is no APP_SECRET (a bot can be connected on the first day); once the key changes the
 * panel asks for the token again.
 */
function sealKey(): Buffer {
  const secret = env.appSecret || env.adminPassword;
  if (!secret) throw new Error("no_secret");
  return derive(secret, "seal");
}

/** AES-256-GCM; used for the bot tokens kept in the settings table */
export function seal(plain: string): string {
  const iv = randomBytes(12);
  const c = createCipheriv("aes-256-gcm", sealKey(), iv);
  const data = Buffer.concat([c.update(plain, "utf8"), c.final()]);
  return `v1.${b64(iv)}.${b64(c.getAuthTag())}.${b64(data)}`;
}

/** null when the text was sealed with another secret or was tampered with */
export function unseal(sealed: string): string | null {
  try {
    const [v, iv, tag, data] = sealed.split(".");
    if (v !== "v1" || !iv || !tag || !data) return null;
    const d = createDecipheriv("aes-256-gcm", sealKey(), Buffer.from(iv, "base64url"));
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
