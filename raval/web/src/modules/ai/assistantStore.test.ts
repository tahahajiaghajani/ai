import { beforeEach, describe, expect, it } from "vitest";
import { assistantKey, loadConversation, saveConversation } from "./assistantStore";

type Turn = { role: "user" | "assistant"; content: string };

describe("assistant conversation storage", () => {
  beforeEach(() => sessionStorage.clear());

  it("never gives one person's conversation to the next person in the same tab", () => {
    saveConversation<Turn>("user-a", [{ role: "user", content: "کد ملی مشتری 0012345679" }]);
    expect(loadConversation<Turn>("user-b")).toEqual([]);
    // and the previous person's conversation is gone from the tab
    expect(sessionStorage.getItem(assistantKey("user-a"))).toBeNull();
  });

  it("gives the person their own conversation back after a reload", () => {
    const turns: Turn[] = [{ role: "user", content: "سلام" }, { role: "assistant", content: "سلام، در خدمتم." }];
    saveConversation("user-a", turns);
    expect(loadConversation<Turn>("user-a")).toEqual(turns);
  });

  it("drops the key earlier versions shared between people, and what is not a conversation", () => {
    sessionStorage.setItem("raval.ai.assistant", JSON.stringify([{ role: "user", content: "قدیمی" }]));
    expect(loadConversation<Turn>("user-a")).toEqual([]);
    expect(sessionStorage.getItem("raval.ai.assistant")).toBeNull();
    sessionStorage.setItem(assistantKey("user-a"), JSON.stringify({ role: "user" }));
    expect(loadConversation<Turn>("user-a")).toEqual([]);
  });

  it("keeps the last forty turns and forgets an emptied conversation", () => {
    saveConversation("user-a", Array.from({ length: 50 }, (_, i) => ({ role: "user", content: String(i) })));
    const kept = loadConversation<Turn>("user-a");
    expect(kept).toHaveLength(40);
    expect(kept[0].content).toBe("10");
    saveConversation("user-a", []);
    expect(sessionStorage.getItem(assistantKey("user-a"))).toBeNull();
  });
});
