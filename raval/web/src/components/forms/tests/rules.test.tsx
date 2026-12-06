// Validation over other records and systems in the browser (server: tests/Raval.Tests/Forms/FormsApiTests.Rules.cs): the
// designer's quick checks of unique combinations, named checks and inquiries (the messages FormLinter gives at publish), the
// fields a check may read, the editors of the form's settings, and a form-level error of the server above the form.
// Run: npx vitest run src/components/forms/tests/rules.test.tsx
import { act, useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";
import { FormRenderer } from "@/components/forms/FormRenderer";
import type { FormSchema, Inquiry, RecordCheck } from "@/components/forms/schema";
import { inquiryPlaceholders, quickLint } from "@/modules/forms/designer/lint";
import { checkFields, ChecksEditor, conditionFieldsOf, InquiriesEditor } from "@/modules/forms/designer/RulesEditors";

afterEach(() => {
  document.body.innerHTML = "";
  vi.unstubAllGlobals();
});

const lint = (schema: FormSchema, severity: "error" | "warning" = "error") =>
  quickLint(schema).filter((i) => i.severity === severity).map((i) => i.message);

describe("the designer's quick checks", () => {
  it("find unique combinations that cannot work", () => {
    const schema: FormSchema = {
      components: [
        { type: "text", key: "a", label: "الف", unique: true, uniqueWith: ["missing", "a", "tags", "branch"] },
        { type: "multiselect", key: "tags", label: "برچسب‌ها", options: [{ value: "x", label: "x" }] },
        { type: "select", key: "branch", label: "شعبه", options: [{ value: "thr", label: "تهران" }] },
        { type: "text", key: "b", label: "ب", uniqueWith: ["a"] },
      ],
    };
    expect(lint(schema)).toEqual(expect.arrayContaining([
      "فیلد «missing» که «الف» با آن یکتا است در این فرم نیست.",
      "«الف» با خودش ترکیب یکتا نمی‌سازد.",
      "«برچسب‌ها» از نوع «چندانتخابی» در ترکیب یکتای «الف» جا نمی‌گیرد.",
    ]));
    expect(lint(schema).some((m) => m.includes("«شعبه»"))).toBe(false);
    expect(lint(schema, "warning")).toContain("«ب» یکتا نیست؛ ترکیب، شرط و پیام یکتایی آن به کار نمی‌رود.");
  });

  it("find named checks that cannot run", () => {
    const messages = lint({
      components: [{ type: "text", key: "customer", label: "مشتری" }, { type: "image", key: "photo", label: "عکس" }],
      settings: {
        checks: [
          { key: "bad key", label: "نادرست", match: [{ field: "code", value: "ghost" }], message: "", min: 3, max: 1 },
          { key: "zero", label: "صفر", min: 0, message: "x" },
          { key: "zero", message: "x", field: "nope" },
          { key: "pic", label: "عکس", match: [{ field: "photo", value: "photo" }], message: "x" },
          { key: "ok", label: "درست", where: "state = «باز»", match: [{ field: "customer", value: "customer" }], message: "x", field: "customer" },
        ],
      },
    });
    expect(messages).toEqual(expect.arrayContaining([
      "بررسی «نادرست»: کلید آن باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد.",
      "بررسی «نادرست»: پیامی که به ثبت‌کننده نشان داده می‌شود لازم است.",
      "بررسی «نادرست»: حداقل تعداد از حداکثر بیشتر است.",
      "بررسی «نادرست»: فیلد «ghost» در این فرم نیست.",
      "بررسی «صفر»: حداقل صفر همیشه برقرار است؛ حداکثر یا حداقل بزرگ‌تری بدهید.",
      "بررسی «zero»: کلید «zero» تکراری است.",                                   // no title: named by its key, as the server does
      "بررسی «zero»: فیلد «nope» که پیام کنار آن نشان داده می‌شود در این فرم نیست.",
      "بررسی «عکس»: «عکس» از نوع «تصویر» با رکوردهای دیگر مقایسه نمی‌شود.",
    ]));
    expect(messages.some((m) => m.startsWith("بررسی «درست»"))).toBe(false);
  });

  it("find inquiries that cannot be made", () => {
    const schema: FormSchema = {
      components: [{ type: "text", key: "nationalCode", label: "کد ملی" }, { type: "file", key: "scan", label: "اسکن" }],
      settings: {
        inquiries: [
          { key: "full", label: "کامل", connection: "", path: "https://esb.bank/shahkar?c={{nationalCode}}", okIf: "", message: "" },
          { key: "odd", label: "عجیب", connection: "esb", method: "POST", path: "x", body: '{"c": {{ nationalCode + 1 }}, "f": {{scan}}, "g": {{ghost}}}',
            okIf: "response.body.ok ==", message: "x", timeoutSeconds: 60, field: "nope" },
          { key: "get", label: "با بدنه", connection: "esb", path: "y?c={{nationalCode}}&k={{secret.key}}", body: "{}", okIf: "response.body.ok && mystery", message: "x" },
        ],
      },
    };
    expect(lint(schema)).toEqual(expect.arrayContaining([
      "استعلام «کامل»: اتصال آن مشخص نیست.",
      "استعلام «کامل»: مسیر آن باید نسبت به نشانی پایهٔ اتصال باشد (مثل shahkar/match?code={{nationalCode}})، نه یک نشانی کامل.",
      "استعلام «کامل»: شرط پذیرش پاسخ لازم است (مثل response.body.matched == true).",
      "استعلام «کامل»: پیامی که با پاسخ ناپذیرفته نشان داده می‌شود لازم است.",
      "استعلام «عجیب»: «{{nationalCode + 1}}» در مسیر یا بدنه فقط کلید یک فیلد (یا secret.نام) می‌پذیرد.",
      "استعلام «عجیب»: «اسکن» از نوع «فایل» به سرویس فرستاده نمی‌شود.",
      "استعلام «عجیب»: «{{ghost}}» فیلد این فرم نیست.",
      "استعلام «عجیب»: مهلت پاسخ باید عدد صحیحی از ۱ تا ۳۰ ثانیه باشد.",
      "استعلام «عجیب»: فیلد «nope» که پیام کنار آن نشان داده می‌شود در این فرم نیست.",
    ]));
    expect(lint(schema).some((m) => m.startsWith("شرط پذیرش استعلام «عجیب»: "))).toBe(true);
    expect(lint(schema).some((m) => m.startsWith("استعلام «با بدنه»"))).toBe(false);   // secret.key is the connection's
    expect(lint(schema, "warning")).toEqual(expect.arrayContaining([
      "استعلام «با بدنه»: بدنه فقط با روش POST فرستاده می‌شود.",
      "شرط پذیرش استعلام «با بدنه» به «mystery» اشاره می‌کند که فیلدی با این کلید نیست.",
    ]));
    expect(inquiryPlaceholders("a/{{nationalCode}}?m={{ mobile.value }}&k={{secret.key}}", '{"x": {{nationalCode}}, "y": {{1+1}}}'))
      .toEqual({ fields: ["nationalCode", "mobile"], other: ["1+1"] });
  });
});

describe("the fields a check reads", () => {
  it("leave out what is sensitive, hidden from anyone or not compared", () => {
    const fields = checkFields({
      components: [
        { type: "text", key: "code", label: "کد" },
        { type: "currency", key: "income", label: "درآمد", sensitive: true },
        { type: "text", key: "note", label: "یادداشت", access: { hiddenFor: [{ type: "everyone" } as any] } },
        { type: "file", key: "scan", label: "اسکن" },
        { type: "select", key: "state", label: "وضعیت", options: [{ value: "open", label: "باز" }] },
      ],
    });
    const filterable = (key: string) => fields.find((f) => f.key === key)?.filterable;
    expect([filterable("code"), filterable("income"), filterable("note"), filterable("scan"), filterable("state"), filterable("$status")])
      .toEqual([true, false, false, false, true, true]);
    expect(fields.find((f) => f.key === "state")?.options).toEqual([{ value: "open", label: "باز" }]);
    // a condition of uniqueness names the form's own fields and its system fields
    const own = conditionFieldsOf({ components: [{ type: "select", key: "state", label: "وضعیت", options: [{ value: "open", label: "باز" }] }, { type: "number", key: "n", label: "عدد" }] });
    expect(own.slice(0, 2)).toEqual([
      { key: "state", label: "وضعیت", type: "select", options: [{ value: "open", label: "باز" }] },
      { key: "n", label: "عدد", type: "number", options: undefined },
    ]);
    expect(own.find((f) => f.key === "$status")?.label).toBe("وضعیت (سامانه)");
  });
});

const form: FormSchema = {
  components: [
    { type: "text", key: "customer", label: "مشتری" },
    { type: "text", key: "nationalCode", label: "کد ملی" },
    { type: "text", key: "mobile", label: "همراه" },
  ],
};

/** Opens an AntD select (mousedown on its root, as a pointer does) unless it is open, and clicks the option with that label. */
async function choose(select: Element, label: string) {
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")]
    .find((o) => o.title === label);
  if (!option()) await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

/** The labels of the options an AntD select offers once opened. */
async function offered(select: Element) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  await waitFor(() => document.querySelectorAll(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option").length > 0, "the options");
  return [...document.querySelectorAll<HTMLElement>(".ant-select-dropdown:not(.ant-select-dropdown-hidden) .ant-select-item-option")].map((o) => o.title);
}

describe("the editors of the form's settings", () => {
  it("offer only the counted form's fields a check may read", async () => {
    fakeApi({
      "GET /forms": () => [{ id: "f2", key: "cust", title: "مشتریان", kind: "list" }],
      "GET /forms/by-key/cust": () => ({
        schema: {
          components: [
            { type: "text", key: "code", label: "کد" },
            { type: "currency", key: "income", label: "درآمد", sensitive: true },
            { type: "text", key: "note", label: "یادداشت", access: { hiddenFor: [{ type: "everyone" }] } },
          ],
        },
      }),
    });
    let last: RecordCheck[] | undefined;
    function Harness() {
      const [checks, setChecks] = useState<RecordCheck[]>([{ key: "known", label: "مشتری ثبت‌شده", form: "cust", match: [{ field: "code", value: "customer" }], min: 1, message: "پیدا نشد." }]);
      return <ChecksEditor schema={form} formKey="req" value={checks} onChange={(v) => { last = v; setChecks(v ?? []); }} />;
    }
    const page = await renderRoutes([{ path: "/", element: <Harness /> }], "/");
    await waitFor(() => page.div.textContent!.includes("کد (code)"), "the counted form's fields");
    const pair = page.div.querySelectorAll(".ant-card .ant-select")[1];                      // the first select is the counted form
    expect(await offered(pair)).toEqual(expect.arrayContaining(["کد (code)", "شماره ($number)"]));
    expect(await offered(pair)).not.toEqual(expect.arrayContaining(["درآمد (income)"]));
    expect((await offered(pair)).some((o) => o.startsWith("یادداشت"))).toBe(false);

    // the message and a new check
    typeInto(page.div.querySelector<HTMLInputElement>('input[placeholder="برای این مشتری درخواست بازی ثبت شده است."]')!, "مشتری با این کد پیدا نشد.");
    await waitFor(() => last?.[0].message === "مشتری با این کد پیدا نشد.", "the message");
    await click(button(page.div, "بررسی"));
    await waitFor(() => last?.length === 2, "a new check");
    expect(last![1].key).toBe("check2");
    await page.unmount();
  });

  it("build an inquiry through a connection, sending the form's fields", async () => {
    const calls = fakeApi({ "GET /process-connections": () => [{ name: "esb", title: "گذرگاه بانک", baseUrl: "https://esb.bank" }] });
    let last: Inquiry[] | undefined;
    function Harness() {
      const [inquiries, setInquiries] = useState<Inquiry[]>([]);
      return <InquiriesEditor schema={form} value={inquiries} onChange={(v) => { last = v; setInquiries(v ?? []); }} />;
    }
    const page = await renderRoutes([{ path: "/", element: <Harness /> }], "/");
    await click(button(page.div, "استعلام"));
    await waitFor(() => last?.length === 1, "a new inquiry");
    expect(calls.find((c) => c.path === "/process-connections")?.query.get("usable")).toBe("true");

    await choose(page.div.querySelector(".ant-card .ant-select")!, "گذرگاه بانک (esb)");
    typeInto(page.div.querySelector<HTMLInputElement>('input[placeholder^="shahkar/match"]')!, "shahkar?code=");
    await waitFor(() => last?.[0].path === "shahkar?code=", "the path");
    await click(button(page.div, "کد ملی"));
    await waitFor(() => last?.[0].path === "shahkar?code={{nationalCode}}", "the field in the path");

    // POST: the field goes into the body
    await click(page.div.querySelector<HTMLInputElement>('input[type="radio"][value="POST"]')!);
    await waitFor(() => last?.[0].method === "POST", "the method");
    await click(button(page.div, "همراه"));
    await waitFor(() => last?.[0].body === "{{mobile}}", "the field in the body");
    await click(page.div.querySelector<HTMLInputElement>('input[type="radio"][value="allow"]')!);
    await waitFor(() => last?.[0].onError === "allow", "saving when the service fails");
    expect(last![0]).toMatchObject({ key: "inquiry1", connection: "esb", method: "POST", path: "shahkar?code={{nationalCode}}", body: "{{mobile}}" });
    await page.unmount();
  });
});

describe("a form-level error of the server", () => {
  it("is shown above the form, a field's beside it", async () => {
    fakeApi({});
    const page = await renderRoutes([{
      path: "/",
      element: <FormRenderer schema={form} value={{ customer: "111" }} errors={{ _: "مشتری با این کد پیدا نشد.", mobile: "کد ملی با شمارهٔ همراه هم‌خوان نیست." }} />,
    }], "/");
    const alert = page.div.querySelector(".ant-alert-error");
    expect(alert?.textContent).toContain("مشتری با این کد پیدا نشد.");
    expect(page.div.querySelector(".ant-form-item-explain-error")?.textContent).toBe("کد ملی با شمارهٔ همراه هم‌خوان نیست.");
    await page.unmount();
  });
});
