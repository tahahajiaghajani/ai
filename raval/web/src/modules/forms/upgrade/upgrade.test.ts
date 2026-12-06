// What the record page and the bulk menu decide before a record moves to the current version of its form: which fields a
// dropped field's value may go into, the mapping and the values sent, what the dialog lets the person change, and the
// Persian the pages show. Run: npx vitest run src/modules/forms/upgrade
import { describe, expect, it } from "vitest";
import { actionText, bulkBody } from "../bulk/bulk";
import {
  conflictText, mappingOf, moveStates, targetsFor, upgradeNote, valuesOf, VERSION_CHANGED, versionList, versionsText, type VersionField,
} from "./upgrade";

const f = (key: string, family = "value", extra: Partial<VersionField & { editable: boolean; computed: boolean }> = {}) =>
  ({ key, label: key, type: "text", family, ...extra });

describe("targets of a mapping", () => {
  const added = [f("description"), f("phone"), f("owner", "people"), f("secret", "value", { sensitive: true }), f("total", "value", { computed: true }),
    f("locked", "value", { editable: false })];

  it("offers fields of the same kind the person gives, each for one field only", () => {
    expect(targetsFor(f("note"), added, {}).map((x) => x.key)).toEqual(["description", "phone", "secret"]);
    expect(targetsFor(f("manager", "people"), added, {}).map((x) => x.key)).toEqual(["owner"]);
    // taken by another field: not offered; the field's own choice stays offered
    expect(targetsFor(f("note"), added, { memo: "description", note: "phone" }).map((x) => x.key)).toEqual(["phone", "secret"]);
  });

  it("takes a sensitive value only into a sensitive field", () => {
    expect(targetsFor(f("nid", "value", { sensitive: true }), added, {}).map((x) => x.key)).toEqual(["secret"]);
  });

  it("takes a value masked whole only into a field masked whole, never one showing its last four characters", () => {
    const masks = [...added, f("hidden4", "value", { sensitive: true, maskAll: true })];
    expect(targetsFor(f("pin", "value", { sensitive: true, maskAll: true }), masks, {}).map((x) => x.key)).toEqual(["hidden4"]);
    // a value its version showed the last four characters of may go into either
    expect(targetsFor(f("nid", "value", { sensitive: true }), masks, {}).map((x) => x.key)).toEqual(["secret", "hidden4"]);
  });

  it("sends the pairs chosen and the values given to fields no pair fills", () => {
    const mapping = mappingOf({ note: "description", memo: undefined, tel: "phone" });
    expect(mapping).toEqual([{ from: "note", to: "description" }, { from: "tel", to: "phone" }]);
    const values = valuesOf({ description: "shown only", phone: "", channel: "web", total: 5, locked: "x", hiddenOne: "y", empty: [] },
      [f("description"), f("phone"), f("channel"), f("total", "value", { computed: true }), f("locked", "value", { editable: false }), f("hiddenOne"), f("empty")],
      mapping, { hiddenOne: "hidden" });
    expect(values).toEqual({ channel: "web" });
  });
});

describe("the move dialog's form", () => {
  it("lets the person give values only to the fields the current version added, as their access allows", () => {
    const states = moveStates(["name", "description", "channel", "salary", "code"],
      [f("description"), f("channel"), f("salary"), f("code")], [{ from: "note", to: "description" }], { salary: "hidden", code: "readonly", name: "editable" });
    expect(states).toEqual({ name: "readonly", description: "readonly", channel: "editable", salary: "hidden", code: "readonly" });
  });
});

describe("the words of the pages", () => {
  it("counts records by version and names versions", () => {
    expect(versionsText([{ version: 1, count: 12 }, { version: 3, count: 2 }])).toBe("۱۲ رکورد با نسخهٔ ۱، ۲ رکورد با نسخهٔ ۳");
    expect(versionList([2])).toBe("نسخهٔ ۲");
    expect(versionList([1, 2, 4])).toBe("نسخه‌های ۱، ۲ و ۴");
  });

  it("tells the record page's reader what an edit does", () => {
    const info = { from: 1, to: 3, canMove: true, onEdit: true };
    expect(upgradeNote(info, false, false)).toBe("این رکورد با نسخهٔ ۱ فرم ثبت شده است؛ نسخهٔ فعلی ۳ است. با ویرایش، رکورد به نسخهٔ فعلی منتقل می‌شود.");
    expect(upgradeNote({ ...info, onEdit: false }, false, false)).toBe("این رکورد با نسخهٔ ۱ فرم ثبت شده است؛ نسخهٔ فعلی ۳ است.");
    expect(upgradeNote(info, true, true)).toContain("با ذخیره، رکورد به نسخهٔ فعلی منتقل می‌شود.");
    expect(upgradeNote(info, true, false)).not.toContain("منتقل");
    expect(conflictText(VERSION_CHANGED)).toContain("نسخهٔ تازه‌تری از فرم");
    expect(conflictText("conflict")).toContain("شخص دیگری");
  });
});

describe("a bulk move", () => {
  it("sends the mapping and the values with the records chosen, and reads as a move", () => {
    const body = bulkBody({ kind: "ids", records: [{ id: "r1", version: 2 }] }, "upgrade",
      { mapping: [{ from: "note", to: "description" }], values: { channel: "branch" } });
    expect(body).toEqual({ action: "upgrade", records: [{ id: "r1", version: 2 }], mapping: [{ from: "note", to: "description" }], values: { channel: "branch" } });
    expect(bulkBody({ kind: "query", query: { filter: null }, count: 3 }, "upgrade", { mapping: [], values: {} }))
      .toEqual({ action: "upgrade", query: { filter: null } });
    expect(actionText({ action: "upgrade", changes: [{ key: "$formVersion", label: "نسخهٔ فرم", value: "۳" }] })).toBe("انتقال به نسخهٔ ۳ فرم");
    expect(actionText({ action: "upgrade", changes: [] })).toBe("انتقال به نسخهٔ فعلی فرم");
  });
});
