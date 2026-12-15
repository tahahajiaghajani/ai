import "server-only";
import { db, iso, type Row } from "@/lib/db";
import { assertAdmin } from "@/lib/admin-auth";
import { randomCode } from "@/lib/crypto";
import { env } from "@/lib/env";
import type { Lang } from "@/lib/i18n";
import { isUuid, mediaByIds, removeMedia, saveFile, type Media } from "@/lib/media";
import { REQUEST_KINDS, REQUEST_STATUSES, type RequestKind, type RequestStatus, type Result } from "@/lib/types";

/** Collaboration requests (editing, translation, …) and the contact page's messages (kind «message»). */
export type Req = {
  id: string;
  code: string;
  kind: RequestKind;
  status: RequestStatus;
  name: string;
  phone: string;
  email: string;
  org: string;
  subject: string;
  message: string;
  link: string;
  file: string | null;
  lang: Lang;
  adminNote: string;
  createdAt: string;
};

export const KIND_LABELS: Record<RequestKind, string> = {
  edit: "ویرایش",
  translate: "ترجمه",
  write: "تألیف و تولید محتوا",
  design: "صفحه‌آرایی و طراحی جلد",
  publish: "چاپ و نشر کتاب",
  digital: "خدمات دیجیتال",
  org: "پروژۀ سازمانی",
  intl: "همکاری بین‌المللی",
  other: "سایر",
  message: "پیام تماس",
};

function toReq(r: Row): Req {
  return {
    id: String(r.id),
    code: String(r.code),
    kind: ((REQUEST_KINDS as readonly string[]).includes(String(r.kind)) ? r.kind : "other") as RequestKind,
    status: r.status as RequestStatus,
    name: String(r.name),
    phone: String(r.phone),
    email: String(r.email),
    org: String(r.org),
    subject: String(r.subject),
    message: String(r.message),
    link: String(r.link),
    file: isUuid(r.file) ? r.file : null,
    lang: r.lang === "en" ? "en" : "fa",
    adminNote: String(r.admin_note),
    createdAt: iso(r.created_at),
  };
}

export type RequestInput = { kind: RequestKind; name: string; phone: string; email: string; org: string; subject: string; message: string; link: string; lang: Lang; file?: { name: string; bytes: Buffer } | null };

export async function submitRequest(input: RequestInput): Promise<Result<{ code: string; request: Req }>> {
  const fa = input.lang === "fa";
  let media: Media | null = null;
  try {
    const d = await db();
    if (input.file) {
      try {
        media = await saveFile("private", input.file.name, input.file.bytes);
      } catch {
        return { ok: false, error: fa ? "این پرونده پذیرفته نیست (PDF، Word، متن یا ZIP تا ۴ مگابایت)." : "This file is not accepted (PDF, Word, text or ZIP, up to 4 MB).", field: "file" };
      }
    }
    for (let attempt = 0; attempt < 6; attempt++) {
      const code = `${input.kind === "message" ? "SM" : "SR"}-${randomCode(6)}`;
      const rows = await d.query(
        `insert into sinanegar_requests (code, kind, name, phone, email, org, subject, message, link, file, lang)
         values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10::uuid, $11) on conflict (code) do nothing returning *`,
        [code, input.kind, input.name, input.phone, input.email, input.org, input.subject, input.message, input.link, media?.id ?? null, input.lang],
      );
      if (rows[0]) return { ok: true, code, request: toReq(rows[0]) };
    }
    throw new Error("no_code");
  } catch (e) {
    if (media) await removeMedia([media.id]).catch(() => {});
    console.error("[sinanegar] request:", e instanceof Error ? e.message : e);
    return { ok: false, error: fa ? "ثبت درخواست انجام نشد. کمی بعد دوباره بیازمایید." : "The request could not be registered. Please try again shortly." };
  }
}

export function requestMessage(r: Req): string {
  const out = [`${r.kind === "message" ? "✉️ پیام تازه" : "🤝 درخواست همکاری"} — ${r.code}`];
  if (r.kind !== "message") out.push(`نوع: ${KIND_LABELS[r.kind]}`);
  out.push(`نام: ${r.name}${r.org ? ` (${r.org})` : ""}`);
  if (r.phone) out.push(`تلفن: ${r.phone}`);
  if (r.email) out.push(`ایمیل: ${r.email}`);
  if (r.subject) out.push(`عنوان: ${r.subject}`);
  out.push("", r.message.slice(0, 1500));
  if (r.link) out.push("", `پیوند: ${r.link}`);
  if (r.file) out.push("📎 پرونده پیوست دارد.");
  out.push("", `${env.siteUrl}/admin/requests/${r.id}`);
  return out.join("\n");
}

// ───────── the panel ─────────

export async function adminRequests(status?: string): Promise<Req[]> {
  await assertAdmin();
  const d = await db();
  const ok = (REQUEST_STATUSES as readonly string[]).includes(status || "");
  const rows = ok
    ? await d.query("select * from sinanegar_requests where status = $1 order by created_at desc limit 500", [status])
    : await d.query("select * from sinanegar_requests order by created_at desc limit 500");
  return rows.map(toReq);
}

export async function adminRequest(id: string): Promise<{ request: Req; file: Media | null } | null> {
  await assertAdmin();
  if (!isUuid(id)) return null;
  const d = await db();
  const rows = await d.query("select * from sinanegar_requests where id = $1", [id]);
  if (!rows[0]) return null;
  const request = toReq(rows[0]);
  if (request.status === "new") {
    await d.query("update sinanegar_requests set status = 'seen', updated_at = now() where id = $1 and status = 'new'", [id]);
    request.status = "seen";
  }
  const file = request.file ? (await mediaByIds([request.file])).get(request.file) ?? null : null;
  return { request, file };
}

export async function updateRequest(id: string, status: string, note: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id) || !(REQUEST_STATUSES as readonly string[]).includes(status)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  await d.query("update sinanegar_requests set status = $1, admin_note = $2, updated_at = now() where id = $3", [status, note.slice(0, 4000), id]);
  return { ok: true, message: "ذخیره شد." };
}

export async function deleteRequest(id: string): Promise<Result> {
  await assertAdmin();
  if (!isUuid(id)) return { ok: false, error: "درخواست نادرست است." };
  const d = await db();
  const rows = await d.query("delete from sinanegar_requests where id = $1 returning file", [id]);
  if (rows[0]?.file) await removeMedia([String(rows[0].file)]);
  return { ok: true, message: "پاک شد." };
}
