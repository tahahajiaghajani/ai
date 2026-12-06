// The designer's mirror of the server's credential check (Model/InlineSecrets.cs, tests/Process/InlineSecretsTests.cs).
// Run: npx vitest run src/modules/process/designer/credentials.test.ts
import { describe, expect, it } from "vitest";
import { hasLiteral, inlineCredentials, isCredentialHeader, isCredentialValueName, secretNames } from "./credentials";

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
    expect(secretNames({ url: "x?k={{secret.apiKey}}", headers: { A: "{{ secret.b }}" }, envelope: "<p>{{secret.apiKey}}</p>", body: '{"pin":{{toNumber(secret.pin)}}}' })).toEqual(["apiKey", "b", "pin"]);
  });

  it("gateway keys, PINs written as numbers and SOAP text in CDATA (InlineSecretsTests.GatewayKeysNumericPinsAndCdataAreCredentialsToo)", () => {
    for (const h of ["Authorization", "X-Api-Key", "Ocp-Apim-Subscription-Key", "x-functions-key", "X-Client-Key", "Key"]) expect(isCredentialHeader(h), h).toBe(true);
    for (const h of ["Idempotency-Key", "X-Partition-Key", "Sec-WebSocket-Key", "X-Channel", "Accept"]) expect(isCredentialHeader(h), h).toBe(false);
    for (const n of ["subscriptionKey", "client_key"]) expect(isCredentialValueName(n), n).toBe(true);
    for (const h of ["Ocp-Apim-Subscription-Key", "x-functions-key", "X-Client-Key"])
      expect(inlineCredentials({ type: "http", url: "https://esb.bank.local/api", headers: { [h]: "4f1c2b9e8d7a6b5c" } })).toEqual([`سرآیند «${h}»`]);
    expect(inlineCredentials({ type: "http", url: "https://esb.bank.local/api", headers: { "Idempotency-Key": "order-{{caseId}}" } })).toEqual([]);
    expect(inlineCredentials({ type: "http", url: "https://esb.bank.local/api", body: '{"cardNumber":{{card}},"pin":4321}' })).toEqual(["مقدار «pin» در بدنهٔ درخواست"]);
    expect(inlineCredentials({ type: "http", url: "https://esb.bank.local/api", body: '{"pin":null,"token":true,"secret":false}' })).toEqual([]);
    const soap = (envelope: string) => inlineCredentials({ type: "soap", url: "https://esb.bank.local/ws", envelope });
    expect(soap("<s:Envelope><wsse:Password><![CDATA[S0ap&Pw]]></wsse:Password></s:Envelope>")).toEqual(["مقدار «Password» در پاکت SOAP"]);
    expect(soap("<wsse:Password><!-- the ESB's -->S0ap-Pw</wsse:Password>")).toEqual(["مقدار «Password» در پاکت SOAP"]);
    expect(soap("<wsse:Password>&#83;0ap</wsse:Password>")).toEqual(["مقدار «Password» در پاکت SOAP"]);
    expect(soap("<wsse:Password>&amp;</wsse:Password><wsse:Password><![CDATA[{{secret.wsPassword}}]]></wsse:Password><wsse:Password><![CDATA[]]></wsse:Password>")).toEqual([]);
  });

  it("a literal written inside a placeholder is typed into the model (InlineSecretsTests.ALiteralWrittenInsideAPlaceholderIsTypedIntoTheModel)", () => {
    const http = (url: string, headers?: Record<string, string>, body?: string) => ({ type: "http", url, headers, body });
    const soap = (envelope: string) => ({ type: "soap", url: "https://esb.bank.local/ws", envelope });
    expect(inlineCredentials(http("https://esb.bank.local/api", { Authorization: "Bearer {{'eyJhbGciOi.s3cr3t'}}" }))).toEqual(["سرآیند «Authorization»"]);
    expect(inlineCredentials(http("https://esb.bank.local/api", { "X-Api-Key": '{{"k-9f8e7d6c"}}' }))).toEqual(["سرآیند «X-Api-Key»"]);
    expect(inlineCredentials(http("https://sms.bank.local/send?to={{mobile}}&apikey={{'QW5kU2VjcmV0'}}"))).toEqual(["پارامتر «apikey» نشانی"]);
    expect(inlineCredentials(http("https://esb.bank.local/api/login", undefined, '{"user":"esbuser","password":{{\'Pa55word\'}}}'))).toEqual(["مقدار «password» در بدنهٔ درخواست"]);
    expect(inlineCredentials(soap("<s:Envelope><s:Header><wsse:Password>{{'S0ap-Pw'}}</wsse:Password></s:Header></s:Envelope>"))).toEqual(["مقدار «Password» در پاکت SOAP"]);
    expect(inlineCredentials(http("https://{{'esbuser:Pa55word'}}@esb.bank.local/api"))).toEqual(["نام کاربری و گذرواژهٔ درون نشانی"]);
    expect(inlineCredentials(http("https://esb.bank.local/api", { Authorization: "{{'Bearer ' + coalesce(token, 'eyJhbGciOi')}}" }))).toEqual(["سرآیند «Authorization»"]);
    // characters a placeholder holds are not the request's structure …
    expect(inlineCredentials(soap("<wsse:Password>{{'S0ap<Pw'}}</wsse:Password>"))).toEqual(["مقدار «Password» در پاکت SOAP"]);
    expect(inlineCredentials(http('https://{{user}}:{{"p/w"}}@esb.bank.local/api'))).toEqual(["نام کاربری و گذرواژهٔ درون نشانی"]);
    expect(inlineCredentials(http("https://sms.bank.local/send?apikey={{'a&b=c'}}"))).toEqual(["پارامتر «apikey» نشانی"]);
    expect(inlineCredentials(http("https://esb.bank.local/api/login", undefined, '{"password":"{{"Pa55word"}}"}'))).toEqual(["مقدار «password» در بدنهٔ درخواست"]);
    // … and a name a placeholder writes is read as a credential's
    expect(inlineCredentials(http("https://sms.bank.local/send?{{'apikey'}}=QW5kU2VjcmV0"))).toEqual(["پارامتر «{{'apikey'}}» نشانی"]);
    expect(inlineCredentials(http("https://esb.bank.local/api/login", undefined, '{"user":"esbuser",{{\'password\'}}:"Pa55word"}'))).toEqual(["مقدار «{{'password'}}» در بدنهٔ درخواست"]);
    expect(inlineCredentials(soap("<wsse:{{'Password'}}>S0ap-Pw</wsse:{{ 'Password' }}>"))).toEqual(["مقدار «{{'Password'}}» در پاکت SOAP"]);
    // what reads a value from the case or the connection stays allowed
    expect(inlineCredentials(http("https://esb.bank.local/api?token={{ response.body.token }}&pin={{toNumber(secret.pin)}}&{{name}}={{value}}",
      { Authorization: "Bearer {{ loginToken }}", "X-Api-Key": "{{secret.apiKey}}" },
      '{"password":{{secret.password}},"pin":{{toNumber(secret.pin)}},"amount":{{amount * 10}},"note":"{{\'شعبه \' + branch}}"}'))).toEqual([]);
  });
});
