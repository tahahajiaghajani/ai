"use client";

import { useActionState, useEffect, useState } from "react";
import { botStep, dropBot, setNotifySwitch } from "@/app/actions/admin-settings";
import type { BotKind, BotView } from "@/lib/notify";
import { ConfirmButton, Switch } from "@/components/admin/client";
import { Field, Notice, Pill, type Tone } from "@/components/admin/ui";
import { BOT_FATHER, BOT_NAMES, type BotState } from "@/components/admin/settings/words";

/** one line with a switch at its end: what it does in words, the switch itself named for a screen reader */
export function FlagRow({ which, on, title, text, disabled = false }: { which: "telegram" | "bale" | "orders" | "requests"; on: boolean; title: string; text?: string; disabled?: boolean }) {
  return (
    <div className="ad-st-flag">
      <p>
        <b>{title}</b>
        {text ? <small>{text}</small> : null}
      </p>
      <Switch checked={on} label={title} disabled={disabled} action={(next) => setNotifySwitch(which, next)} />
    </div>
  );
}

function stateOf(v: BotView): { label: string; tone: Tone } {
  if (v.broken) return { label: "نیازمند اتصال دوباره", tone: "accent" };
  if (!v.connected) return { label: "وصل نیست", tone: "muted" };
  if (!v.chat) return { label: "در انتظار گفت‌وگو", tone: "accent" };
  if (v.on && v.failed) return { label: "پیام نرسید", tone: "accent" };
  return v.on ? { label: "روشن", tone: "ink" } : { label: "خاموش", tone: "line" };
}

/**
 * One messenger's bot, as four numbered steps: make it, paste its token, let it find the chat, try it. Each
 * step is a small form of its own over the same action, so the card also works as plain posts; what the last
 * step answered is said under the steps. The token never comes back from the server.
 */
export function BotCard({ kind, view }: { kind: BotKind; view: BotView }) {
  const [state, action, pending] = useActionState<BotState, FormData>(botStep, null);
  const [going, setGoing] = useState("");
  const name = BOT_NAMES[kind];
  const father = BOT_FATHER[kind];
  const st = stateOf(view);
  const busy = (op: string) => pending && going === op;
  const bad = (field: string) => (state && !state.ok && state.field === field ? state.error : null);
  // the token stays in its box after a refusal (a slow Bale, a mistyped character): it is not fetched twice
  const [token, setToken] = useState("");
  useEffect(() => {
    if (state?.ok) setToken("");
  }, [state]);

  const tokenForm = (
    <form action={action} className="ad-st-inline" onSubmit={() => setGoing("connect")}>
      <input type="hidden" name="kind" value={kind} />
      <Field label={`توکن ربات ${name}`} error={bad("token")} hint={
          <>
            چیزی مانند <span className="ad-mono">123456:ABC…</span> است؛ پس از ثبت دیگر نشان داده نمی‌شود.
          </>
        }>
        <input className="ad-input" name="token" type="password" value={token} onChange={(e) => setToken(e.target.value)} dir="ltr" required maxLength={80} autoComplete="off" spellCheck={false} />
      </Field>
      <button type="submit" name="op" value="connect" className="ad-btn" disabled={pending} aria-busy={busy("connect") || undefined}>
        {busy("connect") ? "در حال بررسی…" : "بررسی و اتصال"}
      </button>
    </form>
  );

  return (
    <section className="ad-st-bot" aria-labelledby={`bot-${kind}`}>
      <header>
        <h2 id={`bot-${kind}`}>ربات {name}</h2>
        <Pill tone={st.tone}>{st.label}</Pill>
      </header>

      {view.broken ? (
        <Notice tone="warn" title="توکن این ربات دیگر خوانده نمی‌شود.">
          ربات باید دوباره وصل شود: توکن آن را در گام دوم همین کارت دوباره بچسبانید. (کلید سایت یا گذرواژۀ مدیریت عوض شده است.)
        </Notice>
      ) : null}
      {view.connected && view.failed ? <Notice tone="warn" title="آخرین پیام به این ربات نرسید.">{view.failed}</Notice> : null}

      <ol className="ad-st-steps">
        <li>
          <p>
            در {name} با{" "}
            <a className="ad-link ad-mono" href={father.href} target="_blank" rel="noopener noreferrer">
              {father.text}
            </a>{" "}
            گفت‌وگو کنید، با فرمان <code className="ad-code">/newbot</code> رباتی بسازید و توکنی را که می‌دهد رونویسی کنید.
          </p>
        </li>
        <li>
          {view.connected ? (
            <>
              <p>
                ربات <b className="ad-mono">{view.name || name}</b> وصل است. توکن آن مهرشده نگه داشته می‌شود و دیگر نشان داده نمی‌شود.
              </p>
              <details className="ad-st-more">
                <summary>گذاشتن توکنی دیگر</summary>
                {tokenForm}
              </details>
            </>
          ) : (
            <>
              <p>توکن را این‌جا بچسبانید؛ سایت آن را با {name} می‌آزماید و نام ربات را نشان می‌دهد.</p>
              {tokenForm}
            </>
          )}
        </li>
        <li>
          <p>
            از حساب یا گروهی که باید پیام‌ها را بگیرد، پیامی برای ربات بفرستید (در گروه: ربات را عضو کنید و <code className="ad-code">/start</code> بدهید)؛ سپس «یافتن گفت‌وگو» را بزنید.
          </p>
          {view.chat ? (
            <p className="ad-st-got">
              گیرندۀ پیام‌ها: <b dir="auto">{view.title || view.chat}</b>
            </p>
          ) : null}
          <form action={action} className="ad-st-inline" onSubmit={() => setGoing("find")}>
            <input type="hidden" name="kind" value={kind} />
            <button type="submit" name="op" value="find" className="ad-btn ad-btn-line" disabled={pending || !view.connected} aria-busy={busy("find") || undefined}>
              {busy("find") ? "در حال جست‌وجو…" : view.chat ? "یافتن دوبارۀ گفت‌وگو" : "یافتن گفت‌وگو"}
            </button>
          </form>
          {view.connected ? (
            <details className="ad-st-more">
              <summary>شناسۀ گفت‌وگو را می‌دانم</summary>
              <form action={action} className="ad-st-inline" onSubmit={() => setGoing("chat")}>
                <input type="hidden" name="kind" value={kind} />
                <Field label="شناسۀ عددی گفت‌وگو" error={bad("chat")}>
                  <input className="ad-input" name="chat" dir="ltr" inputMode="numeric" required maxLength={24} autoComplete="off" />
                </Field>
                <button type="submit" name="op" value="chat" className="ad-btn ad-btn-line" disabled={pending} aria-busy={busy("chat") || undefined}>
                  ثبت شناسه
                </button>
              </form>
            </details>
          ) : null}
        </li>
        <li>
          <p>با یک پیام آزمایشی ببینید که می‌رسد.</p>
          <form action={action} className="ad-st-inline" onSubmit={() => setGoing("test")}>
            <input type="hidden" name="kind" value={kind} />
            <button type="submit" name="op" value="test" className="ad-btn ad-btn-line" disabled={pending || !view.connected || !view.chat} aria-busy={busy("test") || undefined}>
              {busy("test") ? "در حال فرستادن…" : "ارسال پیام آزمایشی"}
            </button>
          </form>
        </li>
      </ol>

      {/* what the last step answered (a refusal that belongs to a field is said at the field) */}
      <div className="ad-st-answer" role="status" aria-live="polite">
        {state && !pending && !(state.ok === false && state.field) ? <Notice tone={state.ok ? "ok" : "warn"} title={state.ok ? state.message : state.error} /> : null}
      </div>

      {view.connected || view.broken ? (
        <footer>
          <FlagRow which={kind} on={view.on} disabled={!view.connected || !view.chat} title={`فرستادن پیام‌ها با ربات ${name}`} text={view.chat ? "برای مدتی نمی‌خواهید؟ خاموشش کنید؛ اتصال می‌ماند." : "پس از برگزیدن گفت‌وگو روشن می‌شود."} />
          <ConfirmButton label="قطع اتصال" title={`ربات ${name} جدا شود؟`} text="توکن و گفت‌وگوی این ربات از سایت پاک می‌شود. سفارش‌ها و درخواست‌ها همچنان در پنل می‌مانند." confirm="جدا شود" action={() => dropBot(kind)} className="ad-btn ad-btn-danger ad-btn-small" />
        </footer>
      ) : null}
    </section>
  );
}
