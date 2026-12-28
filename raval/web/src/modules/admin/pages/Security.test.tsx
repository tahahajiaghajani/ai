// «امنیت و ورود»: the password policy (banned words, history, minimum age, expiry warning, lower case) and the address
// allow list are sent as the server reads them; API tokens are a service account's, need a scope, take their networks
// and are rotated; emergency
// accounts show whether their password is still sealed, and only a system administrator designates, seals and releases them.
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

  it("are a service account's, need a scope, send their networks as a list, and get a new key when rotated", async () => {
    const created: any[] = [];
    const calls = fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => ({ ...me, permissions: ["manage_security", "integrations"] }),
      "GET /admin/api-tokens/scopes": () => [{ code: "reports", name: "گزارش‌ها", description: "گزارش و داشبورد" }],
      "GET /directory/search": () => [{ type: "user", id: "svc1", name: "سامانهٔ گزارش", detail: "svc.reports" }],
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
    expect(page.div.textContent).toContain("حساب سرویسی را که توکن از آن اوست انتخاب کنید");
    expect(created).toHaveLength(0);

    const account = [...page.div.querySelectorAll(".ant-form-item")].find((i) => i.querySelector("label")?.textContent === "حساب سرویس")!;
    await pickText(account.querySelector(".ant-select")!, "سامانهٔ گزارش");
    await pick(page.div.querySelector("#scopes")!.closest(".ant-select")!, "گزارش‌ها — گزارش و داشبورد");
    typeInto(page.div.querySelector<HTMLTextAreaElement>("textarea#allowedNetworks")!, "10.20.0.0/16\n 10.30.1.7 ");
    await click(button(page.div, "ساخت توکن"));
    await waitFor(() => created.length === 1 && secretShown("rv_made"), "the new token shown once");
    expect(created[0]).toMatchObject({ name: "همگام‌سازی", userId: "svc1", scopes: ["reports"], allowedNetworks: ["10.20.0.0/16", "10.30.1.7"] });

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

/** Confirms the Popconfirm opened last (closed ones stay in the document, hidden). */
async function confirmLast() {
  const open = () => [...document.querySelectorAll<HTMLElement>(".ant-popconfirm")].filter((p) => !p.className.includes("hidden")).pop();
  await waitFor(() => !!open()?.querySelector(".ant-popconfirm-buttons .ant-btn-primary"), "the confirmation");
  await click(open()!.querySelector<HTMLElement>(".ant-popconfirm-buttons .ant-btn-primary")!);
}

/** Opens an AntD select and clicks the option whose text holds the given text (an option labelled by an element has no title). */
async function pickText(select: Element, text: string) {
  await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
  const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.textContent?.includes(text));
  await waitFor(() => !!option(), `the option «${text}»`);
  await click(option()!);
}

function emergency(canManage: boolean) {
  return {
    canManage, sessionMinutes: 60,
    items: [
      { id: "e1", username: "glass1", displayName: "اضطراری یک", status: "active", locked: false, mfaEnabled: true, sealedAt: "2026-12-01T08:00:00Z",
        sealedByName: "مدیر سامانه", usedAt: null, usedSinceSealed: false, openSessions: 0 },
      { id: "e2", username: "glass2", displayName: "اضطراری دو", status: "active", locked: true, mfaEnabled: false, sealedAt: "2026-11-01T08:00:00Z",
        sealedByName: "مدیر سامانه", usedAt: "2026-12-04T08:00:00Z", usedSinceSealed: true, openSessions: 1 },
      { id: "e3", username: "glass3", displayName: "اضطراری سه", status: "active", locked: false, mfaEnabled: false, sealedAt: null,
        sealedByName: null, usedAt: null, usedSinceSealed: false, openSessions: 0 },
    ],
  };
}

describe("emergency access", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("says whether each password is still sealed; a system administrator designates, seals anew (shown once) and releases", async () => {
    const designated: any[] = [];
    const calls = fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => ({ ...me, user: { ...me.user, isSystemAdmin: true } }),
      "GET /admin/emergency": () => emergency(true),
      "GET /directory/search": () => [{ type: "user", id: "u9", name: "نگهبان شب", detail: "night.guard" }],
      "POST /admin/emergency": (body) => { designated.push(body); return { ok: true, tokensRevoked: 0 }; },
      "POST /admin/emergency/e2/seal": () => ({ password: "ABCDE-FGHJK-LMNPQ-RSTUV-WXYZ2", sealedAt: "2026-12-05T08:00:00Z" }),
      "DELETE /admin/emergency/e3": () => ({ ok: true }),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security?tab=emergency");
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 3, "the three accounts");
    const rows = [...page.div.querySelectorAll<HTMLElement>(".ant-table-tbody tr.ant-table-row")];
    expect(rows[0].textContent).toContain("مهر و موم");
    expect(rows[0].textContent).toContain("مدیر سامانه");
    expect(rows[1].textContent).toContain("پس از مهر و موم به کار رفته");
    expect(rows[1].textContent).toContain("قفل");
    expect(rows[2].textContent).toContain("مهر و موم نشده");
    expect(page.div.textContent).toContain("۶۰ دقیقه");

    await click(button(rows[1], "مهر و موم تازه"));
    await confirmLast();
    await waitFor(() => secretShown("ABCDE-FGHJK-LMNPQ-RSTUV-WXYZ2"), "the sealed password shown once");

    await click(button(rows[2], "آزاد کردن"));
    await confirmLast();
    await waitFor(() => calls.some((c) => c.method === "DELETE" && c.path === "/admin/emergency/e3"), "the release");

    expect(button(page.div, "تعیین حساب اضطراری").disabled).toBe(true);
    await pickText(page.div.querySelector(".ant-select")!, "نگهبان شب");
    await waitFor(() => !button(page.div, "تعیین حساب اضطراری").disabled, "a person picked");
    await click(button(page.div, "تعیین حساب اضطراری"));
    await confirmLast();
    await waitFor(() => designated.length === 1, "the designation");
    expect(designated[0]).toEqual({ userId: "u9" });
    await page.unmount();
  });

  it("is read-only for a security officer who is not a system administrator", async () => {
    fakeApi({
      "GET /meta": () => meta,
      "GET /auth/me": () => me,
      "GET /admin/emergency": () => emergency(false),
    });
    const page = await renderRoutes([{ path: "/admin/security", element: <AuthProvider><SecurityPage /></AuthProvider> }], "/admin/security?tab=emergency");
    await waitFor(() => page.div.querySelectorAll(".ant-table-tbody tr.ant-table-row").length === 3, "the three accounts");
    const labels = [...page.div.querySelectorAll("button")].map((b) => b.textContent?.trim());
    expect(labels).not.toContain("مهر و موم تازه");
    expect(labels).not.toContain("آزاد کردن");
    expect(labels).not.toContain("تعیین حساب اضطراری");
    await page.unmount();
  });
});
