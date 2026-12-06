// Browser side of the validation parity: the same cases as server tests/Raval.Tests/Forms/FormValidatorTests.cs must give the same answers.
// Run: npx vitest run --dir src/components/forms
import { describe, expect, it } from "vitest";
import { applyCalcs, exprScope, fieldMode, validateForm } from "@/components/forms/FormRenderer";
import { filledBy, type FieldComponent, type FormSchema } from "@/components/forms/schema";

const S = (json: string) => JSON.parse(json) as FormSchema;

describe("parity with the server's FormValidator", () => {
  it("required and Iranian validators", () => {
    const s = S(`{"components":[
      {"type":"text","key":"name","label":"نام","required":true},
      {"type":"nationalCode","key":"nc","label":"کد ملی"},
      {"type":"legalId","key":"lid","label":"شناسهٔ ملی"},
      {"type":"sheba","key":"sheba","label":"شبا"},
      {"type":"card","key":"card","label":"کارت"},
      {"type":"mobile","key":"mobile","label":"همراه"},
      {"type":"postalCode","key":"postal","label":"کد پستی"},
      {"type":"email","key":"email","label":"ایمیل"},
      {"type":"phone","key":"phone","label":"تلفن"},
      {"type":"date","key":"day","label":"تاریخ"},
      {"type":"time","key":"at","label":"ساعت"},
      {"type":"number","key":"n","label":"عدد"}]}`);
    expect(validateForm(s, { nc: "0499370898", lid: "10101234567", sheba: "IR820540102680020817909001", card: "6037991234567890", mobile: "0912123456",
      postal: "0123456789", email: "a@b", phone: "12", day: "2026-13-01", at: "25:00", n: "abc" })).toEqual({
      name: "«نام» لازم است.", nc: "کد ملی درست نیست.", lid: "شناسهٔ ملی درست نیست.", sheba: "شمارهٔ شبا درست نیست.", card: "شمارهٔ کارت درست نیست.",
      mobile: "شمارهٔ همراه درست نیست.", postal: "کد پستی درست نیست.", email: "ایمیل درست نیست.", phone: "شمارهٔ تلفن درست نیست.",
      day: "تاریخ درست نیست.", at: "ساعت درست نیست.", n: "عدد درست نیست.",
    });
    expect(validateForm(s, { name: "علی", nc: "0499370899", lid: "10100331014", sheba: "IR820540102680020817909002", card: "6219861034529007",
      mobile: "+989121234567", postal: "1193653471", email: "ali@bank.ir", phone: "021-88776655", day: "2026-12-01", at: "09:30", n: "۱۲٬۵۰۰" })).toEqual({});
  });

  it("single-value fields take one value", () => {
    const s = S(`{"components":[
      {"type":"text","key":"name","label":"نام","validation":{"pattern":"^\\\\d{3}$","maxLength":3}},
      {"type":"nationalCode","key":"nc","label":"کد ملی"},
      {"type":"phone","key":"phone","label":"تلفن"},
      {"type":"select","key":"city","label":"شهر","options":[{"value":"thr","label":"تهران"}]},
      {"type":"checkbox","key":"vip","label":"ویژه"},
      {"type":"number","key":"n","label":"عدد"},
      {"type":"date","key":"day","label":"روز"}]}`);
    expect(validateForm(s, { name: { x: 1 }, nc: ["0499370899"], phone: ["02188776655"], city: ["thr"], vip: ["x"], n: [1], day: ["2026-12-01"] })).toEqual({
      name: "مقدار درست نیست.", nc: "کد ملی درست نیست.", phone: "شمارهٔ تلفن درست نیست.", city: "گزینهٔ انتخاب‌شده معتبر نیست.",
      vip: "مقدار درست نیست.", n: "عدد درست نیست.", day: "تاریخ درست نیست.",
    });
    expect(validateForm(s, { name: true }).name).toBe("مقدار درست نیست.");
    // a mistyped Jalali date that overflowed centuries away is no date
    expect(validateForm(s, { day: "2304-07-12" }).day).toBe("تاریخ درست نیست.");
    expect(validateForm(s, { day: "1799-12-31" }).day).toBe("تاریخ درست نیست.");
    expect(validateForm(s, { day: "1925-03-21" }).day).toBeUndefined();
    expect(validateForm(s, { name: "12a" }).name).toBe("قالب مقدار درست نیست.");
    expect(validateForm(s, { name: "123", nc: "0499370899", phone: "02188776655", city: "thr", vip: true, n: 1, day: "2026-12-01" })).toEqual({});
  });

  it("conditions, states and containers", () => {
    const s = S(`{"components":[
      {"type":"checkbox","key":"married","label":"متأهل"},
      {"type":"text","key":"spouse","label":"نام همسر","required":true,"visibleIf":"married"},
      {"type":"number","key":"amount","label":"مبلغ"},
      {"type":"text","key":"reason","label":"دلیل","requiredIf":"amount > 1000"},
      {"type":"text","key":"locked","label":"قفل","required":true,"readOnlyIf":"amount > 5"},
      {"type":"section","key":"extra","visibleIf":"amount > 100","components":[{"type":"text","key":"guarantor","label":"ضامن","required":true}]},
      {"type":"checkbox","key":"agree","label":"قبول دارم","required":true}]}`);
    expect(validateForm(s, { married: false, amount: 50, agree: true })).toEqual({});
    expect(Object.keys(validateForm(s, { married: false, amount: 3, agree: true }))).toEqual(["locked"]);
    const e2 = validateForm(s, { married: true, amount: 2000, agree: false });
    expect(Object.keys(e2).sort()).toEqual(["agree", "guarantor", "reason", "spouse"]);
    expect(e2.agree).toBe("«قبول دارم» لازم است.");
    const states = { spouse: "hidden", guarantor: "readonly", locked: "editable", agree: "readonly", reason: "required" } as const;
    expect(Object.keys(validateForm(s, { married: true, amount: 2000 }, states as any)).sort()).toEqual(["locked", "reason"]);
  });

  it("rules", () => {
    const s = S(`{"components":[
      {"type":"number","key":"age","label":"سن","validation":{"min":18,"max":65}},
      {"type":"text","key":"code","label":"کد","validation":{"minLength":3,"maxLength":5,"pattern":"^[A-Z]+\\\\d*$","patternMessage":"با حرف بزرگ شروع شود."}},
      {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"},{"value":"c","label":"ج"}],"validation":{"min":2}},
      {"type":"currency","key":"loan","label":"وام","validation":{"expr":"value <= age * 1000000","exprMessage":"وام بیش از سقف است."}},
      {"type":"select","key":"city","label":"شهر","options":[{"value":"thr","label":"تهران"}]}]}`);
    expect(validateForm(s, { age: "۱۷", code: "ab", tags: ["a"], loan: 30000000, city: "shz" })).toEqual({
      age: "حداقل ۱۸ است.", code: "دست‌کم ۳ نویسه لازم است.", tags: "دست‌کم ۲ مورد انتخاب کنید.", loan: "وام بیش از سقف است.", city: "گزینهٔ انتخاب‌شده معتبر نیست.",
    });
    expect(validateForm(s, { age: 70, code: "abc", tags: ["a", "x"] })).toEqual({ age: "حداکثر ۶۵ است.", code: "با حرف بزرگ شروع شود.", tags: "گزینهٔ انتخاب‌شده معتبر نیست." });
    expect(validateForm(s, { age: 30, code: "AB12", tags: ["a", "c"], loan: 30000000, city: "thr" })).toEqual({});
  });

  it("calculations and grids", () => {
    const s = S(`{"components":[
      {"type":"text","key":"first","label":"نام"},{"type":"text","key":"last","label":"نام خانوادگی"},
      {"type":"calc","key":"full","label":"نام کامل","calc":"first + ' ' + last"},
      {"type":"currency","key":"amount","label":"مبلغ"},{"type":"percent","key":"rate","label":"نرخ"},
      {"type":"calc","key":"fee","label":"کارمزد","calc":"round(amount * rate / 100)"},
      {"type":"calc","key":"total","label":"جمع","calc":"amount + fee"},
      {"type":"calc","key":"managerName","label":"مدیر","calc":"manager.name"},
      {"type":"user","key":"manager","label":"مدیر"},
      {"type":"grid","key":"items","label":"اقلام","minRows":1,"maxRows":3,"components":[
        {"type":"text","key":"title","label":"شرح","required":true},{"type":"number","key":"qty","label":"تعداد"},
        {"type":"currency","key":"price","label":"قیمت"},{"type":"calc","key":"line","label":"جمع ردیف","calc":"qty * price"}]}]}`);
    const d = applyCalcs(s, { first: "علی", amount: 1000000, rate: 2.5, items: [{ title: "میز", qty: 2, price: 500 }, { title: "صندلی", qty: 4, price: 100 }] });
    expect(d.full).toBe("علی ");
    expect(d.fee).toBe(25000);
    expect(d.total).toBe(1025000);
    expect(d.managerName ?? null).toBeNull(); // the browser leaves "no value" out of the object; JSON sends it as missing, the server stores null
    expect(d.items.map((r: any) => r.line)).toEqual([1000, 400]);
    expect(validateForm(s, { items: [{ qty: 1 }] }).items).toBe("ردیف ۱: «شرح» لازم است.");
    expect(validateForm(s, { items: [] }).items).toBe("دست‌کم ۱ ردیف لازم است."); // a minimum holds on an empty grid, required or not
    expect(validateForm(s, { items: [{ title: "a" }, { title: "b" }, { title: "c" }, { title: "d" }] }).items).toBe("حداکثر ۳ ردیف مجاز است.");
    expect(validateForm(s, { items: [{ title: "a", qty: "x" }] }).items).toBe("ردیف ۱: عدد درست نیست.");
  });

  it("text helpers read values as the server does", () => {
    const s = S(`{"components":[
      {"type":"hidden","key":"ref"},
      {"type":"number","key":"n","label":"عدد"},
      {"type":"user","key":"manager","label":"مدیر"},
      {"type":"multiselect","key":"tags","label":"برچسب‌ها","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"}]},
      {"type":"calc","key":"code","label":"کد","calc":"upper(ref)"},
      {"type":"calc","key":"note","label":"یادداشت","calc":"trim(n)"},
      {"type":"calc","key":"isNew","label":"تازه","calc":"iif(contains(ref, 'n'), 'yes', 'no')"},
      {"type":"calc","key":"boss","label":"مدیر","calc":"lower(manager.name) + faDigits(n)"},
      {"type":"calc","key":"refLength","label":"طول","calc":"len(trim(ref))"},
      {"type":"calc","key":"tagText","label":"برچسب‌ها","calc":"toText(tags)"},
      {"type":"text","key":"title","label":"عنوان","visibleIf":"!startsWith(ref, 'n')"}]}`);
    const title = s.components.find((c) => c.key === "title") as FieldComponent;
    const d = applyCalcs(s, {});
    expect([d.code, d.note, d.isNew, d.boss, d.refLength, d.tagText]).toEqual(["", "", "no", "", 0, ""]);
    expect(fieldMode(title, exprScope(s, d)).visible).toBe(true);
    const full = applyCalcs(s, { ref: "new-7", n: 12, tags: ["a", "b"] });
    expect([full.code, full.note, full.isNew, full.boss, full.tagText]).toEqual(["NEW-7", "12", "yes", "۱۲", "a,b"]);
    expect(fieldMode(title, exprScope(s, full)).visible).toBe(false);
  });

  // a designer's minimum number of rows or items holds when the value is empty too, not only when «required» is ticked
  it("minimum items hold on empty values", () => {
    const s = S(`{"components":[
      {"type":"checkbox","key":"guaranteed","label":"ضمانت دارد"},
      {"type":"grid","key":"guarantors","label":"ضامن‌ها","minRows":2,"visibleIf":"guaranteed","components":[
        {"type":"text","key":"name","label":"نام"},
        {"type":"checkboxes","key":"docs","label":"مدارک","options":[{"value":"id","label":"شناسنامه"},{"value":"pay","label":"فیش"}],"validation":{"min":1}}]},
      {"type":"multiselect","key":"tags","label":"برچسب","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"}],"validation":{"min":2}},
      {"type":"users","key":"reviewers","label":"بازبین‌ها","validation":{"min":1}},
      {"type":"files","key":"scans","label":"اسکن‌ها","validation":{"min":1}},
      {"type":"grid","key":"notes","label":"یادداشت‌ها","validation":{"min":1},"components":[{"type":"text","key":"t","label":"متن"}]},
      {"type":"grid","key":"free","label":"آزاد","components":[{"type":"text","key":"t","label":"متن"}]},
      {"type":"multiselect","key":"zero","label":"صفر","options":[{"value":"a","label":"الف"}],"validation":{"min":0,"max":1}},
      {"type":"users","key":"locked","label":"قفل","validation":{"min":1},"readOnlyIf":"true"}]}`);
    for (const data of [{ guaranteed: true }, { guaranteed: true, guarantors: [], tags: [], reviewers: null, scans: [], notes: [], free: [], zero: [] }]) {
      // no minimum, a zero minimum, a read-only field: no error
      expect(validateForm(s, data)).toEqual({
        guarantors: "دست‌کم ۲ ردیف لازم است.", tags: "دست‌کم ۲ مورد انتخاب کنید.", reviewers: "دست‌کم ۱ مورد انتخاب کنید.",
        scans: "دست‌کم ۱ مورد انتخاب کنید.", notes: "دست‌کم ۱ مورد انتخاب کنید.",
      });
    }
    // a hidden grid is not checked; a row's cell keeps its own minimum
    expect(validateForm(s, { guaranteed: false }).guarantors).toBeUndefined();
    expect(validateForm(s, { guaranteed: true, guarantors: [{ name: "الف", docs: ["id"] }, { name: "ب" }] }).guarantors).toBe("ردیف ۲: دست‌کم ۱ مورد انتخاب کنید.");
    expect(validateForm(s, {
      guaranteed: true, guarantors: [{ name: "الف", docs: ["id"] }, { name: "ب", docs: ["pay"] }], tags: ["a", "b"],
      reviewers: [{ id: "0197a5a4-2d3a-7000-8000-000000000001", name: "x" }], scans: [{ id: "0197a5a4-2d3a-7000-8000-000000000002", name: "a.pdf" }], notes: [{ t: "x" }],
    })).toEqual({});
  });

  // FormValidatorTests.FractionalRowLimitsCountAsInTheBrowser
  it("a row limit that is not a whole number counts whole rows, as on the server", () => {
    const s = S(`{"components":[
      {"type":"grid","key":"g","label":"ضامن‌ها","minRows":0.5,"maxRows":2.5,"components":[{"type":"text","key":"n","label":"نام"}]},
      {"type":"grid","key":"h","label":"اقلام","minRows":"1.5","components":[{"type":"text","key":"n","label":"نام"}]}]}`);
    expect(validateForm(s, {})).toEqual({ g: "دست‌کم ۱ ردیف لازم است.", h: "دست‌کم ۲ ردیف لازم است." });
    expect(validateForm(s, { g: [{ n: "a" }], h: [{ n: "a" }] })).toEqual({ h: "دست‌کم ۲ ردیف لازم است." });
    expect(validateForm(s, { g: [{ n: "a" }, { n: "b" }, { n: "c" }], h: [{ n: "a" }, { n: "b" }] })).toEqual({ g: "حداکثر ۲ ردیف مجاز است." });
  });

  it("lookups of several records and the fields lookups fill", () => {
    const s = S(`{"components":[
      {"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"type":"form","formKey":"c","valueField":"code","labelField":"name"},"fill":{"customerName":"name"}},
      {"type":"text","key":"customerName","label":"نام مشتری","required":true},
      {"type":"lookup","key":"items","label":"کالاها","multiple":true,"validation":{"min":1,"max":2},"optionsSource":{"type":"form","formKey":"p","valueField":"code","labelField":"name"}},
      {"type":"calc","key":"n","label":"تعداد","calc":"len(items)"}]}`);
    const scope = exprScope(s, {});
    const field = (key: string) => s.components.find((c) => c.key === key) as FieldComponent;
    expect(filledBy(s)).toEqual(new Map([["customerName", "customer"]]));
    expect(fieldMode(field("customerName"), scope, undefined, false, true, filledBy(s).has("customerName"))).toEqual({ visible: true, required: false, readOnly: true });
    expect(fieldMode(field("customer"), scope)).toEqual({ visible: true, required: false, readOnly: false });
    expect(scope.items).toEqual([]);
    expect(scope.customer).toBeNull();
    expect(validateForm(s, {})).toEqual({ items: "دست‌کم ۱ مورد انتخاب کنید." });
    expect(validateForm(s, { items: [{ value: "a" }, { value: "b" }, { value: "c" }] }).items).toBe("حداکثر ۲ مورد مجاز است.");
    expect(validateForm(s, { items: [["a"]] }).items).toBe("مقدار درست نیست.");
    expect(validateForm(s, { items: [{ value: "a" }], customer: [{ value: "x" }] }).customer).toBe("مقدار درست نیست.");
    expect(validateForm(s, { items: [{ value: "a" }, { value: "b" }], customer: { value: "x" } })).toEqual({});
    expect(applyCalcs(s, { items: [{ value: "a" }, { value: "b" }] }).n).toBe(2);
  });
});
