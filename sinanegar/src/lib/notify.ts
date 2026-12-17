import "server-only";
import { seal, unseal } from "@/lib/crypto";
import { readSetting, writeSetting, type BotState, type NotifySettings } from "@/lib/settings";

/**
 * Orders and collaboration requests are stored in the site's own database; on top of that the manager may connect
 * a Telegram bot and/or a Bale bot in the panel, and each new order or request is then sent to the chosen chat.
 * Both messengers speak the same Bot API. The token is kept sealed (AES-GCM) and never goes back to a browser.
 */
export type BotKind = "telegram" | "bale";
const API: Record<BotKind, string> = { telegram: "https://api.telegram.org", bale: "https://tapi.bale.ai" };

type ApiResult<T> = { ok: true; result: T } | { ok: false; description: string };

async function call<T>(kind: BotKind, token: string, method: string, body?: Record<string, unknown>): Promise<ApiResult<T>> {
  try {
    const res = await fetch(`${API[kind]}/bot${token}/${method}`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body ?? {}),
      signal: AbortSignal.timeout(9000),
      cache: "no-store",
    });
    const json = (await res.json().catch(() => null)) as { ok?: boolean; result?: T; description?: string } | null;
    if (json?.ok) return { ok: true, result: json.result as T };
    return { ok: false, description: json?.description || `HTTP ${res.status}` };
  } catch (e) {
    return { ok: false, description: e instanceof Error && e.name === "TimeoutError" ? "timeout" : "network" };
  }
}

const TOKEN = /^\d{3,12}:[A-Za-z0-9_-]{20,60}$/;

function explain(kind: BotKind, description: string): string {
  const name = kind === "telegram" ? "تلگرام" : "بله";
  if (description === "timeout" || description === "network") return `به سرور ${name} دسترسی نیست. کمی بعد دوباره بیازمایید.`;
  // «Bad Request: chat not found» also says «not found»: the chat is asked first
  if (/chat not found|blocked|forbidden|kicked|not a member|chat_id is empty/i.test(description)) return "ربات به این گفت‌وگو دسترسی ندارد. در همان گفت‌وگو به ربات /start بدهید.";
  if (/unauthorized|^not found$|invalid token/i.test(description)) return "توکن پذیرفته نشد. آن را دوباره از BotFather بردارید.";
  return `پاسخ ${name}: ${description}`;
}

/** what the panel may see of a bot: never the token */
export type BotView = { connected: boolean; name: string; chat: string; title: string; on: boolean; broken: boolean; failed: string };
export type NotifyView = { telegram: BotView; bale: BotView; orders: boolean; requests: boolean };

function view(b: BotState): BotView {
  const token = b.token ? unseal(b.token) : null;
  return { connected: !!token, name: b.name, chat: b.chat, title: b.title, on: b.on && !!token && !!b.chat, broken: !!b.token && !token, failed: b.failed };
}

export async function notifyView(): Promise<NotifyView> {
  const s = await readSetting("notify");
  return { telegram: view(s.telegram), bale: view(s.bale), orders: s.orders, requests: s.requests };
}

export async function connectBot(kind: BotKind, token: string): Promise<{ ok: true; name: string } | { ok: false; error: string }> {
  const t = token.trim();
  if (!TOKEN.test(t)) return { ok: false, error: "توکن به این شکل نیست؛ چیزی مانند 123456:ABC… باید باشد." };
  const me = await call<{ username?: string; first_name?: string }>(kind, t, "getMe");
  if (!me.ok) return { ok: false, error: explain(kind, me.description) };
  const s = await readSetting("notify");
  const name = me.result.username ? `@${me.result.username}` : me.result.first_name || "";
  const next: NotifySettings = { ...s, [kind]: { token: seal(t), chat: "", name, title: "", on: false, failed: "" } };
  await writeSetting("notify", next);
  return { ok: true, name };
}

type Chat = { id: number; title?: string; first_name?: string; last_name?: string; username?: string; type?: string };
/** a person or group writes a `message`; a channel a `channel_post`; adding the bot to a group or channel is a `my_chat_member` */
type Update = { message?: { chat?: Chat }; channel_post?: { chat?: Chat }; my_chat_member?: { chat?: Chat } };

/** the chat that most recently wrote to the bot becomes the one that receives the messages */
export async function findChat(kind: BotKind): Promise<{ ok: true; title: string } | { ok: false; error: string }> {
  const s = await readSetting("notify");
  const token = s[kind].token ? unseal(s[kind].token) : null;
  if (!token) return { ok: false, error: "نخست توکن ربات را ثبت کنید." };
  const up = await call<Update[]>(kind, token, "getUpdates", { limit: 50, timeout: 0 });
  if (!up.ok) return { ok: false, error: explain(kind, up.description) };
  const chat = [...up.result]
    .reverse()
    .map((u) => u.message?.chat ?? u.channel_post?.chat ?? u.my_chat_member?.chat)
    .find((c) => c?.id);
  if (!chat) return { ok: false, error: "هنوز پیامی به ربات نرسیده است. در گفت‌وگو با ربات /start بفرستید و دوباره بزنید." };
  const title = chat.title || [chat.first_name, chat.last_name].filter(Boolean).join(" ") || (chat.username ? `@${chat.username}` : String(chat.id));
  await writeSetting("notify", { ...s, [kind]: { ...s[kind], chat: String(chat.id), title, on: true, failed: "" } });
  return { ok: true, title };
}

export async function setChat(kind: BotKind, chat: string): Promise<boolean> {
  const id = chat.trim();
  if (!/^-?\d{3,20}$/.test(id)) return false;
  const s = await readSetting("notify");
  await writeSetting("notify", { ...s, [kind]: { ...s[kind], chat: id, title: id, on: true, failed: "" } });
  return true;
}

export async function disconnectBot(kind: BotKind): Promise<void> {
  const s = await readSetting("notify");
  await writeSetting("notify", { ...s, [kind]: { token: "", chat: "", name: "", title: "", on: false, failed: "" } });
}

export async function setNotifyFlags(flags: { orders: boolean; requests: boolean; telegram: boolean; bale: boolean }): Promise<void> {
  const s = await readSetting("notify");
  await writeSetting("notify", {
    ...s,
    orders: flags.orders,
    requests: flags.requests,
    telegram: { ...s.telegram, on: flags.telegram },
    bale: { ...s.bale, on: flags.bale },
  });
}

async function sendTo(kind: BotKind, b: BotState, text: string): Promise<{ ok: true } | { ok: false; error: string }> {
  const token = b.token ? unseal(b.token) : null;
  if (!token || !b.chat) return { ok: false, error: "ربات یا گفت‌وگو ثبت نشده است." };
  const r = await call(kind, token, "sendMessage", { chat_id: Number(b.chat), text: text.slice(0, 3900) });
  return r.ok ? { ok: true } : { ok: false, error: explain(kind, r.description) };
}

/** the outcome of the last message to this bot, kept for its card in the panel («» when it went through) */
async function remember(kind: BotKind, failed: string): Promise<void> {
  const s = await readSetting("notify");
  if (s[kind].failed === failed) return;
  await writeSetting("notify", { ...s, [kind]: { ...s[kind], failed } });
}

export async function sendTest(kind: BotKind): Promise<{ ok: true } | { ok: false; error: string }> {
  const s = await readSetting("notify");
  const r = await sendTo(kind, s[kind], "پیام آزمایشی انتشارات سینانگار ✅\nاز این پس سفارش‌ها و درخواست‌های همکاری همین‌جا می‌رسد.");
  await remember(kind, r.ok ? "" : r.error).catch(() => undefined);
  return r;
}

/** never throws: a messenger that is down must not fail an order */
export async function notifyManager(event: "order" | "request", text: string): Promise<void> {
  try {
    const s = await readSetting("notify");
    if (event === "order" ? !s.orders : !s.requests) return;
    const kinds = (["telegram", "bale"] as const).filter((k) => s[k].on && s[k].token && s[k].chat);
    const sent = await Promise.all(kinds.map((k) => sendTo(k, s[k], text)));
    // a bot that was removed or blocked keeps «روشن» on its card no more: the reason stands there
    for (const [i, k] of kinds.entries()) await remember(k, sent[i].ok ? "" : (sent[i] as { error: string }).error);
  } catch {}
}
