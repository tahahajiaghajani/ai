"use server";

import { refresh, updateTag } from "next/cache";
import { redirect } from "next/navigation";
import { adminConfigured, assertAdmin, closeSession, openSession, passwordOk } from "@/lib/admin-auth";
import { deleteRow, saveRow, setFlag } from "@/lib/entities";
import { ADMIN_SIGNIN, blocked, failed } from "@/lib/guard";
import { latinDigits } from "@/lib/i18n";
import { jalaliToIso } from "@/lib/jalali";
import { ENTITIES, fieldsOf, isEntityKey, type Entity } from "@/lib/schema";
import { SPEC_KEYS, type Result } from "@/lib/types";
import type { FormValues, SaveState, SignInState } from "@/components/admin/types";

/**
 * The panel's own actions: the door (signing in and out) and the three managed collections. Every action that
 * touches data begins with `await assertAdmin()`; a session that has run out is answered with a sentence instead
 * of an exception, so the form the manager was filling in keeps what was typed.
 */

const EXPIRED = "نشست مدیریت پایان یافته است. در برگه‌ای دیگر دوباره وارد شوید و سپس همین کار را تکرار کنید.";
const DOWN = "پایگاه‌داده پاسخ نداد. چند لحظۀ دیگر دوباره بیازمایید.";
const BAD = "درخواست نادرست است.";

// ───────── the door ─────────

export async function signIn(_: SignInState, form: FormData): Promise<SignInState> {
  if (!adminConfigured()) return { error: "گذرواژۀ مدیریت هنوز در تنظیمات میزبان گذاشته نشده است." };
  // only wrong passwords are counted: per visitor, and all visitors together (the brake against many addresses)
  if (await blocked(ADMIN_SIGNIN)) return { error: "شمار تلاش‌ها از اندازه گذشت. ده دقیقۀ دیگر دوباره بیازمایید." };
  const password = form.get("password");
  if (typeof password !== "string" || !passwordOk(password)) {
    await failed(ADMIN_SIGNIN);
    return { error: "گذرواژه درست نیست." };
  }
  await openSession();
  redirect("/admin");
}

/** closing a session needs none: a manager whose session has already run out is simply shown the door */
export async function signOut(): Promise<void> {
  await closeSession();
  redirect("/admin/login");
}

// ───────── the three collections (lib/schema.ts → lib/entities.ts) ─────────

/** the posted form as the library expects it: one value per field of the schema, each read the way its control sends it */
function read(e: Entity, form: FormData): { input: Record<string, unknown> } | { error: string; field: string } {
  const text = (k: string) => {
    const v = form.get(k);
    return typeof v === "string" ? v : "";
  };
  const input: Record<string, unknown> = { id: text("id") };
  // the stock the form was opened with (lib/entities.ts keeps the live count when it was not touched)
  if (form.has("stock__was")) input.stock__was = text("stock__was");
  for (const f of fieldsOf(e)) {
    switch (f.type) {
      case "bool":
        input[f.name] = form.get(f.name) === "on";
        break;
      case "images":
        input[f.name] = form.getAll(f.name).filter((v) => typeof v === "string");
        break;
      case "date": {
        // three small boxes of the Jalali calendar; all empty means «no date»
        const [y, m, d] = ["y", "m", "d"].map((p) => latinDigits(text(`${f.name}__${p}`)).trim());
        if (!y && !m && !d) input[f.name] = "";
        else {
          const day = jalaliToIso(Number(y), Number(m), Number(d));
          if (!day) return { error: `«${f.label}» درست نیست: روز، ماه و سال را به تقویم خورشیدی بنویسید.`, field: f.name };
          input[f.name] = day;
        }
        break;
      }
      case "specs":
        input[f.name] = Object.fromEntries(SPEC_KEYS.map((k) => [k, text(`${f.name}.${k}`)]));
        break;
      default:
        input[f.name] = text(f.name);
    }
  }
  return { input };
}

/**
 * What was typed, as the form holds it in the browser. It goes back with a refusal, so a form that was posted as
 * a plain page (before the scripts arrived, or without them) is redrawn with it; pictures and files are left
 * out — the page already has them.
 */
function typedOf(e: Entity, form: FormData): FormValues {
  const text = (k: string) => {
    const v = form.get(k);
    return typeof v === "string" ? v : "";
  };
  const out: FormValues = {};
  for (const f of fieldsOf(e)) {
    if (f.type === "image" || f.type === "images" || f.type === "file") continue;
    if (f.type === "bool") out[f.name] = form.get(f.name) === "on";
    else if (f.type === "date") out[f.name] = [text(`${f.name}__y`), text(`${f.name}__m`), text(`${f.name}__d`)];
    else if (f.type === "specs") out[f.name] = Object.fromEntries(SPEC_KEYS.map((k) => [k, text(`${f.name}.${k}`)]));
    else out[f.name] = text(f.name);
  }
  return out;
}

export async function saveEntity(_: SaveState, form: FormData): Promise<SaveState> {
  const at = Date.now();
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED, at };
  }
  const key = form.get("entity");
  if (typeof key !== "string" || !isEntityKey(key)) return { ok: false, error: BAD, at };
  const e = ENTITIES[key];
  const posted = read(e, form);
  if ("error" in posted) return { ok: false, ...posted, typed: typedOf(e, form), at };

  let res: Awaited<ReturnType<typeof saveRow>>;
  try {
    res = await saveRow(key, posted.input);
  } catch {
    return { ok: false, error: DOWN, typed: typedOf(e, form), at };
  }
  if (!res.ok) return { ...res, typed: typedOf(e, form), at };
  updateTag(e.tag);
  // a new row gets its own address; the notice follows it there
  if (!posted.input.id) redirect(`/admin/${key}/${res.id}?saved=1`);
  refresh();
  return { ok: true, message: "ذخیره شد.", slug: res.slug, at };
}

export async function deleteEntity(key: string, id: string): Promise<Result> {
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED };
  }
  if (!isEntityKey(key)) return { ok: false, error: BAD };
  let res: Result;
  try {
    res = await deleteRow(key, id);
  } catch {
    return { ok: false, error: DOWN };
  }
  if (!res.ok) return res;
  updateTag(ENTITIES[key].tag);
  redirect(`/admin/${key}?deleted=1`);
}

/** the one-click switches of a list (published, featured, pinned) */
export async function setEntityFlag(key: string, id: string, field: string, value: boolean): Promise<Result> {
  try {
    await assertAdmin();
  } catch {
    return { ok: false, error: EXPIRED };
  }
  if (!isEntityKey(key)) return { ok: false, error: BAD };
  let res: Result;
  try {
    res = await setFlag(key, id, field, value === true);
  } catch {
    return { ok: false, error: DOWN };
  }
  if (res.ok) {
    updateTag(ENTITIES[key].tag);
    refresh();
  }
  return res;
}
