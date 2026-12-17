"use client";

import { Fragment, useEffect, useId, useRef, useState, type ClipboardEvent, type CSSProperties, type SyntheticEvent } from "react";
import { enterCode } from "@/app/actions/account";
import { commonCopy } from "@/content/copy/common";
import { num, type Lang } from "@/lib/format";
import { Icon } from "@/components/ui/icons";
import { proUnlocked } from "@/components/pro/events";
import { sessionChanged } from "@/components/pro/session";
import { cellCount, insertInto, keepsTyping, LONG, pastedCode, pasteInto, SHORT, sendable, submitsOnChange } from "@/components/pro/code-rules";

export type CodeState = "idle" | "pending" | "ok" | "error";

/**
 * The single most important field of the site: the 4-digit code (membership or Pro), one cell per digit (Persian
 * digits on Persian pages), centred. Under the cells is ONE real input (numeric keyboard, one-time-code autofill,
 * paste of a whole SMS or message — the code after its colon is taken, not the digits of its date or address —, native
 * Backspace), so screen readers meet a single labelled field. It submits by itself at 4 digits. An older 12-digit
 * code still works: its first four digits get the answer «keep typing» (no error, no shake: the digits stay, the field
 * shows three groups of four and one quiet line under them), and it submits again at 12; a fifth digit typed or
 * pasted also shows the three groups (a pasted 12-digit code is sent at once). While four digits are being checked the
 * field stays open, and an answer about digits no longer in it is dropped. The rules are in code-rules.ts. An error
 * shakes the cells, a success fills them with light and the prices appear. `tone="night"` for espresso grounds.
 */
export function CodeInput({
  lang,
  next,
  onDone,
  autoFocus,
  tone = "light",
  onState,
  hideLabel = false,
}: {
  lang: Lang;
  next?: string;
  onDone?: (r: { signedIn: boolean; next: string }) => void;
  autoFocus?: boolean;
  tone?: "light" | "night";
  /** follows the field (pending → ok / error), e.g. to light a seal beside it */
  onState?: (s: CodeState) => void;
  /** the label stays for screen readers only (a heading above already says it) */
  hideLabel?: boolean;
}) {
  const c = commonCopy(lang).proSheet;
  const id = useId();
  const ref = useRef<HTMLInputElement>(null);
  const [value, setValue] = useState("");
  // what the field holds right now and the digits being checked, for answers that come back after more typing
  const valueRef = useRef("");
  const checking = useRef<string | null>(null);
  const [state, setStateRaw] = useState<CodeState>("idle");
  const [error, setError] = useState("");
  // the four digits the server answered «keep typing» for (the first group of an older 12-digit code)
  const [moreFor, setMoreFor] = useState<string | null>(null);
  const [focused, setFocused] = useState(false);
  const [shake, setShake] = useState(0);
  const onStateRef = useRef(onState);
  onStateRef.current = onState;

  useEffect(() => {
    onStateRef.current?.(state);
  }, [state]);

  // focus after a dialog has opened (showModal moves focus to its first control, after React's own autoFocus)
  useEffect(() => {
    if (!autoFocus) return;
    const t = setTimeout(() => ref.current?.focus({ preventScroll: true }), 80);
    return () => clearTimeout(t);
  }, [autoFocus]);

  async function submit(code: string) {
    if (state === "ok" || !sendable(code) || checking.current === code) return;
    checking.current = code;
    setStateRaw("pending");
    setError("");
    // an answer about digits that are no longer in the field (the member typed on: an older 12-digit code starts
    // with four digits, or they deleted some) is dropped; the field goes on as it is now
    const moved = () => valueRef.current !== code;
    const settle = () => {
      if (checking.current === code) checking.current = null;
    };
    try {
      const r = await enterCode({ code, lang, next });
      settle();
      if (r.ok) {
        // accepted (the account is open now, whatever was typed after): the field shows the code that opened it
        valueRef.current = code;
        setValue(code);
        setStateRaw("ok");
        ref.current?.blur();
        // the page re-renders with the new session at once (and the login page moves on): the moment is kept
        // by the sheet, which lives in the layout
        proUnlocked();
        // let the cells fill with light first; then the session (and the prices) change and the page moves on
        setTimeout(async () => {
          await sessionChanged();
          onDone?.({ signedIn: r.signedIn, next: r.next });
        }, 1400);
      } else if (moved()) {
        if (!checking.current) setStateRaw((s) => (s === "pending" ? "idle" : s));
      } else if ("more" in r) {
        // the first group of an older code: no error and no shake — the digits stay, the rest is asked for
        setMoreFor(code);
        setStateRaw("idle");
      } else {
        setStateRaw("error");
        setError(r.error);
        setShake((n) => n + 1);
      }
    } catch {
      settle();
      if (moved()) {
        if (!checking.current) setStateRaw((s) => (s === "pending" ? "idle" : s));
        return;
      }
      setStateRaw("error");
      setError(commonCopy(lang).errors.network);
      setShake((n) => n + 1);
    }
  }

  function change(raw: string) {
    const d = pastedCode(raw);
    const prev = valueRef.current;
    valueRef.current = d;
    setValue(d);
    if (moreFor !== null && !keepsTyping(moreFor, d)) setMoreFor(null);
    // typing on clears an error, and a check of other digits (its answer will be dropped)
    if (state === "error" || (state === "pending" && d !== checking.current)) setStateRaw("idle");
    if (submitsOnChange(prev, d)) void submit(d);
  }

  // what the input holds after a change. One change that put four digits or more in at once — a keyboard's suggestion or
  // clipboard chip, SMS one-time-code autofill — is read like a paste of them (insertInto): a code of now replaces the
  // digits there (a wrong code, the first group during «keep typing») instead of being added to them
  function input(raw: string) {
    change(insertInto(valueRef.current, moreFor, raw) ?? raw);
  }

  // a pasted code (or an SMS or message holding one) replaces what is there instead of being appended to it — except
  // the rest of an older code after «keep typing», pasted after its first group, which is added to it (pasteInto)
  function paste(e: ClipboardEvent<HTMLInputElement>) {
    const el = e.currentTarget;
    const d = pasteInto(valueRef.current, moreFor, e.clipboardData.getData("text"), { start: el.selectionStart, end: el.selectionEnd });
    if (d === null) return;
    e.preventDefault();
    change(d);
  }

  // the caret always sits after the last digit (the cells show where the next one goes); a full selection may stay
  function keepCaretAtEnd(e: SyntheticEvent<HTMLInputElement>) {
    const el = e.currentTarget;
    const n = el.value.length;
    if (el.selectionStart === 0 && el.selectionEnd === n && n > 0) return;
    if (el.selectionStart !== n || el.selectionEnd !== n) el.setSelectionRange(n, n);
  }

  // only a 12-digit check closes the field: while four digits are checked, a member with an older code types on
  const locked = state === "ok" || (state === "pending" && value.length === LONG);
  const more = keepsTyping(moreFor, value);
  const cells = cellCount(value, more);
  const at = Math.min(value.length, cells - 1);
  return (
    <form
      noValidate
      // only the night tone is marked: a data-tone="light" ancestor means a dark band (champagne focus rings)
      data-tone={tone === "night" ? "night" : undefined}
      data-state={state}
      onSubmit={(e) => {
        e.preventDefault();
        void submit(value);
      }}
      className="code-form"
    >
      {/* as tall as the clear button, so the cells stay put when it appears (a hidden label lends its row to the space above) */}
      <div className={`flex min-h-9 items-center justify-between gap-4 ${hideLabel ? "-mt-4" : ""}`}>
        <label htmlFor={id} className={hideLabel ? "sr-only" : "code-label"}>
          {c.codeLabel}
        </label>
        {value.length > 0 && !locked && (
          <button
            type="button"
            onClick={() => {
              change("");
              ref.current?.focus();
            }}
            className={`code-clear ${hideLabel ? "ms-auto" : ""}`}
          >
            {c.clear}
          </button>
        )}
      </div>

      <div className="code-field" data-focused={focused ? "" : undefined}>
        <input
          ref={ref}
          id={id}
          name="code"
          value={value}
          onChange={(e) => input(e.target.value)}
          onPaste={paste}
          onSelect={keepCaretAtEnd}
          onFocus={() => setFocused(true)}
          onBlur={() => setFocused(false)}
          readOnly={locked}
          inputMode="numeric"
          autoComplete="one-time-code"
          enterKeyHint="done"
          autoCorrect="off"
          autoCapitalize="none"
          spellCheck={false}
          dir="ltr"
          aria-invalid={state === "error"}
          aria-describedby={`${id}-help ${id}-note`}
          className="code-input"
        />
        {/* one group of four, or three for an older 12-digit code (the first group stays the same element) */}
        <div key={shake} aria-hidden data-cells={cells} className={`code-cells ltr ${shake ? "code-shake" : ""}`}>
          {Array.from({ length: cells / SHORT }, (_, g) => (
            <Fragment key={g}>
              {g > 0 && <span className="code-sep" />}
              <span className="code-group">
                {Array.from({ length: SHORT }, (_, k) => {
                  const i = g * SHORT + k;
                  const ch = value[i];
                  const active = focused && !locked && i === at && value.length < cells;
                  return (
                    <span key={i} className="code-cell" data-filled={ch ? "" : undefined} data-active={active ? "" : undefined} style={{ "--i": i } as CSSProperties}>
                      {ch ? num(ch, lang) : ""}
                    </span>
                  );
                })}
              </span>
            </Fragment>
          ))}
        </div>
      </div>

      <p id={`${id}-help`} className="code-help">
        {c.codeHelp}
      </p>
      <div id={`${id}-note`} aria-live="polite" className="code-note">
        {state === "error" && (
          <p className="code-error">
            <Icon name="warning" className="size-4 shrink-0" />
            {error}
          </p>
        )}
        {more && state === "idle" && value.length < LONG && <p className="code-more">{c.keepTyping}</p>}
        {state === "pending" && <p className="sr-only">{c.checking}</p>}
        {state === "ok" && (
          <p className="code-ok">
            <Icon name="unlock" className="size-4 shrink-0" />
            {c.success}
          </p>
        )}
      </div>
      <button type="submit" disabled={locked || state === "pending" || !sendable(value)} aria-busy={state === "pending" || undefined} data-done={state === "ok" ? "" : undefined} className="btn btn-metal btn-lg w-full">
        {state === "ok" ? <Icon name="check" className="size-5" /> : <Icon name="unlock" className="size-[18px]" />}
        <span>{c.submit}</span>
        {state === "pending" && <span aria-hidden className="btn-spinner" />}
      </button>
    </form>
  );
}
