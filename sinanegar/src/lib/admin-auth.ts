import "server-only";
import { cookies } from "next/headers";
import { redirect } from "next/navigation";
import { randomBytes } from "node:crypto";
import { env } from "@/lib/env";
import { safeEqual, signAdmin } from "@/lib/crypto";
import { db, hasDb } from "@/lib/db";

/**
 * One manager, one password (`ADMIN_PASSWORD`). A successful sign-in sets a signed cookie that expires after a
 * week. The cookie is signed with the password and APP_SECRET together (lib/crypto.ts `signAdmin`), so changing
 * either ends every open session; it also carries the panel's «epoch» (a settings row), which signing out raises,
 * so a copied cookie dies with the sign-out too. The panel is closed while no password of at least ten characters
 * is configured.
 */
const COOKIE = "sn_admin";
const WEEK = 7 * 24 * 3600;

export function adminConfigured(): boolean {
  return env.adminPassword.length >= 10;
}

export function passwordOk(input: string): boolean {
  return adminConfigured() && input.length > 0 && safeEqual(input, env.adminPassword);
}

export function makeToken(epoch = 0, now = Date.now()): string {
  const body = `${Math.floor(now / 1000) + WEEK}.${epoch}.${randomBytes(9).toString("base64url")}`;
  return `${body}.${signAdmin(body)}`;
}

export function checkToken(token: string, epoch = 0, now = Date.now()): boolean {
  const parts = token.split(".");
  if (parts.length !== 4 || !adminConfigured()) return false;
  const [exp, ep] = parts;
  if (!/^\d{9,12}$/.test(exp) || Number(exp) * 1000 < now || ep !== String(epoch)) return false;
  try {
    return safeEqual(parts[3], signAdmin(parts.slice(0, 3).join(".")));
  } catch {
    return false;
  }
}

const EPOCH = "admin-epoch";

/** the panel's session epoch: 0 until the first sign-out (and on a site without a database) */
export async function adminEpoch(): Promise<number> {
  if (!hasDb()) return 0;
  const d = await db();
  const rows = await d.query<{ value: unknown }>("select value from sinanegar_settings where key = $1", [EPOCH]);
  const n = Number(rows[0]?.value);
  return Number.isSafeInteger(n) && n >= 0 ? n : 0;
}

async function raiseEpoch(): Promise<void> {
  if (!hasDb()) return;
  const d = await db();
  await d.query(
    `insert into sinanegar_settings (key, value, updated_at) values ($1, '1'::jsonb, now())
     on conflict (key) do update set value = to_jsonb(coalesce((sinanegar_settings.value #>> '{}')::bigint, 0) + 1), updated_at = now()`,
    [EPOCH],
  );
}

export async function openSession() {
  (await cookies()).set(COOKIE, makeToken(await adminEpoch()), {
    httpOnly: true,
    secure: process.env.NODE_ENV === "production",
    sameSite: "lax",
    path: "/",
    maxAge: WEEK,
  });
}

/** signing out ends every panel session, a copied cookie included (the manager signs in again on other devices) */
export async function closeSession() {
  const jar = await cookies();
  const c = jar.get(COOKIE)?.value;
  jar.delete(COOKIE);
  if (c && checkToken(c, await adminEpoch().catch(() => -1))) await raiseEpoch().catch(() => undefined);
}

export async function isAdmin(): Promise<boolean> {
  const c = (await cookies()).get(COOKIE)?.value;
  if (!c || !adminConfigured()) return false;
  try {
    return checkToken(c, await adminEpoch());
  } catch {
    return false;
  }
}

/** every panel page starts with this */
export async function requireAdminPage() {
  if (!(await isAdmin())) redirect("/admin/login");
}

/** every admin data function and route starts with this */
export async function assertAdmin() {
  if (!(await isAdmin())) throw new Error("unauthorized");
}
