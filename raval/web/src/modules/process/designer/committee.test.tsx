// A committee step in the designer, its minutes page and its line in the case's history.
// Run: npx vitest run src/modules/process/designer/committee.test.tsx
import { act } from "react";
import { ConfigProvider } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, fakeApi, renderRoutes, typeInto, waitFor } from "../testing";
import { CaseTimeline } from "../shared";
import { MinutesPage } from "../MinutesPage";
import { CommitteeEditor, committeePatch, listedMembers, neededApprovals } from "./committee";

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
  const el = root.querySelector(`[aria-label="${label}"]`);
  if (!el) throw new Error(`no control «${label}»`);
  return el;
};

const members = [{ id: "u1", name: "علی رضایی" }, { id: "u2", name: "مریم احمدی" }, { id: "u3", name: "رضا کریمی" }];
const outcomes = [{ key: "approve", label: "تأیید" }, { key: "reject", label: "رد" }];

describe("committee settings", () => {
  it("write one vote per member, each assigned to its member, and keep the chair among the members", () => {
    const patch = committeePatch({ name: "x", multiInstance: { completionCondition: "x" } }, { members, chair: "u3", quorum: 2, chairMustApprove: true });
    expect(patch).toEqual({
      approval: true,
      assignment: { rule: "variable", variable: "member" },
      multiInstance: { completionCondition: "x", collection: '["u1","u2","u3"]', elementVariable: "member", outputCollection: "votes" },
      committee: { members, chair: "u3", quorum: 2, chairMustApprove: true },
    });
    expect(listedMembers(patch.multiInstance.collection)).toEqual(["u1", "u2", "u3"]);
    // the chair leaves the committee: no chair
    expect(committeePatch({}, { members: members.slice(0, 2), chair: "u3" }).committee.chair).toBeUndefined();
    // members from a form keep the expression and the designer's own element variable
    expect(committeePatch({ multiInstance: { elementVariable: "voter" } }, { chair: "form.chair" }, "form.members").multiInstance)
      .toEqual({ elementVariable: "voter", collection: "form.members", outputCollection: "votes" });
    expect(listedMembers("form.members")).toBeNull();
    expect(neededApprovals({}, 3)).toBe(2);
    expect(neededApprovals({}, 4)).toBe(3);
    expect(neededApprovals({ quorum: 3 }, 5)).toBe(3);
  });

  it("turn a user task into a committee with people to pick", async () => {
    const onChange = vi.fn();
    const page = await show(<CommitteeEditor cfg={{ assignment: { rule: "initiator" } }} onChange={onChange} outcomes={outcomes} />);
    await click(labelled(page.div, "رأی‌گیری کمیته") as HTMLElement);
    expect(onChange.mock.calls.at(-1)![0]).toEqual({
      approval: true,
      assignment: { rule: "variable", variable: "member" },
      multiInstance: { collection: "[]", elementVariable: "member", outputCollection: "votes" },
      committee: { members: [], chairMustApprove: false },
    });
    await page.unmount();
  });

  it("set the chair, the approvals needed, the chair's approval and veto, or read the members from a form", async () => {
    const onChange = vi.fn();
    const cfg = { approval: true, multiInstance: { collection: '["u1","u2","u3"]', elementVariable: "member" }, committee: { members, chairMustApprove: false } };
    const page = await show(<CommitteeEditor cfg={cfg} onChange={onChange} outcomes={outcomes} />);
    expect(page.div.textContent).toContain("علی رضایی");
    expect(labelled(page.div, "رأی موافق لازم").getAttribute("placeholder")).toBe("اکثریت: ۲ از ۳");
    await pick(labelled(page.div, "رئیس کمیته").closest(".ant-select")!, "رضا کریمی");
    expect(onChange.mock.calls.at(-1)![0].committee).toMatchObject({ chair: "u3" });
    await act(async () => typeInto(labelled(page.div, "رأی موافق لازم") as HTMLInputElement, "2"));
    expect(onChange.mock.calls.at(-1)![0].committee).toMatchObject({ quorum: 2 });
    await click(labelled(page.div, "موافقت رئیس لازم است") as HTMLElement);
    expect(onChange.mock.calls.at(-1)![0].committee).toMatchObject({ chairMustApprove: true });
    // the veto is a negative outcome: approving cannot be one
    const veto = labelled(page.div, "حق وتوی رئیس").closest(".ant-select")!;
    await pick(veto, "رد");
    expect(onChange.mock.calls.at(-1)![0].committee).toMatchObject({ vetoOutcome: "reject" });
    expect([...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].map((o) => o.title)).not.toContain("تأیید");
    await click([...page.div.querySelectorAll<HTMLElement>(".ant-radio-button-wrapper")].find((x) => x.textContent === "از فرم یا عبارت")!);
    const toForm = onChange.mock.calls.at(-1)![0];
    expect(toForm.committee.members).toBeUndefined();
    expect(toForm.multiInstance.collection).toBe("");
    await page.unmount();
  }, 30_000);
});

const minutes = {
  id: "m1", nodeId: "committee", title: "کمیتهٔ اعتباری", approved: false, outcome: "reject", reason: "رئیس کمیته وتو کرد.",
  startedAt: "2026-11-01T06:00:00Z", decidedAt: "2026-11-01T08:30:00Z",
  rules: { members: 3, needed: 2, quorum: 2, chair: "u3", chairName: "رضا کریمی", chairMustApprove: false, vetoOutcome: "reject", vetoLabel: "رد", approveLabel: "تأیید", rejectLabel: "رد" },
  votes: [
    { index: 0, memberName: "علی رضایی", chair: false, outcome: "approve", outcomeLabel: "تأیید", comment: "سابقهٔ خوب", at: "2026-11-01T07:00:00Z", byName: "سارا جانشین", onBehalfOfName: null },
    { index: 1, memberName: "مریم احمدی", chair: false, outcome: null },
    { index: 2, memberName: "رضا کریمی", chair: true, outcome: "reject", outcomeLabel: "رد", comment: "خارج از سیاست اعتباری", at: "2026-11-01T08:30:00Z" },
  ],
  instance: { id: "i1", number: "1405-00042", title: "وام مسکن", processName: "تسهیلات" },
};

describe("committee minutes", () => {
  it("print the rule, every member's vote and comment, who did not vote, and the decision", async () => {
    const calls = fakeApi({ "GET /instances/i1/minutes/m1": () => minutes });
    const page = await renderRoutes([{ path: "/instances/:id/minutes/:mid", element: <MinutesPage /> }], "/instances/i1/minutes/m1");
    await waitFor(() => page.div.textContent!.includes("صورتجلسهٔ کمیتهٔ اعتباری"), "the minutes");
    const text = page.div.textContent!;
    expect(calls.some((c) => c.path === "/instances/i1/minutes/m1")).toBe(true);
    expect(text).toContain("تسهیلات — وام مسکن");
    expect(text).toContain("1405-00042");
    expect(text).toContain("با «رد»");
    const rows = [...page.div.querySelectorAll("tbody")[1].querySelectorAll("tr")].map((r) => r.textContent);
    expect(rows[0]).toContain("علی رضایی");
    expect(rows[0]).toContain("ثبت رأی: سارا جانشین");
    expect(rows[0]).toContain("سابقهٔ خوب");
    expect(rows[1]).toContain("رأی نداد");
    expect(rows[2]).toContain("رئیس");
    expect(rows[2]).toContain("خارج از سیاست اعتباری");
    expect(text).toContain("تصمیم کمیته: ردرئیس کمیته وتو کرد.");
    expect(text).not.toContain("شمرده نشد");
    await page.unmount();
  });

  it("show a second vote of one person, marked as not counted (one person, one vote)", async () => {
    const twice = { ...minutes.votes[1], outcome: "approve", outcomeLabel: "تأیید", byName: "سارا جانشین", counted: false };
    fakeApi({ "GET /instances/i1/minutes/m1": () => ({ ...minutes, votes: [{ ...minutes.votes[0], counted: true }, twice, { ...minutes.votes[2], counted: true }] }) });
    const page = await renderRoutes([{ path: "/instances/:id/minutes/:mid", element: <MinutesPage /> }], "/instances/i1/minutes/m1");
    await waitFor(() => page.div.textContent!.includes("صورتجلسهٔ کمیتهٔ اعتباری"), "the minutes");
    const rows = [...page.div.querySelectorAll("tbody")[1].querySelectorAll("tr")].map((r) => r.textContent);
    expect(rows[0]).not.toContain("شمرده نشد");
    expect(rows[1]).toContain("تأیید");
    expect(rows[1]).toContain("شمرده نشد");
    await page.unmount();
  });

  it("is linked from the decision in the case's history", async () => {
    const page = await renderRoutes([{
      path: "/",
      element: <CaseTimeline items={[{
        type: "action", key: "1", at: "2026-11-01T08:30:00Z", action: "committee_decision", note: "رئیس کمیته وتو کرد.",
        data: { title: "کمیتهٔ اعتباری", approved: false, outcome: "reject", outcomeLabel: "رد", minutesId: "m1", instanceId: "i1" },
      }]} />,
    }], "/");
    expect(page.div.textContent).toContain("تصمیم کمیته — کمیتهٔ اعتباری: رد");
    expect(page.div.textContent).toContain("رئیس کمیته وتو کرد.");
    expect(page.div.querySelector<HTMLAnchorElement>("a")!.getAttribute("href")).toBe("/instances/i1/minutes/m1");
    await page.unmount();
  });
});
