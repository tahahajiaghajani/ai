// «مهارت‌ها و ظرفیت»: people's skills and work profiles, edited in a drawer and saved as the server expects.
import { afterEach, describe, expect, it, vi } from "vitest";
import SkillsPage, { profileSummary, workPayload } from "./Skills";
import { button, click, fakeApi, renderRoutes, waitFor } from "@/modules/process/testing";

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

describe("skills and capacity", () => {
  it("sends only rows with a skill, sorted days and nulls for what is empty", () => {
    expect(workPayload({
      skills: [{ skillId: "s1", level: 4, note: "  " }, { skillId: undefined, level: 3 }],
      capacity: undefined, workDays: [4, 0, 2], workStart: " 08:00 ", workEnd: "16:00",
    })).toEqual({ skills: [{ skillId: "s1", level: 4, note: null }], capacity: null, workDays: [0, 2, 4], workStart: "08:00", workEnd: "16:00" });
    expect(workPayload({ skills: [], workDays: [], workStart: "", workEnd: "" })).toEqual({ skills: [], capacity: null, workDays: null, workStart: null, workEnd: null });
  });

  it("summarises a profile in Persian", () => {
    expect(profileSummary({ workDays: [0, 1], workStart: "22:00", workEnd: "06:00", capacity: 5 })).toBe("شنبه، یکشنبه · ۲۲:۰۰ تا ۰۶:۰۰ · حداکثر ۵ کار باز");
    expect(profileSummary({})).toBe("تقویم سازمان، بی‌سقف");
  });

  it("lists people with their skills and saves a person's skills and profile", async () => {
    const person = {
      id: "u1", username: "ali", displayName: "علی کارشناس", orgUnitName: "شعبهٔ ونک",
      skills: [{ skillId: "s1", code: "credit", name: "تحلیل اعتبار", level: 4 }], capacity: 6, workDays: [0, 1, 2, 3, 4], workStart: "07:30", workEnd: "15:30",
    };
    const calls = fakeApi({
      "GET /admin/skills": () => [{ id: "s1", code: "credit", name: "تحلیل اعتبار", people: 1 }, { id: "s2", code: "english", name: "زبان انگلیسی", people: 0 }],
      "GET /admin/skills/people": () => ({ items: [person], total: 1, page: 1, pageSize: 30 }),
      "GET /admin/skills/people/u1": () => ({ ...person, skills: [{ skillId: "s1", code: "credit", name: "تحلیل اعتبار", level: 4, note: "دوره دیده" }] }),
      "PUT /admin/skills/people/u1": () => ({ ok: true }),
    });
    const page = await renderRoutes([{ path: "/admin/skills", element: <SkillsPage /> }], "/admin/skills");
    await waitFor(() => !!page.div.querySelector('tr[data-row-key="u1"]'), "the person");
    const row = page.div.querySelector<HTMLElement>('tr[data-row-key="u1"]')!;
    expect(row.textContent).toContain("تحلیل اعتبار: پیشرفته");
    expect(row.textContent).toContain("۰۷:۳۰ تا ۱۵:۳۰");
    await click(button(row, "ویرایش"));
    await waitFor(() => !!document.querySelector<HTMLInputElement>(".ant-drawer input[value='دوره دیده']"), "the drawer with the person's skills");
    await click(button(document.querySelector(".ant-drawer")!, "ذخیره"));
    await waitFor(() => calls.some((c) => c.method === "PUT"), "the save");
    expect(calls.find((c) => c.method === "PUT")!.body).toEqual({
      skills: [{ skillId: "s1", level: 4, note: "دوره دیده" }], capacity: 6, workDays: [0, 1, 2, 3, 4], workStart: "07:30", workEnd: "15:30",
    });
    await page.unmount();
  }, 30_000);
});
