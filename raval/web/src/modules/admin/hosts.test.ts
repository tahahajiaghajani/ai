import { describe, expect, it } from "vitest";
import { hostsError, isAddressRange, isHostPattern, normalizeHost, normalizeHosts } from "./hosts";

describe("allow-list hosts", () => {
  it("keeps the host of a pasted URL, as the server compares it", () => {
    expect(normalizeHost("https://ESB.Bank.local/hooks/loans?x=1")).toBe("esb.bank.local");
    expect(normalizeHost("  http://esb.bank.local:8443  ")).toBe("esb.bank.local");
    expect(normalizeHost("esb.bank.local:8443/path")).toBe("esb.bank.local");
    expect(normalizeHost("https://user:secret@esb.bank.local/")).toBe("esb.bank.local");
    expect(normalizeHost("esb.bank.local.")).toBe("esb.bank.local");
    expect(normalizeHost("*.Bank.Local")).toBe("*.bank.local");
    expect(normalizeHost("10.1.2.3:80")).toBe("10.1.2.3");
    expect(normalizeHost("http://[fd00::1]:8080/x")).toBe("[fd00::1]");
  });

  it("drops empty entries and repeats", () => {
    expect(normalizeHosts(["esb.bank.local", " ", "https://esb.bank.local/a", "*.bank.local", "ESB.BANK.LOCAL"])).toEqual(["esb.bank.local", "*.bank.local"]);
  });

  it("tells entries that can never match a host", () => {
    for (const ok of ["esb.bank.local", "*.bank.local", "localhost", "10.1.2.3", "[fd00::1]", "بانک.ایران"]) expect(isHostPattern(ok)).toBe(true);
    for (const bad of ["*", "*.", "bank..local", ".bank.local", "a*b.local", "*bank.local", "esb bank.local", "[fd00::1"]) expect(isHostPattern(bad)).toBe(false);
  });

  // the server matches an IPv6 address with or without brackets (ProcessSettingsRules.Allows); the page writes it as a
  // URL does, instead of cutting «fd00::1» down to «fd00:» as if «:1» were a port
  it("writes an IPv6 address in brackets, and takes only real ones", () => {
    expect(normalizeHost("fd00::1")).toBe("[fd00::1]");
    expect(normalizeHost(" FD00::1 ")).toBe("[fd00::1]");
    expect(normalizeHost("::1")).toBe("[::1]");
    expect(normalizeHosts(["fd00::1", "[fd00::1]"])).toEqual(["[fd00::1]"]);
    for (const ok of ["[fd00::1]", "fd00::1", "[::ffff:10.0.0.1]"]) expect(isHostPattern(ok)).toBe(true);
    for (const bad of ["[1:2:3]", "[fd00::1%eth0]", "[fd00::g]", "1:2:3"]) expect(isHostPattern(bad)).toBe(false);
  });

  // ranges are typed here (the security page's IP allow-list takes them): the server matches none, and cutting
  // «10.0.0.0/8» down to «10.0.0.0» as a path would allow one unusable address instead of the network
  it("keeps an address range whole and refuses it as a range", () => {
    for (const range of ["10.0.0.0/8", "10.1.0.0/16", "10/8", "fd00::/8", "[fd00::]/64"]) {
      expect(normalizeHost(` ${range.toUpperCase()} `)).toBe(range);
      expect(isAddressRange(range)).toBe(true);
      expect(isHostPattern(range)).toBe(false);
    }
    expect(normalizeHost("esb.bank.local/8")).toBe("esb.bank.local"); // a name with a path is a pasted URL
    expect(normalizeHost("http://10.0.0.5/8")).toBe("10.0.0.5");
    expect(isAddressRange("esb.bank.local/8")).toBe(false);
  });

  it("explain what is wrong with the entries the server would refuse", () => {
    expect(hostsError(["esb.bank.local", "*.cbi.ir", "[fd00::1]"])).toBeNull();
    expect(hostsError(["esb.bank.local", "bank..local"])).toBe("«bank..local» نام میزبان نیست؛ مانند esb.bank.local یا ‎*.bank.local بنویسید.");
    expect(hostsError(["10.0.0.0/8"])).toBe("«10.0.0.0/8» بازهٔ نشانی است؛ این فهرست بازه نمی‌پذیرد، میزبان‌ها را یکی‌یکی بنویسید.");
    expect(hostsError(["a*b.local", "10.1.0.0/16"])).toBe(
      "«a*b.local» نام میزبان نیست؛ مانند esb.bank.local یا ‎*.bank.local بنویسید. «10.1.0.0/16» بازهٔ نشانی است؛ این فهرست بازه نمی‌پذیرد، میزبان‌ها را یکی‌یکی بنویسید.",
    );
  });
});
