"use client";

import { useActionState, useEffect, useRef, type RefObject } from "react";
import type { Copy } from "@/content/copy";
import type { Lang } from "@/lib/i18n";
import { joinAction, passwordAction, profileAction, signInAction } from "@/app/actions/member";
import { authChanged } from "@/components/site/header";
import { Field, FormError, Guard, Submit } from "@/components/ui/form";
import type { FormState } from "@/components/member/util";

/**
 * The four forms of membership. Each posts to a Server Action through useActionState, so it also works as a
 * plain post; the words arrive as props (the pages pick them from copy.ts), and `shown` is the moment the server
 * drew the form — the guard's measure of time when no script is there to take it.
 */
type Words = Copy["account"] & { sending: string; optional: string; save: string };
type Base = { lang: Lang; shown: number; t: Words };

/** what every member form carries besides its fields */
function Hidden({ lang, shown, next }: { lang: Lang; shown: number; next?: string }) {
  return (
    <>
      <input type="hidden" name="lang" value={lang} />
      <input type="hidden" name="shown" value={shown} />
      {next ? <input type="hidden" name="next" value={next} /> : null}
      <Guard />
    </>
  );
}

/** a refused field takes the cursor, so the correction starts where the mistake is */
function useBadField(state: FormState): RefObject<HTMLFormElement | null> {
  const form = useRef<HTMLFormElement>(null);
  useEffect(() => {
    if (state?.field) form.current?.querySelector<HTMLInputElement>(`[name="${state.field}"]`)?.focus();
  }, [state]);
  return form;
}

/**
 * A door that closes behind a new member tells the header: the action's redirect may lead (through `next`) to a
 * page of any area, and not every page carries an <AuthPing />. The form leaving the page is the moment.
 */
function useDoorPing() {
  useEffect(() => () => void authChanged(), []);
}

const bad = (state: FormState, field: string) => (state?.field === field ? state.error : null);
/** the message of a refusal that is about no single field */
const general = (state: FormState) => (state?.error && !state.field ? state.error : null);

export function LoginForm({ lang, shown, t, next }: Base & { next: string }) {
  const [state, action] = useActionState(signInAction, null);
  useDoorPing();
  return (
    <form action={action} className="form">
      <Hidden lang={lang} shown={shown} next={next} />
      <Field label={t.login} required>
        <input className="input member-ltr" name="login" type="text" inputMode="email" autoComplete="username" autoCapitalize="none" spellCheck={false} required maxLength={254} defaultValue={state?.values?.login ?? ""} />
      </Field>
      <Field label={t.password} required>
        <input className="input member-ltr" name="password" type="password" autoComplete="current-password" required maxLength={200} />
      </Field>
      <FormError message={general(state)} />
      <div className="form-foot">
        <Submit busy={t.sending}>{t.submitLogin}</Submit>
      </div>
    </form>
  );
}

export function JoinForm({ lang, shown, t, next }: Base & { next: string }) {
  const [state, action] = useActionState(joinAction, null);
  const form = useBadField(state);
  useDoorPing();
  const v = state?.values;
  return (
    <form ref={form} action={action} className="form">
      <Hidden lang={lang} shown={shown} next={next} />
      <Field label={t.name} required error={bad(state, "name")}>
        <input className="input" name="name" type="text" autoComplete="name" required minLength={2} maxLength={80} defaultValue={v?.name ?? ""} />
      </Field>
      <Field label={t.phone} required error={bad(state, "phone")}>
        <input className="input member-ltr" name="phone" type="tel" inputMode="tel" autoComplete="username" required maxLength={30} placeholder={lang === "fa" ? "۰۹۱۲ ۰۰۰ ۰۰۰۰" : "0912 000 0000"} defaultValue={v?.phone ?? ""} />
      </Field>
      <Field label={t.email} mark={t.optional} error={bad(state, "email")}>
        <input className="input member-ltr" name="email" type="email" autoComplete="email" autoCapitalize="none" spellCheck={false} maxLength={254} defaultValue={v?.email ?? ""} />
      </Field>
      <Field label={t.password} required hint={t.passwordHint} error={bad(state, "password")}>
        <input className="input member-ltr" name="password" type="password" autoComplete="new-password" required minLength={8} maxLength={200} />
      </Field>
      <FormError message={general(state)} />
      <div className="form-foot">
        <Submit busy={t.sending}>{t.submitJoin}</Submit>
      </div>
    </form>
  );
}

/** what went well, said quietly (and to a screen reader) */
function Saved({ message }: { message?: string }) {
  return (
    <p className="member-ok" role="status">
      {message ?? ""}
    </p>
  );
}

export function ProfileForm({ lang, shown, t, name, email, phone }: Base & { name: string; email: string; phone: string }) {
  const [state, action] = useActionState(profileAction, null);
  const form = useBadField(state);
  const v = state?.values;
  return (
    <form ref={form} action={action} className="form">
      <Hidden lang={lang} shown={shown} />
      <Field label={t.name} required error={bad(state, "name")}>
        <input className="input" name="name" type="text" autoComplete="name" required minLength={2} maxLength={80} defaultValue={v?.name ?? name} />
      </Field>
      <Field label={t.email} mark={t.optional} error={bad(state, "email")}>
        <input className="input member-ltr" name="email" type="email" autoComplete="email" autoCapitalize="none" spellCheck={false} maxLength={254} defaultValue={v?.email ?? email} />
      </Field>
      <div className="field">
        <span>{t.phone}</span>
        <p className="member-fixed ltr">{phone}</p>
        <small>{t.phoneNote}</small>
      </div>
      <FormError message={general(state)} />
      <div className="form-foot">
        <Submit busy={t.sending} className="btn btn-line">
          {t.save}
        </Submit>
        <Saved message={state?.message} />
      </div>
    </form>
  );
}

export function PasswordForm({ lang, shown, t, phone }: Base & { phone: string }) {
  const [state, action] = useActionState(passwordAction, null);
  const form = useBadField(state);
  return (
    <form ref={form} action={action} className="form">
      <Hidden lang={lang} shown={shown} />
      {/* tells a password manager whose password this is */}
      <input className="hp" type="text" name="username" autoComplete="username" value={phone} readOnly tabIndex={-1} aria-hidden="true" />
      <Field label={t.current} required error={bad(state, "current")}>
        <input className="input member-ltr" name="current" type="password" autoComplete="current-password" required maxLength={200} />
      </Field>
      <Field label={t.next} required hint={t.passwordHint} error={bad(state, "next")}>
        <input className="input member-ltr" name="next" type="password" autoComplete="new-password" required minLength={8} maxLength={200} />
      </Field>
      <FormError message={general(state)} />
      <div className="form-foot">
        <Submit busy={t.sending} className="btn btn-line">
          {t.changePassword}
        </Submit>
        <Saved message={state?.message} />
      </div>
    </form>
  );
}
