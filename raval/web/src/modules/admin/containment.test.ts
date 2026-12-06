import { describe, expect, it } from "vitest";
import { canActOn } from "./containment";

describe("canActOn", () => {
  const security = { isSystemAdmin: false, permissions: ["manage_users", "manage_security", "reset_passwords", "directory"] };

  it("lets a system administrator act on anyone", () => {
    expect(canActOn({ isSystemAdmin: true, permissions: [] }, { isSystemAdmin: true, globalPermissions: ["manage_system"] })).toBe(true);
  });

  it("keeps everyone else off a system administrator's account", () => {
    expect(canActOn(security, { isSystemAdmin: true, globalPermissions: [] })).toBe(false);
  });

  it("allows accounts whose global permissions the viewer holds too", () => {
    expect(canActOn(security, { globalPermissions: ["reset_passwords", "directory"] })).toBe(true);
    expect(canActOn(security, {})).toBe(true);
  });

  it("refuses accounts holding a global permission the viewer lacks", () => {
    expect(canActOn(security, { globalPermissions: ["manage_ai", "directory"] })).toBe(false);
  });
});
