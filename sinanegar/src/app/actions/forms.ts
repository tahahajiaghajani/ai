"use server";

import { after } from "next/server";
import { COPY } from "@/content/copy";
import { hasDb } from "@/lib/db";
import { guarded, overLimit } from "@/lib/guard";
import { latinDigits, phone, type Lang } from "@/lib/i18n";
import { MAX_FILE_BYTES } from "@/lib/media";
import { notifyManager } from "@/lib/notify";
import { requestMessage, submitRequest, type RequestInput } from "@/lib/requests";
import { REQUEST_KINDS, type RequestKind } from "@/lib/types";

/**
 * The two public sheets: a request to work together («درخواست همکاری») and a message from the contact page. Both
 * are stored for the panel (lib/requests.ts) and, when a bot is connected, sent on to the manager's messenger
 * after the answer has gone out. A refusal names its field and hands back what was typed, so a plain post (no
 * JavaScript) comes back filled in.
 */

/** what a refused sheet gives back to be typed over (never the attachment: a browser cannot be handed a file) */
export type SheetValues = Partial<Record<"kind" | "name" | "org" | "phone" | "email" | "contact" | "subject" | "message" | "link", string>>;
export type SheetState = { error?: string; field?: string; values?: SheetValues; done?: { code: string } } | null;

const EMAIL = /^[^\s@]{1,64}@[^\s@]{1,190}\.[^\s@]{2,24}$/;
const langOf = (form: FormData): Lang => (form.get("lang") === "en" ? "en" : "fa");
/** one line of typed text: no control characters, no runs of spaces */
const text = (form: FormData, key: string, max: number): string => {
  const v = form.get(key);
  return typeof v === "string" ? v.replace(/[\u0000-\u001f\u007f]/g, " ").replace(/\s+/g, " ").trim().slice(0, max) : "";
};
/** several lines (the message): line breaks are kept */
const lines = (form: FormData, key: string, max: number): string => {
  const v = form.get(key);
  return typeof v === "string" ? v.replace(/\r\n?/g, "\n").replace(/[\u0000-\u0009\u000b-\u001f\u007f]/g, " ").trim().slice(0, max) : "";
};

/** stores the sheet and tells the manager; the answer is the code of the slip, or the library's own refusal */
async function register(input: RequestInput, values: SheetValues): Promise<SheetState> {
  const r = await submitRequest(input);
  if (!r.ok) return { error: r.error, field: r.field, values };
  const request = r.request;
  after(() => notifyManager("request", requestMessage(request)));
  return { done: { code: r.code } };
}

export async function submitRequestAction(_prev: SheetState, form: FormData): Promise<SheetState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const t = c.collaborate;
  const picked = text(form, "kind", 20);
  const kind = ((REQUEST_KINDS as readonly string[]).includes(picked) && picked !== "message" ? picked : "other") as RequestKind;
  const values: SheetValues = {
    kind,
    name: text(form, "name", 80),
    org: text(form, "org", 120),
    phone: text(form, "phone", 30),
    email: text(form, "email", 254),
    subject: text(form, "subject", 200),
    message: lines(form, "message", 6000),
    link: text(form, "link", 500),
  };
  const refuse = (error: string, field?: string): SheetState => ({ error, field, values });
  if (!hasDb()) return refuse(c.common.noDb);
  if (guarded(form)) return refuse(c.account.again);

  const mobile = phone(latinDigits(values.phone ?? ""));
  const email = values.email ?? "";
  if ((values.name ?? "").length < 2) return refuse(t.errName, "name");
  // one way to reach the person is enough, but whatever is typed has to be usable
  if (values.phone && !mobile) return refuse(t.errContact, "phone");
  if (email && !EMAIL.test(email)) return refuse(t.errContact, "email");
  if (!mobile && !email) return refuse(t.errContact, "phone");
  if ((values.message ?? "").length < 10) return refuse(t.errMessage, "message");
  if (values.link && !/^https:\/\/[^\s/]+\.[^\s]+$/i.test(values.link)) return refuse(t.errLink, "link");

  // the attachment: its size here, its kind by its first bytes in the library
  const sent = form.get("file");
  let file: RequestInput["file"] = null;
  if (sent instanceof File && sent.size > 0) {
    if (sent.size > MAX_FILE_BYTES) return refuse(t.errFile, "file");
    file = { name: sent.name, bytes: Buffer.from(await sent.arrayBuffer()) };
  }

  if (await overLimit("request", 5, 3600)) return refuse(c.common.tooManyHour);
  return register({ kind, name: values.name ?? "", phone: mobile, email, org: values.org ?? "", subject: values.subject ?? "", message: values.message ?? "", link: values.link ?? "", lang, file }, values);
}

export async function sendMessageAction(_prev: SheetState, form: FormData): Promise<SheetState> {
  const lang = langOf(form);
  const c = COPY[lang];
  const values: SheetValues = { name: text(form, "name", 80), contact: text(form, "contact", 254), message: lines(form, "message", 4000) };
  const refuse = (error: string, field?: string): SheetState => ({ error, field, values });
  if (!hasDb()) return refuse(c.common.noDb);
  if (guarded(form)) return refuse(c.account.again);

  // one field for the way back: an e-mail when it has an «@», a phone number otherwise
  const way = values.contact ?? "";
  const email = way.includes("@") && EMAIL.test(way) ? way : "";
  const mobile = email ? "" : phone(latinDigits(way));
  if ((values.name ?? "").length < 2) return refuse(c.collaborate.errName, "name");
  if (!email && !mobile) return refuse(c.collaborate.errContact, "contact");
  if ((values.message ?? "").length < 5) return refuse(c.collaborate.errMessage, "message");

  if (await overLimit("message", 5, 3600)) return refuse(c.common.tooManyHour);
  return register({ kind: "message", name: values.name ?? "", phone: mobile, email, org: "", subject: "", message: values.message ?? "", link: "", lang }, values);
}
