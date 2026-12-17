"use client";

import { useActionState, useEffect, useRef, useState, type ChangeEvent } from "react";
import { sendMessageAction, submitRequestAction, type SheetState } from "@/app/actions/forms";
import { COPY } from "@/content/copy";
import { href, num, type Lang } from "@/lib/i18n";
import { Field, FormError, Guard, Submit, useRefusal } from "@/components/ui/form";
import { KINDS, isKind, type Kind } from "@/components/contact/kinds";

/**
 * The two sheets a visitor fills in: the request to work together and the contact page's message. Plain forms
 * with a Server Action: a refusal comes back at its field with everything typed still there, and a sheet that
 * went through is replaced by its typed slip (the code the manager sees in the panel).
 */


/** what the library takes as a private attachment (lib/media.ts checks again, by the bytes themselves) */
const FILE_EXT = ["pdf", "doc", "docx", "odt", "rtf", "txt", "zip", "jpg", "png"];
const FILE_MAX = 4_000_000;
const ACCEPT = FILE_EXT.map((e) => `.${e}`).join(",");

/** the typed slip that takes the place of a sheet that went through; it takes the focus so it is read out */
function Slip({ lang, code, label, title, text, another, to }: { lang: Lang; code: string; label: string; title: string; text: string; another: string; to: string }) {
  const c = COPY[lang];
  const box = useRef<HTMLElement>(null);
  useEffect(() => box.current?.focus(), []);
  return (
    <section ref={box} className="receipt ct-slip" role="status" tabIndex={-1} aria-labelledby="slip-title">
      <div className="ct-slip-head">
        <p>
          <span className="t-type muted">{label}</span>
          <strong className="code">{code}</strong>
        </p>
        <span className="stamp">{c.collaborate.received}</span>
      </div>
      <h2 id="slip-title" className="t-sub">
        {title}
      </h2>
      <p className="soft">{text}</p>
      {/* a fresh sheet is a fresh page: it works the same with or without JavaScript */}
      <a href={to} className="link">
        {another}
      </a>
    </section>
  );
}

/** «درخواست همکاری»: the kind as typed chips, who is asking, the work, the request on ruled paper, a link, a file */
export function RequestForm({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const t = c.collaborate;
  const [state, action] = useActionState<SheetState, FormData>(submitRequestAction, null);
  const sheet = useRefusal(state);
  const v = state?.values ?? {};
  // what a refused sheet hands back is the chip to start from again (React resets a form after its action)
  const kind: Kind = isKind(v.kind) ? v.kind : KINDS[0];
  const chips = useRef<HTMLDivElement>(null);
  const [file, setFile] = useState<{ name: string; size: number } | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [awake, setAwake] = useState(false);
  const picker = useRef<HTMLInputElement>(null);

  // the page is static: a link such as /collaborate?kind=translate chooses its chip here, in the browser
  useEffect(() => {
    setAwake(true);
    const wanted = new URLSearchParams(window.location.search).get("kind");
    const chip = isKind(wanted) ? chips.current?.querySelector<HTMLInputElement>(`input[value="${wanted}"]`) : null;
    if (chip) chip.checked = true;
  }, []);
  // The browser empties the file field after every sending. A refused sheet comes back with its text but
  // without its attachment: say so at the field, or the corrected sheet would go off without the manuscript.
  const attached = useRef(false);
  attached.current = !!file;
  useEffect(() => {
    if (!state) return;
    if (attached.current && state.error && state.field !== "file") setFileError(COPY[lang].collaborate.fileAgain);
    setFile(null);
  }, [state, lang]);

  if (state?.done) return <Slip lang={lang} code={state.done.code} label={t.code} title={t.doneTitle} text={t.doneText} another={t.another} to={href(lang, "/collaborate")} />;

  const err = (k: string) => (state?.field === k ? state.error : null);
  const bad = (k: string) => (err(k) ? true : undefined);

  // a first look at the file here saves a wasted upload; the server looks again
  const pick = (e: ChangeEvent<HTMLInputElement>) => {
    const f = e.target.files?.[0];
    setFileError(null);
    if (!f) return setFile(null);
    const ext = f.name.includes(".") ? f.name.split(".").pop()!.toLowerCase() : "";
    const refused = !FILE_EXT.includes(ext) ? t.errFileType : f.size > FILE_MAX ? t.errFile : f.size === 0 ? t.errFileType : null;
    if (refused) {
      e.target.value = "";
      setFile(null);
      return setFileError(refused);
    }
    setFile({ name: f.name, size: f.size });
  };
  const drop = () => {
    if (picker.current) picker.current.value = "";
    setFile(null);
    setFileError(null);
    picker.current?.focus();
  };

  return (
    <form ref={sheet} action={action} className="form cf-form" noValidate>
      <Guard />
      <input type="hidden" name="lang" value={lang} />

      <fieldset className="cf-kinds">
        <legend>
          {t.kind}
          <em aria-hidden="true"> *</em>
        </legend>
        <div className="cf-chips" ref={chips}>
          {KINDS.map((k) => (
            <label key={k} className="cf-chip">
              <input type="radio" name="kind" value={k} defaultChecked={kind === k} />
              <span>{t.kinds[k]}</span>
            </label>
          ))}
        </div>
      </fieldset>

      <div className="form-row">
        <Field label={t.name} required error={err("name")}>
          <input className="input" name="name" defaultValue={v.name ?? ""} autoComplete="name" maxLength={80} required aria-invalid={bad("name")} />
        </Field>
        <Field label={t.org} mark={c.common.optional}>
          <input className="input" name="org" defaultValue={v.org ?? ""} autoComplete="organization" maxLength={120} />
        </Field>
      </div>
      <div className="cf-ways">
        <div className="form-row">
          <Field label={t.phone} error={err("phone")}>
            <input className="input ltr" name="phone" type="tel" inputMode="tel" defaultValue={v.phone ?? ""} autoComplete="tel" maxLength={30} aria-invalid={bad("phone")} aria-describedby="cf-ways-hint" />
          </Field>
          <Field label={t.email} error={err("email")}>
            <input className="input ltr" name="email" type="email" defaultValue={v.email ?? ""} autoComplete="email" maxLength={254} aria-invalid={bad("email")} aria-describedby="cf-ways-hint" />
          </Field>
        </div>
        <p id="cf-ways-hint" className="form-note">
          {t.contactHint}
        </p>
      </div>
      <Field label={t.subject} mark={c.common.optional}>
        <input className="input" name="subject" defaultValue={v.subject ?? ""} maxLength={200} />
      </Field>
      <Field label={t.message} required hint={t.messageHint} error={err("message")}>
        <textarea className="input cf-message" name="message" rows={7} defaultValue={v.message ?? ""} maxLength={6000} required aria-invalid={bad("message")} />
      </Field>
      <Field label={t.link} mark={c.common.optional} error={err("link")}>
        <input className="input ltr" name="link" type="url" inputMode="url" defaultValue={v.link ?? ""} placeholder="https://" maxLength={500} aria-invalid={bad("link")} />
      </Field>

      {/* not a <label> around it all: the box has a button of its own. Before the page wakes up (or with no
          JavaScript) the browser's own file field shows; afterwards it is the slot's typed button. */}
      <div className="field cf-file" data-awake={awake ? "" : undefined} data-bad={fileError || err("file") ? "" : undefined}>
        <label htmlFor="cf-file">
          {t.file}
          <i> ({c.common.optional})</i>
        </label>
        <div className="cf-slot">
          <input ref={picker} id="cf-file" type="file" name="file" accept={ACCEPT} onChange={pick} aria-describedby="cf-file-hint" aria-invalid={fileError || err("file") ? true : undefined} />
          <label htmlFor="cf-file" className="btn btn-line btn-small cf-pick" aria-hidden="true">
            {t.choose}
          </label>
          {file ? (
            <span className="cf-picked">
              <bdi>{file.name}</bdi>
              <span className="t-type muted">{file.size < 1_000_000 ? `${num(lang, Math.max(1, Math.round(file.size / 1000)))} ${c.library.kb}` : `${num(lang, (file.size / 1_000_000).toFixed(1)).replace(".", lang === "fa" ? "٫" : ".")} ${c.library.mb}`}</span>
              <button type="button" className="cf-drop" onClick={drop} aria-label={t.remove} title={t.remove}>
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
                  <path d="M6 6l12 12M18 6 6 18" />
                </svg>
              </button>
            </span>
          ) : null}
        </div>
        {fileError || err("file") ? (
          <small id="cf-file-hint" className="bad" role="alert">
            {fileError || err("file")}
          </small>
        ) : (
          <small id="cf-file-hint">{t.fileHint}</small>
        )}
      </div>

      <FormError message={state?.error && !state.field ? state.error : null} />
      <div className="form-foot">
        <Submit busy={c.common.sending}>{t.submit}</Submit>
      </div>
    </form>
  );
}

/** «برای ما بنویسید»: a name, one way back, the message */
export function MessageForm({ lang }: { lang: Lang }) {
  const c = COPY[lang];
  const t = c.contact;
  const [state, action] = useActionState<SheetState, FormData>(sendMessageAction, null);
  const sheet = useRefusal(state);
  if (state?.done) return <Slip lang={lang} code={state.done.code} label={t.code} title={t.doneTitle} text={t.doneText} another={t.another} to={href(lang, "/contact")} />;
  const v = state?.values ?? {};
  const err = (k: string) => (state?.field === k ? state.error : null);
  const bad = (k: string) => (err(k) ? true : undefined);
  return (
    <form ref={sheet} action={action} className="form" noValidate>
      <Guard />
      <input type="hidden" name="lang" value={lang} />
      <Field label={t.name} required error={err("name")}>
        <input className="input" name="name" defaultValue={v.name ?? ""} autoComplete="name" maxLength={80} required aria-invalid={bad("name")} />
      </Field>
      <Field label={t.contactField} required error={err("contact")}>
        <input className="input ltr" name="contact" defaultValue={v.contact ?? ""} maxLength={254} required aria-invalid={bad("contact")} />
      </Field>
      <Field label={t.message} required error={err("message")}>
        <textarea className="input" name="message" rows={5} defaultValue={v.message ?? ""} maxLength={4000} required aria-invalid={bad("message")} />
      </Field>
      <FormError message={state?.error && !state.field ? state.error : null} />
      <div className="form-foot">
        <Submit busy={c.common.sending}>{t.submit}</Submit>
      </div>
    </form>
  );
}
