// The rule builder's pure helpers (labels, defaults, descriptions, field lists, quick checks).
// Run: npx vitest run --dir src/modules/automation
import { describe, expect, it } from "vitest";
import type { FieldInfo, Rule } from "./api";
import {
  conditionFields, conditionType, defaultTrigger, describeAction, describeSchedule, describeTrigger, durationLabel, emptyRule, errorsFor,
  isHistoryTrigger, move, newAction, otherErrors, placeholders, quickCheck, settableFields, sources,
} from "./model";

const F = (key: string, label: string, type: string, extra: Partial<FieldInfo> = {}): FieldInfo =>
  ({ key, label, type, sensitive: false, system: false, filterable: true, ...extra });

const fields: FieldInfo[] = [
  F("customer", "مشتری", "text"),
  F("amount", "مبلغ", "currency"),
  F("status", "وضعیت", "select", { options: [{ value: "registered", label: "ثبت‌شده" }, { value: "approved", label: "تأییدشده" }] }),
  F("reviewer", "کارشناس", "user"),
  F("total", "جمع", "calc"),
  F("doc", "مدرک", "file"),
  F("nationalCode", "کد ملی", "nationalCode", { sensitive: true, filterable: false }),
  F("$number", "شماره", "text", { system: true }),
];

describe("triggers", () => {
  it("knows which triggers come from the record's history", () => {
    expect(isHistoryTrigger("record.created")).toBe(true);
    expect(isHistoryTrigger("record.updated")).toBe(true);
    expect(isHistoryTrigger("record.status")).toBe(true);
    expect(isHistoryTrigger("record.commented")).toBe(false);
    expect(isHistoryTrigger("schedule")).toBe(false);
    expect(isHistoryTrigger("manual")).toBe(false);
  });

  it("gives each trigger sensible defaults", () => {
    expect(defaultTrigger("record.status")).toEqual({ type: "record.status", field: "$status", from: [], to: [] });
    expect(defaultTrigger("schedule").schedule).toEqual({ frequency: "daily", time: "08:00", weekdays: [] });
    expect(defaultTrigger("record.updated")).toEqual({ type: "record.updated", fields: [] });
  });

  it("describes triggers in Persian with labels of fields and options", () => {
    expect(describeTrigger({ type: "record.created" }, fields)).toBe("وقتی رکوردی ثبت شود");
    expect(describeTrigger({ type: "record.updated", fields: ["amount", "status"] }, fields)).toBe("وقتی «مبلغ» یا «وضعیت» تغییر کند");
    expect(describeTrigger({ type: "record.status", field: "status", from: ["registered"], to: ["approved"] }, fields))
      .toBe("وقتی «وضعیت» از «ثبت‌شده» به «تأییدشده» برود");
    expect(describeTrigger({ type: "record.status", field: "$status", to: ["archived"] }, fields)).toBe("وقتی «وضعیت رکورد» به «بایگانی» برود");
    expect(describeTrigger({ type: "manual", label: "ارجاع" }, fields)).toBe("با دکمهٔ «ارجاع» در صفحهٔ رکورد");
  });

  it("describes schedules at Tehran times with Persian digits", () => {
    expect(describeSchedule({ frequency: "daily", time: "08:30", weekdays: [] })).toBe("هر روز ساعت ۰۸:۳۰");
    expect(describeSchedule({ frequency: "weekly", time: "09:00", weekdays: [2, 0] })).toBe("شنبه، دوشنبه ساعت ۰۹:۰۰");
  });
});

describe("field lists", () => {
  it("offers previous and changed values to conditions of history triggers only", () => {
    const keys = conditionFields(fields, "record.updated").map((f) => f.key);
    expect(keys).toContain("previous.amount");
    expect(keys).toContain("changed.amount");
    expect(keys).toContain("$actor");
    expect(keys).not.toContain("nationalCode"); // not filterable for this person
    const schedule = conditionFields(fields, "schedule").map((f) => f.key);
    expect(schedule).not.toContain("previous.amount");
    expect(schedule).not.toContain("$actor");
    expect(conditionFields(fields, "record.commented").map((f) => f.key)).toContain("$comment");
  });

  it("types condition fields for the condition builder", () => {
    expect(conditionType("currency")).toBe("number");
    expect(conditionType("datetime")).toBe("date");
    expect(conditionType("radio")).toBe("select");
    expect(conditionType("users")).toBe("user");
    expect(conditionType("orgUnit")).toBe("unit");
    expect(conditionType("textarea")).toBe("text");
  });

  it("lists template placeholders, sensitive ones marked as masked", () => {
    const p = placeholders(fields, "record.updated");
    expect(p.find((x) => x.token === "{{nationalCode}}")?.label).toContain("ماسک");
    expect(p.some((x) => x.token === "{{previous.amount}}")).toBe(true);
    expect(p.some((x) => x.token === "{{$link}}")).toBe(true);
    expect(placeholders(fields, "manual").some((x) => x.token.startsWith("{{previous."))).toBe(false);
  });

  it("only lets setField change fields that can be set", () => {
    expect(settableFields(fields).map((f) => f.key)).toEqual(["customer", "amount", "status", "reviewer", "nationalCode"]);
  });

  it("offers copy sources without the actor on schedules", () => {
    expect(sources(fields, "record.created").some((s) => s.value === "$actor")).toBe(true);
    expect(sources(fields, "schedule").some((s) => s.value === "$actor")).toBe(false);
    expect(sources(fields, "record.updated").some((s) => s.value === "previous.amount")).toBe(true);
  });
});

describe("rules", () => {
  it("starts empty and needs a name and an action", () => {
    const r = emptyRule("ws1", "f1");
    expect(r).toMatchObject({ workspaceId: "ws1", formId: "f1", enabled: true, runAs: "owner", rateLimit: 10, trigger: { type: "record.created" } });
    expect(quickCheck(r)).toEqual(["نام قاعده لازم است.", "دست‌کم یک اقدام لازم است."]);
  });

  it("checks actions and schedules quickly before asking the server", () => {
    const r: Rule = {
      ...emptyRule("ws1", null),
      name: "آزمایش",
      trigger: { type: "schedule", schedule: { frequency: "weekly", time: "8", weekdays: [] } },
      actions: [newAction("setField"), newAction("webhook"), newAction("comment")],
    };
    expect(quickCheck(r)).toEqual([
      "زمان‌بندی فقط برای قاعده‌های یک فرم است.",
      "روزهای هفتهٔ اجرا را انتخاب کنید.",
      "ساعت اجرا را مثل ۰۸:۳۰ وارد کنید.",
      "اقدام ۱: فیلد را انتخاب کنید.",
      "اقدام ۲: نشانی وب‌هوک درست نیست.",
      "اقدام ۳: متن نظر لازم است.",
    ]);
  });

  it("gives new actions distinct ids and summaries", () => {
    const a = newAction("notify");
    const b = newAction("notify");
    expect(a.id).not.toBe(b.id);
    expect(describeAction({ ...a, special: ["owner"], users: [{ type: "user", id: "u1" }] }, fields)).toBe("اعلان به ۲ گیرنده");
    expect(describeAction({ ...newAction("setField"), field: "amount" }, fields)).toBe("«مبلغ» تغییر کند");
    expect(describeAction({ ...newAction("webhook"), url: "https://esb.bank.local/x" }, fields)).toBe("وب‌هوک به esb.bank.local");
  });

  it("maps server errors to the builder's parts", () => {
    const errors = { name: ["نام لازم است."], "trigger.fields": ["فیلد «x» در فرم نیست."], "actions.1": ["خطای اقدام"], condition: ["شرط"] };
    expect(errorsFor(errors, "trigger")).toEqual(["فیلد «x» در فرم نیست."]);
    expect(errorsFor(errors, "actions.1")).toEqual(["خطای اقدام"]);
    expect(errorsFor(errors, "actions.0")).toEqual([]);
    expect(otherErrors(errors, ["trigger", "condition", "actions"])).toEqual(["نام لازم است."]);
  });

  it("moves actions up and down", () => {
    expect(move([1, 2, 3], 0, 1)).toEqual([2, 1, 3]);
    expect(move([1, 2, 3], 2, 1)).toEqual([1, 3, 2]);
    expect(move([1, 2, 3], 0, -1)).toEqual([1, 2, 3]);
  });

  it("shows durations in Persian", () => {
    expect(durationLabel(340)).toBe("۳۴۰ میلی‌ثانیه");
    expect(durationLabel(1250)).toBe("۱٫۳ ثانیه");
    expect(durationLabel(null)).toBe("");
  });
});
