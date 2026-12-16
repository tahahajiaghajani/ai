import { beforeAll, beforeEach, describe, expect, it } from "vitest";
import { db } from "@/lib/db";
import { guarded, looksAutomated, overLimit } from "@/lib/guard";
import { allow } from "@/lib/rate-limit";
import { clientIp, sameOrigin } from "@/lib/request";
import { freshDb } from "./helpers/db";

const heads = (): Headers => (globalThis as unknown as { __headers: Headers }).__headers;

function from(ip: string) {
  heads().set("x-vercel-forwarded-for", ip);
}

beforeAll(async () => {
  await freshDb();
});

beforeEach(() => {
  for (const k of [...heads().keys()]) heads().delete(k);
  delete process.env.TRUSTED_PROXY_HEADER;
});

describe("the quiet defences of a public form", () => {
  it("takes a filled trap or a form sent at once for a machine", () => {
    expect(looksAutomated("", 4000)).toBe(false);
    expect(looksAutomated(null, "2500")).toBe(false);
    expect(looksAutomated("https://spam.example", 4000)).toBe(true);
    expect(looksAutomated("", 300)).toBe(true);
    expect(looksAutomated("", "soon")).toBe(true);
    expect(looksAutomated("", undefined)).toBe(true);

    const form = new FormData();
    form.set("website", "");
    form.set("elapsed", "5200");
    expect(guarded(form)).toBe(false);
    form.set("website", "x");
    expect(guarded(form)).toBe(true);
    form.set("website", "");
    form.set("elapsed", "200");
    expect(guarded(form)).toBe(true);
  });

  it("lets a form sent without JavaScript through on the hidden field alone", () => {
    // no script ran, so nothing measured the time: the form is a plain post and must still be accepted
    const plain = new FormData();
    plain.set("website", "");
    expect(guarded(plain)).toBe(false);
    expect(guarded(new FormData())).toBe(false);
    plain.set("website", "https://spam.example");
    expect(guarded(plain)).toBe(true);

    // a page drawn per request says when it drew the form; that moment then stands in for the measure
    const stamped = new FormData();
    stamped.set("shown", String(Date.now() - 200));
    expect(guarded(stamped)).toBe(true);
    stamped.set("shown", String(Date.now() - 6000));
    expect(guarded(stamped)).toBe(false);
    stamped.set("shown", String(Date.now() + 60_000));
    expect(guarded(stamped)).toBe(true);
    stamped.set("shown", "soon");
    expect(guarded(stamped)).toBe(false);
  });

  it("believes only the address the platform itself wrote", async () => {
    heads().set("x-forwarded-for", "203.0.113.9");
    heads().set("x-real-ip", "203.0.113.10");
    expect(await clientIp()).toBe("unknown");
    process.env.TRUSTED_PROXY_HEADER = "X-Real-IP";
    expect(await clientIp()).toBe("203.0.113.10");
    from("198.51.100.7, 10.0.0.1");
    expect(await clientIp()).toBe("198.51.100.7");
  });

  it("counts the tries of one visitor and of one subject apart", async () => {
    from("198.51.100.20");
    expect(await overLimit("test-join", 2, 600)).toBe(false);
    expect(await overLimit("test-join", 2, 600)).toBe(false);
    expect(await overLimit("test-join", 2, 600)).toBe(true);
    // another visitor, and another form, are not touched by it
    from("198.51.100.21");
    expect(await overLimit("test-join", 2, 600)).toBe(false);
    from("198.51.100.20");
    expect(await overLimit("test-order", 2, 600)).toBe(false);

    // one phone number tried from many addresses is stopped as well
    for (const ip of ["198.51.100.31", "198.51.100.32"]) {
      from(ip);
      expect(await overLimit("test-signin", 2, 600, "09120000009")).toBe(false);
    }
    from("198.51.100.33");
    expect(await overLimit("test-signin", 2, 600, "09120000009")).toBe(true);
    expect(await overLimit("test-signin", 2, 600, "09120000008")).toBe(false);
  });

  it("opens the window again when its time has passed, and stores no address", async () => {
    expect(await allow("test-window", "someone", 1, 600)).toBe(true);
    expect(await allow("test-window", "someone", 1, 600)).toBe(false);
    const d = await db();
    await d.query("update sinanegar_rate set start = now() - interval '11 minutes'");
    expect(await allow("test-window", "someone", 1, 600)).toBe(true);
    expect(await allow("test-window", "someone", 1, 600)).toBe(false);

    const rows = await d.query<{ key: string }>("select key from sinanegar_rate");
    expect(rows.length).toBeGreaterThan(3);
    expect(rows.every((r) => /^[0-9a-f]{40}$/.test(r.key))).toBe(true);
  });

  it("lets a route change something only when it is asked from the site itself", async () => {
    const req = (h: Record<string, string>) => new Request("https://sinanegar.example/api/x", { method: "POST", headers: h });
    expect(await sameOrigin(req({ origin: "https://sinanegar.example", host: "sinanegar.example" }))).toBe(true);
    expect(await sameOrigin(req({ origin: "https://evil.example", host: "sinanegar.example" }))).toBe(false);
    expect(await sameOrigin(req({ origin: "https://sinanegar.example", host: "internal:3000", "x-forwarded-host": "sinanegar.example" }))).toBe(true);
    expect(await sameOrigin(req({ origin: "null", host: "sinanegar.example" }))).toBe(false);
    expect(await sameOrigin(req({ host: "sinanegar.example", "sec-fetch-site": "same-origin" }))).toBe(true);
    expect(await sameOrigin(req({ host: "sinanegar.example", "sec-fetch-site": "cross-site" }))).toBe(false);
    expect(await sameOrigin(req({ host: "sinanegar.example" }))).toBe(false);
  });
});
