// The designer's mirror of the server's credential check (Model/InlineSecrets.cs, tests/Process/InlineSecretsTests.cs).
// Run: npx vitest run src/modules/process/designer/credentials.test.ts
import { describe, expect, it } from "vitest";
import { hasLiteral, inlineCredentials, isCredentialValueName, secretNames } from "./credentials";

describe("credentials typed into a connector", () => {
  it("names that hold credentials, as the server reads them", () => {
    for (const n of ["password", "Password", "user_pwd", "access-token", "apiKey", "api_key", "ClientSecret", "cardPin", "privateKey"]) expect(isCredentialValueName(n), n).toBe(true);
    for (const n of ["key", "bypass", "spinner", "tokenType", "nationalCode"]) expect(isCredentialValueName(n), n).toBe(false);
  });

  it("finds them in headers, the URL, the JSON body and the SOAP envelope", () => {
    expect(inlineCredentials({
      type: "http", url: "https://svc:p%40ss@esb.bank.local/api?apikey=QW5k&x={{a}}&token={{t}}",
      headers: { Authorization: "Bearer eyJhbGciOi", "X-Api-Key": "k-1", "X-Channel": "raval", Cookie: "JSESSIONID=A1B2C3" },
      body: '{"user":"u1","password":"p\\"w","pin":{{pin}}}',
    })).toEqual([
      "سرآیند «Authorization»", "سرآیند «X-Api-Key»", "سرآیند «Cookie»", "نام کاربری و گذرواژهٔ درون نشانی", "پارامتر «apikey» نشانی", "مقدار «password» در بدنهٔ درخواست",
    ]);
    expect(inlineCredentials({
      type: "soap", url: "https://esb.bank.local/ws",
      envelope: '<s:Envelope><wsse:Username>svc</wsse:Username><wsse:Password Type="PasswordText">a&amp;b</wsse:Password></s:Envelope>',
    })).toEqual(["مقدار «Password» در پاکت SOAP"]);
    // base64 padding is not the «name=» of a value from the case
    expect(inlineCredentials({ type: "http", url: "https://x", headers: { Authorization: "Basic ZXNidXNlcjpTM2NyM3Q=" } })).toEqual(["سرآیند «Authorization»"]);
  });

  it("values from the case or the connection are not credentials in the model", () => {
    expect(inlineCredentials({
      type: "http", url: "https://esb.bank.local/api?token={{token}}&pin={{secret.pin}}",
      headers: { Authorization: "Bearer {{loginToken}}", "X-Api-Key": "{{secret.apiKey}}", Cookie: "sid={{sid}}; lang={{lang}}", Accept: "application/json" },
      body: '{"password":{{secret.password}},"code":"{{code}}"}',
    })).toEqual([]);
    expect(inlineCredentials({ type: "email", headers: { Authorization: "Basic abc" } })).toEqual([]);
    expect(hasLiteral("Bearer {{t}}", true)).toBe(false);
    expect(hasLiteral("Bearer abc{{t}}", true)).toBe(true);
  });

  it("lists the secret values a request reads", () => {
    expect(secretNames({ url: "x?k={{secret.apiKey}}", headers: { A: "{{ secret.b }}" }, envelope: "<p>{{secret.apiKey}}</p>" })).toEqual(["apiKey", "b"]);
  });
});
