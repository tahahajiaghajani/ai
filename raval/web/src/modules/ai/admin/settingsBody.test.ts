import { describe, expect, it } from "vitest";
import type { AiSettings } from "../types";
import { settingsBody } from "./settingsBody";

const saved = {
  enabled: true,
  features: { assistant: true, "docs.ask": false },
  maxQueue: 200,
  dailyTokenQuota: 300000,
  extraArgs: ["--jinja", "-fa", "on"],
  sensitiveData: "redact_external",
} as unknown as AiSettings;

describe("settingsBody", () => {
  it("keeps the llama-server arguments when their panel was never opened", () => {
    // what validateFields returns without the «موتور محلی» panel: no extraArgs at all
    expect(settingsBody(saved, { enabled: true, dailyTokenQuota: 100000 }).extraArgs).toEqual(["--jinja", "-fa", "on"]);
  });

  it("reads the arguments typed as one line, and clears them when emptied", () => {
    expect(settingsBody(saved, { extraArgs: " --jinja   -lm  mlock " }).extraArgs).toEqual(["--jinja", "-lm", "mlock"]);
    expect(settingsBody(saved, { extraArgs: "" }).extraArgs).toEqual([]);
  });

  it("never sends an emptied number (the server cannot read null)", () => {
    const body = settingsBody(saved, { maxQueue: null, dailyTokenQuota: 5000 });
    expect(body.maxQueue).toBe(200);
    expect(body.dailyTokenQuota).toBe(5000);
  });

  it("merges the feature switches", () => {
    expect(settingsBody(saved, { features: { "docs.ask": true } }).features).toEqual({ assistant: true, "docs.ask": true });
  });
});
