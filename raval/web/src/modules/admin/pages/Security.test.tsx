// «امنیت و ورود ← سیاست امنیتی»: the password policy (banned words, history, minimum age, expiry warning, lower case) and
// the address allow list are sent as the server reads them. Run: npx vitest run src/modules/admin/pages/Security.test.tsx
import { afterEach, describe, expect, it, vi } from "vitest";
import { AuthProvider, type Me } from "@/app/auth";
import SecurityPage from "./Security";
import { button, click, fakeApi, renderRoutes, typeInto, waitFor } from "@/modules/process/testing";

vi.mock("@/app/live", () => ({ useLiveEvent: () => {} }));

const meta = { app: { name: "روال", nameEn: "Raval", tagline: "", version: "1.0.0" }, org: { name: "بانک نمونه" }, firstRun: false, directory: false, sso: false };
const me: Me = {
  user: { id: "u1", username: "sec", displayName: "مدیر امنیت", isSystemAdmin: false, mfaEnabled: true, mustChangePassword: false, source: "local" },
  mfaPassed: true, permissions: ["manage_security"], org: { name: "بانک نمونه" }, app: { name: "روال", nameEn: "Raval", version: "1.0.0" },
};

function security() {
  return {
    passwordMinLength: 10, passwordRequireUpper: false, passwordRequireLower: false, passwordRequireDigit: true, passwordRequireSymbol: false,
    passwordMaxAgeDays: 90, passwordMinAgeDays: 0, passwordHistoryCount: 5, passwordExpiryWarningDays: 14, passwordBannedWords: ["mellat"],
    lockoutThreshold: 5, lockoutMinutes: 15, sessionIdleMinutes: 60, sessionMaxHours: 12, maxSessionsPerUser: 5, mfaRequired: "none",
    separationOfDuties: false, ipAllowList: ["10.0.0.0/8"], allowLocalLogin: true, makerChecker: true,
  };
}

describe("the security policy", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("sends the banned words and the allowed addresses as lists, with the password rules", async () => {
    let saved: any = null;
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => me,
      "GET /admin/settings/security": () => security(),
      "PUT /admin/settings/security": (body) => (saved = body),
      "GET /admin/settings/identity": () => ({ accessRequestsEnabled: true, apiTokenDefaultDays: 90, apiTokenMaxDays: 365 }),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security");
    await waitFor(() => !!page.div.querySelector("textarea#passwordBannedWords"), "the policy form");
    expect(page.div.querySelector<HTMLTextAreaElement>("textarea#passwordBannedWords")!.value).toBe("mellat");

    typeInto(page.div.querySelector<HTMLTextAreaElement>("textarea#passwordBannedWords")!, "mellat\nملت ،  sepah\n\n");
    typeInto(page.div.querySelector<HTMLInputElement>("input#passwordHistoryCount")!, "8");
    await click(page.div.querySelector<HTMLInputElement>("input#passwordRequireLower")!);
    await click(button(page.div, "ذخیره"));
    await waitFor(() => saved !== null, "the save");
    expect(saved.passwordBannedWords).toEqual(["mellat", "ملت", "sepah"]);
    expect(saved.ipAllowList).toEqual(["10.0.0.0/8"]);
    expect(saved.passwordHistoryCount).toBe(8);
    expect(saved.passwordRequireLower).toBe(true);
    await page.unmount();
  });
});
