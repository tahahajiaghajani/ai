// A form's workflow as the designer edits it and the forms show it (server: Model/Workflow.cs, Validation/WorkflowLinter.cs).
// Run: npx vitest run src/modules/forms/workflow
import { describe, expect, it } from "vitest";
import type { FieldComponent, FormSchema, WorkflowDef } from "@/components/forms/schema";
import {
  actionFields, changeField, checkWorkflow, conditionFieldsOf, findTransition, initialOf, layoutDiagram, newTransition, newWorkflow, outgoing,
  renameField, requireChoices, rqlFields, screenChoices, screenOf, sequentialTransitions, setInitial, sourcesOf, statusesOf, statusFieldChoices,
  syncWorkflow, whoFieldChoices, withoutStatus, workflowView, NODE_W,
} from "./model";

const state: FieldComponent = {
  type: "select", key: "state", label: "وضعیت درخواست",
  options: [{ value: "registered", label: "ثبت‌شده" }, { value: "review", label: "در بررسی" }, { value: "approved", label: "تأییدشده" }, { value: "rejected", label: "ردشده" }],
};
const fields: FieldComponent[] = [
  { type: "text", key: "title", label: "عنوان" },
  { type: "currency", key: "amount", label: "مبلغ" },
  state,
  { type: "user", key: "reviewer", label: "بررسی‌کننده" },
  { type: "textarea", key: "note", label: "یادداشت" },
  { type: "text", key: "nationalCode", label: "کد ملی", sensitive: true },
  { type: "user", key: "secretBoss", label: "مدیر پنهان", access: { hiddenFor: [{ type: "group", id: "g1", name: "شعب" }] } },
  { type: "calc", key: "total", label: "جمع", expression: "amount" } as FieldComponent,
];
const workflow: WorkflowDef = {
  field: "state",
  initial: "registered",
  statuses: [
    { value: "registered", category: "todo", color: "default" },
    { value: "review", category: "doing", color: "orange" },
    { value: "approved", category: "done", color: "green" },
    { value: "rejected", category: "done", color: "red" },
  ],
  transitions: [
    { id: "submit", label: "ارسال برای بررسی", from: ["registered"], to: "review" },
    { id: "approve", label: "تأیید", from: ["review"], to: "approved", whoFields: ["reviewer"] },
    { id: "reject", label: "رد", from: ["review"], to: "rejected", require: ["note"] },
    { id: "reopen", label: "بازگشایی", from: ["*"], to: "registered" },
  ],
};
const schema = (wf: WorkflowDef | null = workflow, extra: FieldComponent[] = []): FormSchema => ({ components: [...fields, ...extra], workflow: wf });

describe("workflow: statuses and transitions", () => {
  it("reads the statuses from the field's options with the category and colour the workflow gives them", () => {
    const s = statusesOf(schema(), workflow);
    expect(s.map((x) => [x.value, x.label, x.category, x.color])).toEqual([
      ["registered", "ثبت‌شده", "todo", "default"], ["review", "در بررسی", "doing", "orange"], ["approved", "تأییدشده", "done", "green"], ["rejected", "ردشده", "done", "red"],
    ]);
    // an option the workflow says nothing of is «انجام‌نشده» without a colour; an unknown colour is dropped
    const bare = statusesOf(schema(), { field: "state", statuses: [{ value: "review", color: "pink" }] });
    expect(bare.map((x) => [x.category, x.color])).toEqual([["todo", null], ["todo", null], ["todo", null], ["todo", null]]);
  });

  it("starts a new record in the initial status, else the field's default, else the first option", () => {
    expect(initialOf(schema(), workflow)).toBe("registered");
    expect(initialOf(schema(), { ...workflow, initial: "nope" })).toBe("registered");
    const withDefault: FormSchema = { components: fields.map((f) => (f.key === "state" ? { ...f, default: "review" } : f)) };
    expect(initialOf(withDefault, { field: "state" })).toBe("review");
  });

  it("finds a transition naming the source before one from any status, never to the same status", () => {
    const wf: WorkflowDef = { ...workflow, transitions: [...workflow.transitions!, { id: "back", label: "بازگشت به ثبت", from: ["review"], to: "registered" }] };
    expect(findTransition(wf, "review", "registered")?.id).toBe("back");
    expect(findTransition(wf, "approved", "registered")?.id).toBe("reopen");
    expect(findTransition(wf, "registered", "registered")).toBeUndefined();
    expect(findTransition(wf, "registered", "approved")).toBeUndefined();
    expect(outgoing(wf, "review").map((t) => t.id)).toEqual(["approve", "reject", "back"]);
    // the transition from any status leaves only the statuses no other transition to its target names
    expect(sourcesOf(wf, statusesOf(schema(), wf), wf.transitions![3])).toEqual(["approved", "rejected"]);
    expect(sourcesOf(wf, statusesOf(schema(), wf), wf.transitions![0])).toEqual(["registered"]);
  });

  it("builds a workflow for a field and moves it to another one", () => {
    const wf = newWorkflow(schema(null), "state");
    expect(wf.initial).toBe("registered");
    expect(wf.statuses!.map((s) => s.category)).toEqual(["todo", "doing", "doing", "done"]);
    expect(wf.transitions).toEqual([]);
    // the field's default is where a record starts
    const withDefault: FormSchema = { components: fields.map((f) => (f.key === "state" ? { ...f, default: "review" } : f)) };
    expect(newWorkflow(withDefault, "state").initial).toBe("review");

    const phase: FieldComponent = { type: "radio", key: "phase", label: "مرحله", options: [{ value: "registered", label: "آغاز" }, { value: "done", label: "پایان" }] };
    const moved = changeField(schema(workflow, [phase]), workflow, "phase");
    expect(moved.field).toBe("phase");
    expect(moved.statuses!.map((s) => [s.value, s.category])).toEqual([["registered", "todo"], ["done", "done"]]);
    // only transitions between the new field's options are kept
    expect(moved.transitions!.map((t) => t.id)).toEqual(["reopen"]);
  });

  it("keeps the status field's default on the initial status", () => {
    const withDefault: FormSchema = { components: fields.map((f) => (f.key === "state" ? { ...f, default: "registered" } : f)), workflow };
    const next = setInitial(withDefault, "review");
    expect(next.workflow!.initial).toBe("review");
    expect((next.components.find((c) => c.key === "state") as FieldComponent).default).toBe("review");
    // a field without a default stays without one
    expect((setInitial(schema(), "review").components.find((c) => c.key === "state") as FieldComponent).default).toBeUndefined();
  });

  it("adds the missing transitions from each status to the next, each with an id of its own", () => {
    const wf: WorkflowDef = { field: "state", transitions: [{ id: "t1", label: "در بررسی", from: ["registered"], to: "review" }] };
    const next = sequentialTransitions(wf, statusesOf(schema(), wf));
    expect(next.transitions!.map((t) => [t.id, t.from, t.to, t.label])).toEqual([
      ["t1", ["registered"], "review", "در بررسی"], ["t2", ["review"], "approved", "تأییدشده"], ["t3", ["approved"], "rejected", "ردشده"],
    ]);
    expect(sequentialTransitions(next, statusesOf(schema(), next)).transitions).toHaveLength(3);
    // a new transition goes from the first status without a way on
    expect(newTransition(next, statusesOf(schema(), next))).toMatchObject({ id: "t4", from: ["registered"], to: "review" });
  });

  it("follows a field renamed in the designer", () => {
    const renamed = renameField(workflow, "reviewer", "approver")!;
    expect(renamed.transitions![1].whoFields).toEqual(["approver"]);
    expect(renameField(workflow, "note", "reason")!.transitions![2].require).toEqual(["reason"]);
    expect(renameField(workflow, "state", "phase")!.field).toBe("phase");
    const withScreen: WorkflowDef = { ...workflow, transitions: [{ id: "submit", label: "ارسال", from: ["registered"], to: "review", screen: ["reviewer", "note"] }] };
    expect(renameField(withScreen, "reviewer", "approver")!.transitions![0].screen).toEqual(["approver", "note"]);
    expect(renameField(null, "a", "b")).toBeNull();
  });

  it("drops, when saved, the statuses and the initial status of options the field no longer has", () => {
    const shrunk: FormSchema = {
      components: fields.map((f) => (f.key === "state" ? { ...f, options: f.options!.filter((o) => o.value !== "registered") } : f)),
      workflow,
    };
    const saved = syncWorkflow(shrunk);
    expect(saved.workflow!.statuses!.map((s) => s.value)).toEqual(["review", "approved", "rejected"]);
    expect(saved.workflow!.initial).toBeUndefined();
    // the transitions stay for the designer to fix (the checks name them)
    expect(saved.workflow!.transitions).toHaveLength(4);
    // nothing to drop: the same schema
    const s = schema();
    expect(syncWorkflow(s)).toBe(s);
  });
});

describe("workflow: what the editor offers", () => {
  it("offers no field that is sensitive or hidden for someone", () => {
    const s = schema();
    expect(statusFieldChoices(s).map((f) => f.key)).toEqual(["state"]);
    expect(whoFieldChoices(s).map((f) => f.key)).toEqual(["reviewer", "$owner", "$createdBy"]);
    expect(requireChoices(s).map((f) => f.key)).toEqual(["title", "amount", "state", "reviewer", "note"]);
    // a transition's screen: not the status, which the transition sets
    expect(screenChoices(s).map((f) => f.key)).toEqual(["title", "amount", "reviewer", "note"]);
    expect(rqlFields(s).map((f) => f.key)).not.toContain("nationalCode");
    expect(rqlFields(s).map((f) => f.key)).toContain("$resolvedAt");
    expect(conditionFieldsOf(s).map((f) => f.key)).not.toContain("secretBoss");
    expect(conditionFieldsOf(s).find((f) => f.key === "amount")?.type).toBe("number");
    // the actions know every field, those not open to everyone marked as the server marks sensitive ones
    const af = actionFields(s);
    expect(af.find((f) => f.key === "nationalCode")).toMatchObject({ sensitive: true, filterable: false });
    expect(af.find((f) => f.key === "$owner")).toMatchObject({ system: true });
  });
});

describe("workflow: the designer's checks", () => {
  const messages = (wf: WorkflowDef | null, extra: FieldComponent[] = []) => checkWorkflow(schema(wf, extra)).map((i) => `${i.severity}: ${i.message}`);

  it("says nothing of a sound workflow", () => {
    expect(messages(workflow)).toEqual([]);
    expect(messages(null)).toEqual([]);
  });

  it("names the status field's problems", () => {
    expect(messages({ field: "" })).toEqual(["error: فیلد وضعیت گردش کار را انتخاب کنید."]);
    expect(messages({ field: "gone" })).toEqual(["error: فیلد وضعیت گردش کار («gone») در فرم نیست."]);
    expect(messages({ field: "title" })).toEqual(["error: «عنوان» فهرست کشویی یا گزینه‌ای نیست؛ وضعیت گردش کار یکی از این دو است."]);
    const secret: FieldComponent = { ...state, key: "hiddenState", sensitive: true };
    expect(messages({ ...workflow, field: "hiddenState" }, [secret])[0]).toBe("error: «وضعیت درخواست» حساس است یا برای کسانی پنهان است و فیلد وضعیت گردش کار نمی‌شود.");
    const fromForm: FieldComponent = { ...state, key: "linked", optionsSource: { type: "form", formKey: "x", valueField: "a", labelField: "b" } };
    expect(messages({ field: "linked" }, [fromForm])).toEqual(["error: گزینه‌های «وضعیت درخواست» باید ثابت باشند (نه از فرم دیگر) تا وضعیت‌های گردش کار باشند."]);
  });

  it("names each transition's problems in Persian, by its title", () => {
    const wf: WorkflowDef = {
      field: "state",
      transitions: [
        { id: "a", label: "", from: ["registered"], to: "review" },
        { id: "bad id", label: "تأیید", from: ["review"], to: "approved" },
        { id: "c", label: "دوباره", from: ["review"], to: "approved" },
        { id: "c", label: "هرجا", from: ["*", "review"], to: "rejected" },
        { id: "e", label: "خودش", from: ["review"], to: "review" },
        { id: "f", label: "بی‌مبدأ", from: [], to: "registered" },
        { id: "g", label: "بی‌مقصد", from: ["registered"], to: "" },
      ],
    };
    expect(messages(wf)).toEqual([
      "error: گذار ۱ عنوان ندارد.",
      "error: شناسهٔ گذار «تأیید» باید حرف و عدد لاتین، خط تیره یا زیرخط باشد (حداکثر ۴۰ نویسه).",
      "error: دو گذار از «در بررسی» به «تأییدشده» هست؛ هر جفت وضعیت یک گذار دارد.",
      "error: شناسهٔ گذار «c» تکراری است.",
      "error: گذار «هرجا» از «هر وضعیت» است؛ وضعیت دیگری کنار آن نمی‌آید.",
      "error: گذار «خودش» از «در بررسی» به خودش است.",
      "error: گذار «بی‌مبدأ» وضعیت مبدأ ندارد؛ وضعیت‌هایی را که از آن‌ها انجام می‌شود انتخاب کنید.",
      "error: وضعیت مقصد گذار «بی‌مقصد» را از گزینه‌های «وضعیت درخواست» انتخاب کنید.",
    ]);
  });

  it("names required and screen fields that are gone or closed to someone, and the status on a screen", () => {
    const wf: WorkflowDef = {
      ...workflow,
      transitions: [
        { id: "submit", label: "ارسال", from: ["registered"], to: "review", require: ["gone", "nationalCode"], screen: ["reviewer", "state", "secretBoss", "lost"] },
        { id: "back", label: "بازگشت", from: ["*"], to: "registered" },
        { id: "approve", label: "تأیید", from: ["review"], to: "approved" },
        { id: "reject", label: "رد", from: ["review"], to: "rejected" },
      ],
    };
    expect(messages(wf)).toEqual([
      "error: فیلد «gone» که گذار «ارسال» لازم می‌داند در فرم نیست.",
      "error: گذار «ارسال» «کد ملی» را لازم می‌داند که حساس است یا برای کسانی پنهان است.",
      "error: وضعیت را خود گذار «ارسال» تعیین می‌کند؛ «وضعیت درخواست» در صفحهٔ آن نمی‌آید.",
      "error: صفحهٔ گذار «ارسال» «مدیر پنهان» را نشان می‌دهد که حساس است یا برای کسانی پنهان است.",
      "error: فیلد «lost» در صفحهٔ گذار «ارسال» در فرم نیست.",
    ]);
  });

  it("warns of a workflow that moves nothing and of statuses no transition reaches", () => {
    expect(messages({ field: "state" })).toEqual(["warning: گردش کار هیچ گذاری ندارد؛ وضعیت رکوردها پس از ثبت تغییر نمی‌کند."]);
    expect(messages({ field: "state", transitions: [{ id: "t1", label: "بررسی", from: ["registered"], to: "review" }] })).toEqual([
      "warning: هیچ گذاری به وضعیت «تأییدشده» نمی‌رسد.",
      "warning: هیچ گذاری به وضعیت «ردشده» نمی‌رسد.",
    ]);
  });

  it("wants the field's default to be the initial status", () => {
    const s: FormSchema = { components: fields.map((f) => (f.key === "state" ? { ...f, default: "review" } : f)), workflow };
    expect(checkWorkflow(s).map((i) => i.message)).toEqual(["مقدار پیش‌فرض «وضعیت درخواست» باید وضعیت آغازین گردش کار («ثبت‌شده») باشد."]);
  });
});

describe("workflow: the forms", () => {
  it("shows the status read-only, a new record in the initial status", () => {
    const fresh = workflowView(schema(), { note: "required" }, true);
    expect(fresh.states).toEqual({ note: "required", state: "readonly" });
    expect((fresh.schema.components.find((c) => c.key === "state") as FieldComponent).default).toBe("registered");
    // a stored record keeps its value; a field hidden for the person stays hidden
    const s = schema();
    const stored = workflowView(s, { state: "hidden" }, false);
    expect(stored.states).toEqual({ state: "hidden" });
    expect(stored.schema).toBe(s);
    // no workflow: as it was
    const plain = schema(null);
    expect(workflowView(plain, undefined, true)).toEqual({ schema: plain, states: undefined });
  });

  it("shows a transition's screen, then the required fields the record leaves empty, before it is taken", () => {
    const field = (k: string) => fields.find((f) => f.key === k);
    const t = { id: "reject", label: "رد", to: "rejected", require: ["note", "title"], screen: ["reviewer"] };
    expect(screenOf(t, { title: "وام" }, field).map((f) => f.key)).toEqual(["reviewer", "note"]);
    expect(screenOf({ ...t, screen: ["note", "reviewer"] }, { title: "وام", note: "دارد" }, field).map((f) => f.key)).toEqual(["note", "reviewer"]);
    // nothing to show: taken at once
    expect(screenOf({ ...t, screen: [] }, { title: "وام", note: "دارد" }, field)).toEqual([]);
    expect(screenOf({ id: "x", label: "x", to: "review", require: [] }, {}, field)).toEqual([]);
  });

  it("leaves the status out of values filled from a document", () => {
    expect(withoutStatus(schema(), { title: "وام", state: "approved" })).toEqual({ title: "وام" });
    expect(withoutStatus(schema(null), { state: "approved" })).toEqual({ state: "approved" });
  });
});

describe("workflow: the diagram", () => {
  it("lays the categories out right to left, one column each, and draws every transition", () => {
    const s = schema();
    const d = layoutDiagram(statusesOf(s, workflow), workflow, initialOf(s, workflow));
    const x = (v: string) => d.nodes.find((n) => n.value === v)!.x;
    const y = (v: string) => d.nodes.find((n) => n.value === v)!.y;
    // انجام‌نشده on the right, انجام‌شده on the left
    expect(d.columns.map((c) => c.label)).toEqual(["انجام‌نشده", "در جریان", "انجام‌شده"]);
    expect(x("registered")).toBeGreaterThan(x("review"));
    expect(x("review")).toBeGreaterThan(x("approved"));
    expect(x("approved")).toBe(x("rejected"));
    expect(y("rejected")).toBeGreaterThan(y("approved"));
    expect(d.nodes.find((n) => n.initial)?.value).toBe("registered");
    // one arrow per source; a transition from any status comes into its target from above
    expect(d.edges.map((e) => e.key)).toEqual(["submit:registered", "approve:review", "reject:review", "reopen:*"]);
    const reopen = d.edges.find((e) => e.any)!;
    expect(reopen.y2).toBe(y("registered"));
    expect(reopen.y1).toBeLessThan(reopen.y2);
    // every box fits in the drawing
    for (const n of d.nodes) {
      expect(n.x).toBeGreaterThanOrEqual(0);
      expect(n.x + NODE_W).toBeLessThanOrEqual(d.width);
      expect(n.y + n.h).toBeLessThanOrEqual(d.height);
    }
  });

  it("curves two opposite transitions apart", () => {
    const wf: WorkflowDef = {
      field: "state",
      statuses: [{ value: "registered", category: "todo" }, { value: "review", category: "doing" }],
      transitions: [
        { id: "go", label: "برو", from: ["registered"], to: "review" },
        { id: "back", label: "برگرد", from: ["review"], to: "registered" },
      ],
    };
    const s = schema(wf);
    const d = layoutDiagram(statusesOf(s, wf), wf, "registered");
    const go = d.edges.find((e) => e.transition === "go")!;
    const back = d.edges.find((e) => e.transition === "back")!;
    // the two boxes sit on one row: one curve passes above the line between them, the other below
    const mid = (d.nodes[0].y + d.nodes[0].h / 2);
    expect(Math.sign(go.cy - mid)).toBe(-Math.sign(back.cy - mid));
    expect(go.cy).not.toBe(mid);
  });
});
