// «امنیت و ورود»: the password policy (banned words, history, minimum age, expiry warning, lower case) and the address
// allow list are sent as the server reads them; API tokens need a scope, take their networks and are rotated.
// Run: npx vitest run src/modules/admin/pages/Security.test.tsx
import { act } from "react";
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

  it("keeps the network rules, adds one for every administrator, and refuses a network it cannot read", async () => {
    let saved: any = null;
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => me,
      "GET /admin/settings/security": () => ({
        ...security(),
        networkRules: [{ name: "شعبه‌ها", principalType: "group", principalId: "g1", principalName: "کارکنان شعب", networks: ["10.30.0.0/16"] }],
      }),
      "PUT /admin/settings/security": (body) => (saved = body),
      "GET /admin/settings/identity": () => ({ accessRequestsEnabled: true, apiTokenDefaultDays: 90, apiTokenMaxDays: 365 }),
      "GET /directory/search": () => [],
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security");
    await waitFor(() => !!page.div.querySelector("textarea#networkRules_0_networks"), "the rule kept");
    expect(page.div.querySelector<HTMLInputElement>("input#networkRules_0_name")!.value).toBe("شعبه‌ها");
    expect(page.div.textContent).toContain("کارکنان شعب");

    await click(button(page.div, "افزودن قاعده"));
    await waitFor(() => !!page.div.querySelector("input#networkRules_1_name"), "the new rule");
    typeInto(page.div.querySelector<HTMLInputElement>("input#networkRules_1_name")!, "مدیران از واحد امنیت");
    typeInto(page.div.querySelector<HTMLTextAreaElement>("textarea#networkRules_1_networks")!, "10.20.0.0/16\n10.1/16");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => page.div.textContent!.includes("نشانی یا بازهٔ شبکهٔ نامعتبر: 10.1/16"), "the unreadable network");
    expect(saved).toBeNull();

    typeInto(page.div.querySelector<HTMLTextAreaElement>("textarea#networkRules_1_networks")!, "10.20.0.0/16\n ۱۰.۲۰.۵.۷ ");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => saved !== null, "the save");
    expect(saved.networkRules).toEqual([
      { name: "شعبه‌ها", principalType: "group", principalId: "g1", principalName: "کارکنان شعب", networks: ["10.30.0.0/16"] },
      { name: "مدیران از واحد امنیت", principalType: "admins", principalId: null, principalName: null, networks: ["10.20.0.0/16", "۱۰.۲۰.۵.۷"] },
    ]);
    await page.unmount();
  });
});

/** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
async function pick(select: Element, label: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
  await waitFor(() => !!option(), `the option «${label}»`);
  await click(option()!);
}

function directory() {
  return {
    enabled: true, host: "dc1.bank.local", port: 389, security: "none", validateCertificate: true, allowInsecureConnection: false,
    fallbackHosts: ["dc2.bank.local"], bindDn: "CN=svc-raval,OU=Service,DC=bank,DC=local", bindPassword: "••••••••", baseDn: "DC=bank,DC=local",
    userFilter: "(&(objectCategory=person)(objectClass=user))", groupFilter: "(objectClass=group)", attributes: { username: "sAMAccountName" },
    importGroups: false, groupMappings: [], mapDepartments: true, unitMappings: [], defaultUnitId: null, createUsersOnLogin: true,
    syncEnabled: false, syncIntervalMinutes: 360, disableMissingUsers: true, ssoEnabled: false, timeoutSeconds: 15,
  };
}

describe("the directory connection", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("is saved unprotected only when acknowledged, keeps the fallback controllers and moves the port with the protocol", async () => {
    let saved: any = null;
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => me,
      "GET /admin/settings/directory": () => directory(),
      "PUT /admin/settings/directory": (body) => (saved = body),
      "GET /admin/directory/status": () => ({
        enabled: true, insecure: true, insecureAcknowledged: false, servers: ["dc1.bank.local:389", "dc2.bank.local:389"],
        failing: [{ server: "dc2.bank.local:389", at: "2026-12-05T08:00:00Z", reason: "connection timed out" }],
        users: 4, activeUsers: 3, groups: 0, lastRun: null,
      }),
      "GET /admin/directory/runs": () => [],
      "GET /admin/groups": () => ({ items: [], total: 0 }),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security?tab=directory");
    await waitFor(() => page.div.querySelector<HTMLInputElement>("input#host")?.value === "dc1.bank.local", "the stored connection");
    // the page says the stored connection is not protected, and which controller rests
    expect(page.div.textContent).toContain("اتصال به سرور دامنه امن نیست");
    expect(page.div.textContent).toContain("dc2.bank.local:389");
    expect(page.div.textContent).toContain("connection timed out");

    // plain LDAP stored before the rule: not saved again until someone acknowledges it
    expect(page.div.querySelector("input#allowInsecureConnection")).not.toBeNull();
    await click(button(page.div, "ذخیره"));
    await waitFor(() => page.div.textContent!.includes("اتصال ناامن فقط با این تأیید ذخیره می‌شود."), "the acknowledgement asked for");
    expect(saved).toBeNull();

    // LDAPS: the port follows, the acknowledgement goes, the fallback controllers stay
    await pick(page.div.querySelector("#security")!.closest(".ant-select")!, "LDAPS (636)");
    await waitFor(() => !page.div.querySelector("input#allowInsecureConnection"), "no acknowledgement for a protected connection");
    expect(page.div.querySelector<HTMLInputElement>("input#port")!.value).toBe("636");
    await click(button(page.div, "ذخیره"));
    await waitFor(() => saved !== null, "the save");
    expect(saved).toMatchObject({ security: "ldaps", port: 636, validateCertificate: true, allowInsecureConnection: false, fallbackHosts: ["dc2.bank.local"] });

    // a test lab's certificate that is not checked: saved with the acknowledgement
    saved = null;
    await click(page.div.querySelector<HTMLInputElement>("input#validateCertificate")!);
    await waitFor(() => !!page.div.querySelector("input#allowInsecureConnection"), "the acknowledgement");
    await click(page.div.querySelector<HTMLInputElement>("input#allowInsecureConnection")!);
    await click(button(page.div, "ذخیره"));
    await waitFor(() => saved !== null, "the second save");
    expect(saved).toMatchObject({ security: "ldaps", validateCertificate: false, allowInsecureConnection: true });
    await page.unmount();
  });
});

const secretShown = (value: string) => [...document.querySelectorAll<HTMLInputElement>(".ant-modal input")].some((i) => i.value === value);

describe("API tokens", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("need a scope, send their networks as a list, and get a new key when rotated", async () => {
    const created: any[] = [];
    const calls = fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => ({ ...me, permissions: ["manage_security", "integrations"] }),
      "GET /admin/api-tokens/scopes": () => [{ code: "reports", name: "گزارش‌ها", description: "گزارش و داشبورد" }],
      "GET /admin/api-tokens": () => [
        { id: "t1", name: "گزارش شبانه", userName: "مدیر امنیت", scopes: ["reports"], allowedNetworks: ["10.20.0.0/16"], mfaVerified: true, expiresAt: "2026-12-20T08:00:00Z", state: "active" },
        { id: "t2", name: "قدیمی", userName: "مدیر امنیت", scopes: [], allowedNetworks: [], mfaVerified: false, expiresAt: "2027-01-20T08:00:00Z", state: "active" },
      ],
      "POST /admin/api-tokens": (body) => { created.push(body); return { id: "t3", token: "rv_made" }; },
      "POST /admin/api-tokens/t1/rotate": () => ({ id: "t4", token: "rv_rotated" }),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security?tab=tokens");
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 2, "the two tokens");

    typeInto(page.div.querySelector<HTMLInputElement>("input#name")!, "همگام‌سازی");
    await click(button(page.div, "ساخت توکن"));
    await waitFor(() => page.div.textContent!.includes("دست‌کم یک دامنه انتخاب کنید"), "the scope rule");
    expect(created).toHaveLength(0);

    await pick(page.div.querySelector("#scopes")!.closest(".ant-select")!, "گزارش‌ها — گزارش و داشبورد");
    typeInto(page.div.querySelector<HTMLTextAreaElement>("textarea#allowedNetworks")!, "10.20.0.0/16\n 10.30.1.7 ");
    await click(button(page.div, "ساخت توکن"));
    await waitFor(() => created.length === 1 && secretShown("rv_made"), "the new token shown once");
    expect(created[0]).toMatchObject({ name: "همگام‌سازی", scopes: ["reports"], allowedNetworks: ["10.20.0.0/16", "10.30.1.7"] });

    // a token without scopes reaches nothing: it says so, and is made anew rather than given a new key
    const rows = [...page.div.querySelectorAll<HTMLElement>(".ant-table-tbody tr.ant-table-row")];
    expect(rows[1].textContent).toContain("بی‌دامنه");
    expect(rows[1].textContent).not.toContain("کلید تازه");
    await click(button(rows[0], "کلید تازه"));
    await waitFor(() => !!document.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
    await click(document.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
    await waitFor(() => secretShown("rv_rotated"), "the new key shown once");
    expect(calls.some((c) => c.method === "POST" && c.path === "/admin/api-tokens/t1/rotate")).toBe(true);
    await page.unmount();
  });
});
