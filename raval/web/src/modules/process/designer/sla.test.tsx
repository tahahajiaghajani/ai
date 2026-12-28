// Deadlines, goals and escalation levels in the designer, and how the levels read in a case's history.
// Run: npx vitest run src/modules/process/designer
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, waitFor } from "../testing";
import { CaseTimeline } from "../shared";
import { ProcessPage } from "../ProcessesPage";
import { DueEditor, EscalationsEditor, dueSource, escalationLabel, escalationOn, goalMode, withDueSource } from "./sla";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// without motion: jsdom never ends AntD's animations
const show = (node: React.ReactNode) => {
  fakeApi({ "GET /directory/search": () => [] });
  return renderRoutes([{ path: "/", element: <ConfigProvider theme={{ token: { motion: false } }}>{node}</ConfigProvider> }], "/");
};

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.querySelector(".ant-select-selector, .ant-select-content")?.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

const labelled = (root: ParentNode, label: string) => {
  const input = root.querySelector(`[aria-label="${label}"]`);
  if (!input) throw new Error(`no select «${label}»`);
  return input.closest(".ant-select")!;
};

const decisions = [{ key: "sla-by-product", name: "مهلت به تفکیک محصول" }];

describe("deadline and goal", () => {
  it("reads where the deadline comes from and keeps only what that source uses", () => {
    expect(dueSource(undefined)).toBe("none");
    expect(dueSource({ duration: "P2D" })).toBe("fixed");
    expect(dueSource({ expression: "promisedDate", duration: "P2D" })).toBe("expression");
    expect(dueSource({ decisionKey: "t", expression: "x" })).toBe("decision");
    expect(withDueSource({ expression: "x", duration: "P2D", goal: "P1D", businessTime: false }, "decision"))
      .toEqual({ duration: "P2D", goal: "P1D", businessTime: false });
    expect(withDueSource({ decisionKey: "t", decisionOutput: "deadline" }, "fixed")).toEqual({ duration: "P1D" });
    expect(withDueSource({ duration: "P2D" }, "none")).toBeUndefined();
    expect(goalMode({ goal: "P1D" })).toBe("goal");
    expect(goalMode({ warnBefore: "PT2H" })).toBe("warnBefore");
    expect(goalMode({ duration: "P2D" })).toBe("auto");
  });

  it("shows a deadline from the start form with its fallback and goal, and switches to a decision table", async () => {
    const onChange = vi.fn();
    const page = await show(<DueEditor value={{ expression: "promisedDate", duration: "P2D", goal: "P1D" }} onChange={onChange} decisions={decisions} />);
    expect(page.div.querySelector<HTMLInputElement>("input[value='promisedDate']")).not.toBeNull();
    expect(page.div.textContent).toContain("از فرم یا یک عبارت");
    expect(page.div.textContent).toContain("اگر چیزی نداد");
    expect(page.div.textContent).toContain("مدتی پس از شروع");
    await pick(labelled(page.div, "منبع مهلت"), "از جدول تصمیم (مثلاً به تفکیک محصول یا مبلغ)");
    expect(onChange.mock.calls.at(-1)![0]).toEqual({ duration: "P2D", goal: "P1D" });
    await waitFor(() => page.div.textContent!.includes("ستون مهلت"), "the decision table's fields");
    await pick(labelled(page.div, "جدول تصمیم مهلت"), "مهلت به تفکیک محصول");
    expect(onChange.mock.calls.at(-1)![0]).toMatchObject({ decisionKey: "sla-by-product" });
    await page.unmount();
  }, 30_000);
});

describe("the case's deadline in the process settings", () => {
  it("is saved as defined: a deadline from the start form keeps its expression and goal", async () => {
    const due = { expression: "promisedAt", goal: "P1D", businessTime: false };
    const calls = fakeApi({
      "GET /processes/p1": () => ({
        id: "p1", workspaceId: "w1", securableId: "s1", key: "loan", name: "تسهیلات", status: "published", currentVersion: 1, updatedAt: "2026-11-01T08:00:00Z",
        createdAt: "2026-11-01T08:00:00Z", permissions: ["design_process"], settings: { due }, versions: [],
      }),
      "GET /processes/reference": () => ({ roles: [], decisions, processes: [], unitKinds: [] }),
      "PUT /processes/p1": () => ({ ok: true }),
    });
    const page = await renderRoutes([{ path: "/processes/:id", element: <ProcessPage /> }], "/processes/p1");
    await waitFor(() => [...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].some((t) => t.textContent === "تنظیمات"), "the settings tab");
    await click([...page.div.querySelectorAll<HTMLElement>(".ant-tabs-tab-btn")].find((t) => t.textContent === "تنظیمات")!);
    await waitFor(() => !!page.div.querySelector("input[value='promisedAt']"), "the case's deadline");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body.settings.due).toEqual(due);
    await page.unmount();
  }, 30_000);
});

describe("escalation levels", () => {
  it("reads older rows and names each level", () => {
    expect(escalationOn({ after: "P1D", action: "notify" })).toBe("start");
    expect(escalationOn({ action: "reassign" })).toBe("deadline");
    expect(escalationOn({ on: "goal" })).toBe("goal");
    expect(escalationLabel({ label: "  رئیس منطقه " }, 2)).toBe("رئیس منطقه");
    expect(escalationLabel({}, 2)).toBe("سطح ۳");
  });

  it("each level: when it fires, what it does and to whom (the assignment rules of a task)", async () => {
    const onChange = vi.fn();
    const rows = [
      { after: "P1D", action: "notify" },
      { on: "pastDeadline", after: "PT4H", repeat: "P1D", times: 3, label: "رئیس منطقه", action: "reassign", to: { rule: "unitManager", unitFrom: "initiator", unitKind: "region" } },
    ];
    const page = await show(
      <EscalationsEditor value={rows} onChange={onChange} roles={[{ id: "r1", name: "رئیس شعبه" }]} unitKinds={["branch", "region"]} userTasks={[]} hasDue />,
    );
    const cards = [...page.div.querySelectorAll<HTMLElement>(".ant-card")];
    expect(cards.map((c) => c.querySelector(".ant-card-head-title")!.textContent)).toEqual(["سطح ۱", "رئیس منطقه"]);
    expect(cards[0].textContent).toContain("مدتی پس از شروع کار");
    expect(cards[1].textContent).toContain("مدتی پس از گذشت مهلت");
    expect(cards[1].textContent).toContain("رئیس یک واحد");
    expect(cards[1].textContent).toContain("منطقه/استان");
    // four hours past the deadline, then every day, three times in all
    expect([...cards[1].querySelectorAll<HTMLInputElement>(".ant-input-number input")].map((i) => i.value)).toEqual(["4", "1", "3"]);
    // the first level now fires at the deadline: its time from the start goes
    await pick(labelled(cards[0], "زمان تشدید"), "در مهلت");
    expect(onChange.mock.calls.at(-1)![0][0]).toEqual({ on: "deadline", action: "notify" });
    await click(button(page.div, "افزودن سطح تشدید"));
    expect(onChange.mock.calls.at(-1)![0][2]).toEqual({ on: "pastDeadline", after: "P1D", action: "notify" });
    await page.unmount();
  }, 30_000);
});

describe("case history", () => {
  it("shows a level's label and round, and the case's own deadline", async () => {
    const page = await renderRoutes([{
      path: "/",
      element: <CaseTimeline items={[
        { type: "action", key: "1", at: "2026-11-01T08:00:00Z", action: "sla_goal", taskId: "t1", taskName: "بررسی" },
        { type: "action", key: "2", at: "2026-11-01T09:00:00Z", action: "escalate", taskId: "t1", taskName: "بررسی", data: { label: "رئیس منطقه", round: 2, targetName: "رئیس شعبه (ونک)" } },
        { type: "action", key: "3", at: "2026-11-01T10:00:00Z", action: "sla_deadline" },
      ]} />,
    }], "/");
    const text = page.div.textContent!;
    expect(text).toContain("گذشت زمان هدف — بررسی");
    expect(text).toContain("تشدید — رئیس منطقه (بار ۲) به رئیس شعبه (ونک)");
    expect(text).toContain("گذشت مهلت پرونده");
    await page.unmount();
  });
});
