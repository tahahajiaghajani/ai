// @mention parsing: every case of server/tests/Raval.Tests/Forms/mention-cases.json — also run by the server's
// CollaborationTests (Collaboration.ParseMentions) — gives exactly the same tokens here; plus the display helpers.
// Run: npx vitest run src/modules/forms/collab
import { describe, expect, it } from "vitest";
// @ts-ignore -- a Node built-in; the web project carries no Node typings
import { readFileSync } from "node:fs";
import { mentionSegments, mentionedUsernames, parseGroupMentions, parseMentions, type MentionGroup, type MentionPerson } from "./mentions";

const CASES = "server/tests/Raval.Tests/Forms/mention-cases.json";
const where = import.meta.url.startsWith("file:") ? new URL("../../../../../" + CASES, import.meta.url) : `${(globalThis as any).process.cwd()}/../${CASES}`;
const file = JSON.parse(readFileSync(where, "utf8")) as {
  cases: { name: string; text: string; mentions: { username: string; start: number; end: number }[] }[];
  groupCases: { name: string; text: string; groups: { name: string; start: number; end: number }[] }[];
};

describe("mention cases shared with the server (mention-cases.json)", () => {
  it("has the cases", () => expect(file.cases.length).toBeGreaterThanOrEqual(15));
  for (const c of file.cases) it(c.name, () => expect(parseMentions(c.text)).toEqual(c.mentions));
});

describe("group mention cases shared with the server (mention-cases.json → groupCases)", () => {
  it("has the cases", () => expect(file.groupCases.length).toBeGreaterThanOrEqual(10));
  for (const c of file.groupCases) it(c.name, () => expect(parseGroupMentions(c.text)).toEqual(c.groups));
});

describe("mention helpers", () => {
  const ali: MentionPerson = { userId: "u1", username: "ali", name: "علی رضایی" };
  const reza: MentionPerson = { userId: "u2", username: "reza.k", name: "رضا کریمی" };

  it("slices the token out of the text", () => {
    const text = "سلام @reza.k، لطفاً ببینید";
    const [t] = parseMentions(text);
    expect(text.slice(t.start, t.end)).toBe("@reza.k");
  });

  it("marks only the people the comment named", () => {
    expect(mentionSegments("@ali و @someone لطفاً ببینید", [ali])).toEqual([
      { text: "@ali", mention: ali },
      { text: " و @someone لطفاً ببینید" },
    ]);
    expect(mentionSegments("پایان: @ALI.", [ali])).toEqual([{ text: "پایان: " }, { text: "@ALI", mention: ali }, { text: "." }]);
    expect(mentionSegments("@ali@reza.k", [ali, reza])).toEqual([{ text: "@ali@reza.k" }]);
  });

  it("keeps plain text plain", () => {
    expect(mentionSegments("بدون نام‌بردن", [ali])).toEqual([{ text: "بدون نام‌بردن" }]);
    expect(mentionSegments("", [ali])).toEqual([{ text: "" }]);
    expect(mentionSegments("ali@bank.ir", [ali])).toEqual([{ text: "ali@bank.ir" }]);
  });

  it("lists each person once, as the server compares usernames (case-insensitive)", () => {
    expect(mentionedUsernames("@ali، @Ali و @reza.k و دوباره @ALI")).toEqual(["ali", "reza.k"]);
    expect(mentionedUsernames(null)).toEqual([]);
  });

  it("marks the groups and units the comment named, in text order with the people", () => {
    const committee: MentionGroup = { type: "group", id: "g1", name: "کمیتهٔ اعتبار" };
    expect(mentionSegments("@ali و @«کمیتهٔ اعتبار» و @«ناشناس»", [ali], [committee])).toEqual([
      { text: "@ali", mention: ali },
      { text: " و " },
      { text: "@«کمیتهٔ اعتبار»", group: committee },
      { text: " و @«ناشناس»" },
    ]);
    // a username inside a group's name names nobody
    expect(mentionSegments("@«تیم @ali»", [ali], [])).toEqual([{ text: "@«تیم @ali»" }]);
  });
});
