import { afterEach, beforeAll, describe, expect, it } from "vitest";
import { adminEpoch, checkToken, closeSession, isAdmin, makeToken } from "@/lib/admin-auth";
import { sign } from "@/lib/crypto";
import { db } from "@/lib/db";
import { env } from "@/lib/env";
import { phone } from "@/lib/i18n";
import { adminMembers, closeMemberSession, currentMember, joinMember, loginKey, membersEnabled, signInMember } from "@/lib/members";
import { asAdmin, asVisitor, freshDb, jar } from "./helpers/db";

const SECRET = process.env.APP_SECRET!;
const PASSWORD = process.env.ADMIN_PASSWORD!;

beforeAll(async () => {
  await freshDb();
});

afterEach(() => {
  process.env.APP_SECRET = SECRET;
  process.env.ADMIN_PASSWORD = PASSWORD;
});

describe("the keys", () => {
  it("never signs members with the admin password, and takes a short APP_SECRET for none", () => {
    delete process.env.APP_SECRET;
    expect(env.appSecret).toBe("");
    expect(membersEnabled()).toBe(false);
    expect(() => sign("x", "member-session")).toThrow();
    process.env.APP_SECRET = "short-secret";
    expect(env.appSecret).toBe("");
    expect(env.appSecretShort).toBe(true);
    expect(membersEnabled()).toBe(false);
  });

  it("ends every panel session when the admin password or APP_SECRET changes", () => {
    const t = makeToken();
    expect(checkToken(t)).toBe(true);
    process.env.ADMIN_PASSWORD = `${PASSWORD}-new`;
    expect(checkToken(t)).toBe(false);
    process.env.ADMIN_PASSWORD = PASSWORD;
    process.env.APP_SECRET = `${SECRET}-new`;
    expect(checkToken(t)).toBe(false);
    process.env.APP_SECRET = SECRET;
    expect(checkToken(t)).toBe(true);
    // an expired or tampered one is refused
    expect(checkToken(makeToken(0, Date.now() - 8 * 24 * 3600 * 1000))).toBe(false);
    expect(checkToken(t.replace(/^(\d+)\.0\./, "$1.1."), 1)).toBe(false);
  });

  it("opens the panel with no APP_SECRET, so the system page can say what is missing", () => {
    delete process.env.APP_SECRET;
    expect(checkToken(makeToken())).toBe(true);
  });
});

describe("signing out", () => {
  it("ends a copied panel cookie too", async () => {
    asAdmin();
    const copy = jar().get("sn_admin")!;
    expect(await isAdmin()).toBe(true);
    const before = await adminEpoch();
    await closeSession();
    expect(await adminEpoch()).toBe(before + 1);
    jar().set("sn_admin", copy);
    expect(await isAdmin()).toBe(false);
    // a new sign-in carries the new epoch
    jar().set("sn_admin", makeToken(await adminEpoch()));
    expect(await isAdmin()).toBe(true);
    // a stranger's broken cookie does not raise it
    jar().set("sn_admin", "1.2.3.4");
    await closeSession();
    expect(await adminEpoch()).toBe(before + 1);
    // the other tests sign in with the epoch of a fresh site
    await (await db()).query("delete from sinanegar_settings where key = 'admin-epoch'");
  });

  it("ends a copied member cookie too", async () => {
    asVisitor();
    const r = await joinMember({ name: "عضو آزمون", phone: "09129990101", email: "", password: "ketab-1404-zz", lang: "fa" });
    expect(r.ok).toBe(true);
    const copy = jar().get("sn_member")!;
    expect((await currentMember())?.phone).toBe("09129990101");
    await closeMemberSession();
    jar().set("sn_member", copy);
    // currentMember is cached per request in React; outside it, every call asks again
    expect(await currentMember()).toBeNull();
    const again = await signInMember("09129990101", "ketab-1404-zz", "fa");
    expect(again.ok).toBe(true);
  });
});

describe("one account, however it is typed", () => {
  it("reads the number written with +98 before the zero, or with direction marks, as the same number", () => {
    expect(phone("+98 0912 123 4567")).toBe("09121234567");
    expect(phone("+98(0)912 123 4567")).toBe("09121234567");
    expect(phone("0098 0912 123 4567")).toBe("09121234567");
    expect(phone("\u200f09121234567")).toBe("09121234567");
    expect(phone("\u202a+98 912 123 4567\u202c")).toBe("09121234567");
    expect(phone("+44 20 7946 0958")).toBe("+442079460958");
  });

  it("refuses a second member for the same mobile written another way", async () => {
    asVisitor();
    const r = await joinMember({ name: "دوباره", phone: "+98 0912 999 0101", email: "", password: "ketab-1404-zz", lang: "fa" });
    expect(r.ok).toBe(false);
  });

  it("gives the sign-in limiter the very subject the sign-in looks up", () => {
    const spellings = ["09129990101", "0912\u00019990101", "+98 912 999 0101", "۰۹۱۲۹۹۹۰۱۰۱", "0912\t999\u007f0101", "+98 0912 999 0101"];
    const subjects = new Set(spellings.map((s) => JSON.stringify(loginKey(s))));
    expect([...subjects]).toEqual([JSON.stringify({ phone: "09129990101" })]);
    expect(loginKey(" Reader@Example.COM ")).toEqual({ email: "reader@example.com" });
  });

  it("finds members by part of a number typed in Persian digits", async () => {
    asAdmin();
    expect((await adminMembers("0912999")).length).toBeGreaterThan(0);
    expect((await adminMembers("۰۹۱۲۹۹۹")).map((m) => m.phone)).toEqual((await adminMembers("0912999")).map((m) => m.phone));
    expect((await adminMembers("۰۱۰۱")).some((m) => m.phone === "09129990101")).toBe(true);
  });
});
