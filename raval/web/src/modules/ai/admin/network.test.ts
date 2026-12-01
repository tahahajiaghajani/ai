import { describe, expect, it } from "vitest";
import { looksExternal } from "./network";

// the same cases as the server's AiApiTests.AddressesOutsideTheBankAreRecognised
const cases: [string, boolean][] = [
  ["https://api.openai.com/v1", true],
  ["https://ai.example.bank/v1", true],
  ["http://[2001:4860:4860::8888]:8000/v1", true],
  ["http://8.8.8.8/v1", true],
  ["http://10.0.0.5:8000/v1", false],
  ["http://172.20.1.1/v1", false],
  ["http://192.168.1.10:11434/v1", false],
  ["http://100.64.3.4/v1", false],
  ["http://127.0.0.1:8080", false],
  ["http://localhost:1234/v1", false],
  ["http://[::1]:8080/v1", false],
  ["http://[fd00::5]:8000/v1", false],
  ["http://[fe80::1]/v1", false],
  ["http://[::ffff:10.1.2.3]/v1", false],
  ["http://llm-server:8000/v1", false],
  ["http://llm.bank.local/v1", false],
  ["http://ai.corp/v1", false],
  ["http://ai.internal/v1", false],
];

describe("looksExternal", () => {
  it.each(cases)("%s → %s", (url, external) => expect(looksExternal(url)).toBe(external));

  it("treats what is not an address as not decided yet", () => {
    expect(looksExternal("")).toBe(false);
    expect(looksExternal(undefined)).toBe(false);
    expect(looksExternal("api.openai")).toBe(false);
    expect(looksExternal("http://[::ffff:8.8.8.8]/v1")).toBe(true);
  });
});
