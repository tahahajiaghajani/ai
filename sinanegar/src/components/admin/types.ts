import type { FileRef, Pic } from "@/lib/types";

/** What the panel's actions answer to a form (a "use server" file may export nothing but actions, so the shapes live here). */

export type SignInState = { error?: string };

/**
 * `at` changes with every answer, so the same message can be announced twice in a row. A refusal carries back
 * what was typed (`typed`): a form that was posted as a plain page, without scripts, is redrawn with it.
 */
export type SaveState = { ok: true; message: string; slug: string; at: number } | { ok: false; error: string; field?: string; at: number; typed?: FormValues } | null;

/** the value of one field of the generic form, as the browser holds it while the manager edits */
export type FormValue = string | boolean | Pic | Pic[] | FileRef | Record<string, string> | [string, string, string] | null;
export type FormValues = Record<string, FormValue>;

/** what POST /api/admin/upload answers */
export type UploadAnswer = { ok: true; id: string; pic?: Pic; file?: FileRef } | { ok: false; error: string };
