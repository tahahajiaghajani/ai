import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { channels } from "@/lib/contact";
import { getContact, getShop } from "@/lib/data";
import { db } from "@/lib/db";
import { connectBot, disconnectBot, findChat, notifyManager, notifyView, sendTest, setChat, setNotifyFlags } from "@/lib/notify";
import { DEFAULTS, readSetting, writeSetting } from "@/lib/settings";
import { freshDb } from "./helpers/db";

const TOKEN = "123456789:AAExampleTokenForTestsOnly_0123456789";

type Call = { url: string; body: Record<string, unknown> };

/** a stand-in for the two messengers: answers each Bot API method with what the test set for it */
function botApi(answers: Record<string, unknown>): Call[] {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", async (url: string, init: { body: string }) => {
    calls.push({ url: String(url), body: JSON.parse(init.body) as Record<string, unknown> });
    const method = String(url).split("/").pop()!;
    const answer = answers[method];
    if (answer === "down") throw new TypeError("fetch failed");
    return new Response(JSON.stringify(answer ?? { ok: false, description: "Not Found" }), { status: answer ? 200 : 404 });
  });
  return calls;
}

beforeAll(async () => {
  await freshDb();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("what the manager sets in the panel", () => {
  it("starts empty: an open shop, no contact channel, no bot", async () => {
    expect(await readSetting("contact")).toEqual(DEFAULTS.contact);
    expect(channels(await getContact(), "fa")).toEqual([]);
    expect(await getShop()).toEqual({ open: true, note: { fa: "", en: "" } });
    expect(await readSetting("photos")).toBeNull();
    const v = await notifyView();
    expect(v.telegram).toEqual({ connected: false, name: "", chat: "", title: "", on: false, broken: false, failed: "" });
    expect(v.orders && v.requests).toBe(true);
  });

  it("stores a value, fills what an older value lacks and ignores what it does not know", async () => {
    await writeSetting("contact", { ...DEFAULTS.contact, email: "info@example.org", address: { fa: "تهران", en: "" } });
    expect(channels(await getContact(), "fa").map((c) => c.key)).toEqual(["address", "email"]);
    expect(channels(await getContact(), "en").map((c) => c.label)).toEqual(["Address", "Email"]);

    // a value written by an older version of the site: one key missing, one unknown, one of the wrong kind
    const d = await db();
    await d.query("update sinanegar_settings set value = $1::jsonb where key = 'contact'", [JSON.stringify({ email: "old@example.org", fax: "021", address: "تهران" })]);
    const c = await readSetting("contact");
    expect(c.email).toBe("old@example.org");
    expect(c.address).toEqual({ fa: "", en: "" });
    expect(c.mobile).toBe("");
    expect("fax" in c).toBe(false);

    await writeSetting("shop", { open: false, note: { fa: "تا پایان هفته سفارش نمی‌پذیریم.", en: "" } });
    await writeSetting("shop", { open: false, note: { fa: "فروشگاه به‌زودی باز می‌شود.", en: "Back soon." } });
    expect(await getShop()).toEqual({ open: false, note: { fa: "فروشگاه به‌زودی باز می‌شود.", en: "Back soon." } });
    expect(await d.query("select 1 from sinanegar_settings where key = 'shop'")).toHaveLength(1);
  });
});

describe("the contact channels", () => {
  it("shows a handle as @name, and an invite link by the channel's label instead of «@+…»", () => {
    const c = { ...DEFAULTS.contact, telegram: "https://t.me/+AbCdEf123", bale: "https://ble.ir/joinchat/xyz", instagram: "@sinanegar" };
    const fa = channels(c, "fa");
    expect(fa.find((x) => x.key === "telegram")).toMatchObject({ text: "پیوستن در تلگرام", href: "https://t.me/+AbCdEf123" });
    expect(fa.find((x) => x.key === "bale")).toMatchObject({ text: "پیوستن در بله", href: "https://ble.ir/joinchat/xyz" });
    expect(fa.find((x) => x.key === "instagram")).toMatchObject({ text: "@sinanegar", href: "https://instagram.com/sinanegar", ltr: true });
    expect(channels({ ...c, telegram: "https://t.me/sinanegar" }, "en").find((x) => x.key === "telegram")).toMatchObject({ text: "@sinanegar" });
  });
});

describe("the notifying bots", () => {
  it("refuses a token that is not one, and one the messenger does not know", async () => {
    const calls = botApi({});
    expect(await connectBot("telegram", "hello")).toMatchObject({ ok: false });
    expect(calls).toHaveLength(0);
    const r = await connectBot("telegram", TOKEN);
    expect(!r.ok && r.error).toContain("توکن پذیرفته نشد");
    expect((await notifyView()).telegram.connected).toBe(false);
  });

  it("connects a bot, keeps its token sealed and never hands it back", async () => {
    const calls = botApi({ getMe: { ok: true, result: { username: "sinanegar_bot", first_name: "سینانگار" } } });
    expect(await connectBot("bale", `  ${TOKEN} `)).toEqual({ ok: true, name: "@sinanegar_bot" });
    expect(calls[0].url).toBe(`https://tapi.bale.ai/bot${TOKEN}/getMe`);

    const d = await db();
    const stored = JSON.stringify((await d.query<{ value: unknown }>("select value from sinanegar_settings where key = 'notify'"))[0].value);
    expect(stored).not.toContain(TOKEN);
    expect(stored).toContain("v1.");
    const v = await notifyView();
    expect(v.bale).toEqual({ connected: true, name: "@sinanegar_bot", chat: "", title: "", on: false, broken: false, failed: "" });
    expect(JSON.stringify(v)).not.toContain("AAExample");

    // without a chat nothing can be sent yet
    expect(await sendTest("bale")).toMatchObject({ ok: false });
  });

  it("takes the chat that wrote to the bot last, or a chat id typed by hand", async () => {
    botApi({ getUpdates: { ok: true, result: [] } });
    const none = await findChat("bale");
    expect(!none.ok && none.error).toContain("/start");
    expect(await findChat("telegram")).toMatchObject({ ok: false, error: "نخست توکن ربات را ثبت کنید." });

    const calls = botApi({
      getUpdates: { ok: true, result: [{ message: { chat: { id: 111, first_name: "نخست" } } }, { edited: true }, { message: { chat: { id: -1002223334445, title: "سفارش‌های سینانگار", type: "supergroup" } } }] },
      sendMessage: { ok: true, result: {} },
    });
    expect(await findChat("bale")).toEqual({ ok: true, title: "سفارش‌های سینانگار" });
    expect((await notifyView()).bale).toMatchObject({ chat: "-1002223334445", title: "سفارش‌های سینانگار", on: true });

    expect(await sendTest("bale")).toEqual({ ok: true });
    const sent = calls.at(-1)!;
    expect(sent.url).toBe(`https://tapi.bale.ai/bot${TOKEN}/sendMessage`);
    expect(sent.body.chat_id).toBe(-1002223334445);
    expect(String(sent.body.text)).toContain("پیام آزمایشی انتشارات سینانگار");

    expect(await setChat("bale", "abc")).toBe(false);
    expect(await setChat("bale", " 98765 ")).toBe(true);
    expect((await notifyView()).bale).toMatchObject({ chat: "98765", title: "98765", on: true });
  });

  it("sends an order or a request only where the manager wants it", async () => {
    let calls = botApi({ getMe: { ok: true, result: { first_name: "Sinanegar" } }, sendMessage: { ok: true, result: {} } });
    expect(await connectBot("telegram", TOKEN)).toEqual({ ok: true, name: "Sinanegar" });
    await setChat("telegram", "424242");
    calls.length = 0;

    await notifyManager("order", "سفارش تازه");
    expect(calls.map((c) => c.url).sort()).toEqual([`https://api.telegram.org/bot${TOKEN}/sendMessage`, `https://tapi.bale.ai/bot${TOKEN}/sendMessage`]);
    expect(calls.every((c) => c.body.text === "سفارش تازه")).toBe(true);

    await setNotifyFlags({ orders: false, requests: true, telegram: true, bale: false });
    calls = botApi({ sendMessage: { ok: true, result: {} } });
    await notifyManager("order", "سفارش دوم");
    expect(calls).toHaveLength(0);
    await notifyManager("request", "ی".repeat(5000));
    expect(calls).toHaveLength(1);
    expect(calls[0].url).toContain("api.telegram.org");
    expect(String(calls[0].body.text)).toHaveLength(3900);
    expect((await notifyView()).bale).toMatchObject({ connected: true, on: false });
  });

  it("never lets a messenger that is down fail the order, and explains a refusal", async () => {
    botApi({ sendMessage: "down" });
    await expect(notifyManager("request", "درخواست")).resolves.toBeUndefined();
    const down = await sendTest("telegram");
    expect(!down.ok && down.error).toContain("به سرور تلگرام دسترسی نیست");

    botApi({ sendMessage: { ok: false, description: "Forbidden: bot was blocked by the user" } });
    const blocked = await sendTest("telegram");
    expect(!blocked.ok && blocked.error).toContain("/start");

    // a chat id with a wrong digit, or a group the bot was taken out of: the chat is blamed, not the token
    botApi({ sendMessage: { ok: false, description: "Bad Request: chat not found" } });
    const wrong = await sendTest("telegram");
    expect(!wrong.ok && wrong.error).toContain("/start");
    expect(!wrong.ok && wrong.error).not.toContain("توکن");
    botApi({ getMe: { ok: false, description: "Unauthorized" } });
    const token = await connectBot("bale", TOKEN);
    expect(!token.ok && token.error).toContain("توکن پذیرفته نشد");

    // a failed delivery of a real order stands on the card until a message goes through again
    botApi({ sendMessage: { ok: false, description: "Forbidden: bot was kicked from the group chat" } });
    await notifyManager("request", "درخواست");
    expect((await notifyView()).telegram.failed).toContain("/start");
    botApi({ sendMessage: { ok: true, result: {} } });
    await notifyManager("request", "درخواست");
    expect((await notifyView()).telegram.failed).toBe("");
  });

  it("finds a channel as the receiving chat too", async () => {
    botApi({ getUpdates: { ok: true, result: [{ update_id: 1, channel_post: { chat: { id: -100123, title: "کانال سفارش‌ها", type: "channel" } } }] } });
    expect(await findChat("telegram")).toEqual({ ok: true, title: "کانال سفارش‌ها" });
    expect((await notifyView()).telegram).toMatchObject({ chat: "-100123", on: true });
  });

  it("does not hand a stored value of the wrong type to the pages", async () => {
    const d = await db();
    await d.query("insert into sinanegar_settings (key, value) values ('contact', $1::jsonb) on conflict (key) do update set value = excluded.value", [JSON.stringify({ email: 5, address: "x", hours: null, mobile: "09120000000" })]);
    const c = await readSetting("contact");
    expect(c.email).toBe("");
    expect(c.mobile).toBe("09120000000");
    expect(() => channels(c, "fa")).not.toThrow();
    await d.query("update sinanegar_settings set value = '[1,2]'::jsonb where key = 'contact'");
    expect(await readSetting("contact")).toEqual(DEFAULTS.contact);
    await d.query("insert into sinanegar_settings (key, value) values ('shop', $1::jsonb) on conflict (key) do update set value = excluded.value", [JSON.stringify({ open: "false" })]);
    expect((await readSetting("shop")).open).toBe(true);
    await d.query("delete from sinanegar_settings where key in ('contact', 'shop')");
  });

  it("forgets a bot when it is disconnected, and says so when its token can no longer be opened", async () => {
    const s = await readSetting("notify");
    await writeSetting("notify", { ...s, bale: { ...s.bale, token: "v1.AAAA.BBBB.CCCC" } });
    expect((await notifyView()).bale).toMatchObject({ connected: false, on: false, broken: true });

    await disconnectBot("bale");
    await disconnectBot("telegram");
    const v = await notifyView();
    expect(v.bale).toEqual({ connected: false, name: "", chat: "", title: "", on: false, broken: false, failed: "" });
    expect(v.telegram.connected).toBe(false);
    const calls = botApi({ sendMessage: { ok: true, result: {} } });
    await notifyManager("request", "درخواست");
    expect(calls).toHaveLength(0);
  });
});
