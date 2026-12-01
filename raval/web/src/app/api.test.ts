import { describe, expect, it } from "vitest";
import { statusMessage } from "./api";

describe("statusMessage", () => {
  it("explains a refused burst instead of «خطای 429»", () => {
    expect(statusMessage(429)).toBe("درخواست‌ها بیش از حد است؛ کمی بعد دوباره تلاش کنید.");
  });

  it("writes other statuses with Persian digits", () => {
    expect(statusMessage(418)).toBe("خطای ۴۱۸");
    expect(statusMessage(502)).toBe("سرور در دسترس نیست.");
  });
});
