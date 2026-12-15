import "server-only";
import { cookies } from "next/headers";
import { redirect } from "next/navigation";
import { randomBytes } from "node:crypto";
import { env } from "@/lib/env";
import { safeEqual, sign } from "@/lib/crypto";

/**
 * One manager, one password (`ADMIN_PASSWORD`). A successful sign-in sets a signed cookie that expires after a
 * week; changing the password (or APP_SECRET) ends every open session. The panel is closed while no password
 * of at least ten characters is configured.
 */
const COOKIE = "sn_admin";
const WEEK = 7 * 24 * 3600;

export function adminConfigured(): boolean {
  return env.adminPassword.length >= 10;
}

export function passwordOk(input: string): boolean {
  return adminConfigured() && input.length > 0 && safeEqual(input, env.adminPassword);
}

export function makeToken(now = Date.now()): string {
  const body = `${Math.floor(now / 1000) + WEEK}.${randomBytes(9).toString("base64url")}`;
  return `${body}.${sign(body, "admin-session")}`;
}

export function checkToken(token: string, now = Date.now()): boolean {
  const i = token.lastIndexOf(".");
  if (i < 0 || !adminConfigured()) return false;
  const body = token.slice(0, i);
  const exp = Number(body.split(".")[0]);
  if (!Number.isFinite(exp) || exp * 1000 < now) return false;
  try {
    return safeEqual(token.slice(i + 1), sign(body, "admin-session"));
  } catch {
    return false;
  }
}

export async function openSession() {
  (await cookies()).set(COOKIE, makeToken(), {
    httpOnly: true,
    secure: process.env.NODE_ENV === "production",
    sameSite: "lax",
    path: "/",
    maxAge: WEEK,
  });
}

export async function closeSession() {
  (await cookies()).delete(COOKIE);
}

export async function isAdmin(): Promise<boolean> {
  const c = (await cookies()).get(COOKIE)?.value;
  return !!c && checkToken(c);
}

/** every panel page starts with this */
export async function requireAdminPage() {
  if (!(await isAdmin())) redirect("/admin/login");
}

/** every admin data function and route starts with this */
export async function assertAdmin() {
  if (!(await isAdmin())) throw new Error("unauthorized");
}
