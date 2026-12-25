// Report values as people read them: a tile with no value (an average over no rows the person may read) says «—», as fmt
// and the server's PDF tiles do, never «۰ ساعت»; a real zero stays zero. Run: npx vitest run src/modules/reports/format
import { describe, expect, it } from "vitest";
import { fmt, fmtCompact } from "./format";

describe("fmtCompact", () => {
  it("writes no value as «—», in every format", () => {
    for (const format of [undefined, "hours", "days", "currency", "integer", "percent"]) {
      expect(fmtCompact(null, format)).toBe("—");
      expect(fmtCompact(undefined, format)).toBe("—");
      expect(fmtCompact("", format)).toBe("—");
    }
    expect(fmtCompact(null, "hours")).toBe(fmt(null, "hours"));
  });

  it("keeps a real zero and real values", () => {
    expect(fmtCompact(0, "hours")).toBe("۰ ساعت");
    expect(fmtCompact(0)).toBe("۰");
    expect(fmtCompact(33.2, "hours")).toBe("۳۳٫۲ ساعت");
    expect(fmtCompact(9_400_000_000, "currency")).toBe("۹٫۴ میلیارد ریال");
  });
});
