import { describe, expect, it } from "vitest";
import { orgDropMove } from "./orgDrop";

const units = [
  { id: "root", parentId: null, name: "سازمان" },
  { id: "credit", parentId: "root", name: "ادارهٔ کل اعتبارات" },
  { id: "tehran", parentId: "root", name: "منطقهٔ تهران" },
  { id: "fars", parentId: "root", name: "منطقهٔ فارس" },
  { id: "booth", parentId: "credit", name: "باجه ۱" },
];
const byId = new Map(units.map((u) => [u.id, u]));

describe("orgDropMove", () => {
  it("moves onto any sibling, not only the first child (rc-tree adds the index to dropPosition)", () => {
    // what rc-tree reports for a drop onto «منطقهٔ فارس», the third child: dropPosition 2, dropToGap false
    const info = { dragNode: { key: "booth" }, node: { key: "fars", pos: "0-0-2" }, dropToGap: false, dropPosition: 2 };
    expect(orgDropMove(info, byId)).toEqual({ drag: units[4], target: units[3] });
    expect(orgDropMove({ ...info, node: { key: "tehran", pos: "0-0-1" }, dropPosition: 1 }, byId)?.target.id).toBe("tehran");
  });

  it("ignores drops between units and onto the current parent or the unit itself", () => {
    expect(orgDropMove({ dragNode: { key: "booth" }, node: { key: "fars" }, dropToGap: true }, byId)).toBeNull();
    expect(orgDropMove({ dragNode: { key: "booth" }, node: { key: "credit" }, dropToGap: false }, byId)).toBeNull();
    expect(orgDropMove({ dragNode: { key: "booth" }, node: { key: "booth" }, dropToGap: false }, byId)).toBeNull();
  });
});
