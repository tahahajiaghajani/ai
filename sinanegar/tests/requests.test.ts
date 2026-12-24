import { beforeAll, describe, expect, it } from "vitest";
import { db } from "@/lib/db";
import { adminRequest, adminRequests, deleteRequest, requestMessage, submitRequest, updateRequest } from "@/lib/requests";
import { storage } from "@/lib/storage";
import { asAdmin, asVisitor, freshDb } from "./helpers/db";

const base = { name: "پژوهشگر نمونه", phone: "09123334455", email: "writer@example.org", org: "", subject: "", message: "", link: "", lang: "fa" as const };

beforeAll(async () => {
  await freshDb();
});

describe("collaboration requests and messages", () => {
  it("registers a request with a code of its own and a message with another", async () => {
    asVisitor();
    const r = await submitRequest({ ...base, kind: "translate", org: "دانشگاه نمونه", subject: "ترجمۀ یک رساله", message: "متنی دویست‌صفحه‌ای از انگلیسی به فارسی.", link: "https://example.org/sample" });
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.code).toMatch(/^SR-[2-9A-HJ-NP-Z]{6}$/);
    expect(r.request).toMatchObject({ kind: "translate", status: "new", file: null, lang: "fa" });

    const m = await submitRequest({ ...base, kind: "message", lang: "en", phone: "", message: "Do you ship abroad?" });
    expect(m.ok && m.code).toMatch(/^SM-/);
    expect(m.ok && m.request.lang).toBe("en");
  });

  it("keeps an attached manuscript private and refuses what is not a document", async () => {
    asVisitor();
    const bad = await submitRequest({ ...base, kind: "edit", message: "پیوست دارد", file: { name: "run.exe", bytes: Buffer.from("MZ") } });
    expect(bad).toMatchObject({ ok: false, field: "file" });
    const fake = await submitRequest({ ...base, kind: "edit", message: "پیوست دارد", file: { name: "book.pdf", bytes: Buffer.from("<html>") } });
    expect(fake).toMatchObject({ ok: false, field: "file" });
    const en = await submitRequest({ ...base, kind: "edit", lang: "en", message: "attached", file: { name: "big.txt", bytes: Buffer.alloc(4_000_001, 65) } });
    expect(!en.ok && en.error).toContain("not accepted");
    const d = await db();
    expect(await d.query("select 1 from sinanegar_requests where kind = 'edit'")).toHaveLength(0);

    const ok = await submitRequest({ ...base, kind: "edit", message: "دست‌نوشته پیوست است.", file: { name: "دست‌نوشته.docx", bytes: Buffer.from("PK\x03\x04 manuscript", "latin1") } });
    expect(ok.ok).toBe(true);
    if (!ok.ok) return;
    const fileId = ok.request.file!;
    expect(fileId).toBeTruthy();

    await expect(adminRequest(ok.request.id)).rejects.toThrow("unauthorized");
    asAdmin();
    const seen = await adminRequest(ok.request.id);
    expect(seen?.file).toMatchObject({ id: fileId, kind: "private", name: "file.docx", size: 15 });
    expect((await storage.get(`p/${fileId}/file.docx`))?.bytes.toString("latin1")).toBe("PK\x03\x04 manuscript");

    expect((await deleteRequest(ok.request.id)).ok).toBe(true);
    expect(await adminRequest(ok.request.id)).toBeNull();
    expect(await storage.get(`p/${fileId}/file.docx`)).toBeNull();
  });

  it("marks a request as seen when the manager opens it, and keeps the answer's state and note", async () => {
    asVisitor();
    const r = await submitRequest({ ...base, kind: "publish", subject: "چاپ مجموعه‌شعر", message: "می‌خواهم دفتر شعرم را چاپ کنم." });
    if (!r.ok) throw new Error(r.error);
    await expect(adminRequests()).rejects.toThrow("unauthorized");
    await expect(updateRequest(r.request.id, "closed", "")).rejects.toThrow("unauthorized");
    await expect(deleteRequest(r.request.id)).rejects.toThrow("unauthorized");

    asAdmin();
    expect((await adminRequests("new")).some((x) => x.id === r.request.id)).toBe(true);
    expect((await adminRequest(r.request.id))?.request.status).toBe("seen");
    expect((await adminRequests("new")).some((x) => x.id === r.request.id)).toBe(false);

    expect((await updateRequest(r.request.id, "answered", "تلفنی پاسخ داده شد")).ok).toBe(true);
    const after = await adminRequest(r.request.id);
    expect(after?.request).toMatchObject({ status: "answered", adminNote: "تلفنی پاسخ داده شد" });
    expect((await updateRequest(r.request.id, "lost", "")).ok).toBe(false);
    expect(await adminRequest("not-an-id")).toBeNull();
  });

  it("writes the message that goes to the manager's messenger", async () => {
    asVisitor();
    const r = await submitRequest({ ...base, kind: "org", org: "بنیاد نمونه", subject: "سالنامه", message: "تولید سالنامۀ سازمانی", link: "https://example.org/brief" });
    if (!r.ok) throw new Error(r.error);
    const text = requestMessage(r.request);
    expect(text.startsWith(`🤝 درخواست همکاری — ${r.code}`)).toBe(true);
    expect(text).toContain("نوع: پروژۀ سازمانی");
    expect(text).toContain("نام: پژوهشگر نمونه (بنیاد نمونه)");
    expect(text).toContain("عنوان: سالنامه");
    expect(text).toContain("پیوند: https://example.org/brief");
    expect(text.trim().endsWith(`/admin/requests/${r.request.id}`)).toBe(true);

    const m = await submitRequest({ ...base, kind: "message", phone: "", email: "", message: "سلام" });
    if (!m.ok) throw new Error(m.error);
    const note = requestMessage(m.request);
    expect(note.startsWith("✉️ پیام تازه")).toBe(true);
    expect(note).not.toContain("نوع:");
    expect(note).not.toContain("تلفن:");
    expect(note).not.toContain("ایمیل:");
  });
});
