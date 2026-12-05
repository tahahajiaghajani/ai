// The records list sends finishedRules(filter) to the server and saves it in views: a rule still being written is left out
// rather than sent. «بین» without both its ends — [null, null] as the builder gives it when chosen, [500, null] with one end
// typed — is such a rule: every evaluator reads it as false, so the list (and a view saved meanwhile) showed nothing.
import { describe, expect, it } from "vitest";
import { finishedRules } from "./RecordsPage";
import { valueFor } from "@/components/ConditionBuilder";
import { evaluate, type Condition } from "@/lib/conditions";

const between = (value: unknown): Condition => ({ field: "amount", op: "between", value });

describe("rules still being written", () => {
  it("leaves out «بین» without both its ends", () => {
    expect(finishedRules({ all: [between(valueFor("between", ""))] })).toBeNull();
    expect(finishedRules({ all: [between([500, null])] })).toBeNull();
    expect(finishedRules({ all: [between([null, " "])] })).toBeNull();
    expect(finishedRules({ all: [between([500])] })).toBeNull();
    expect(finishedRules({ not: between([null, 900]) })).toBeNull();
    // what it would have sent: nothing holds
    expect(evaluate(between([500, null]), () => 700)).toBe(false);
  });

  it("keeps «بین» with both ends, and the other rules as before", () => {
    const both = between([500, 900]);
    expect(finishedRules({ all: [both, { field: "city", op: "eq", value: "" }] })).toEqual({ all: [both] });
    expect(finishedRules({ any: [{ field: "amount", op: "gt", value: 0 }] })).toEqual({ any: [{ field: "amount", op: "gt", value: 0 }] });
    expect(finishedRules({ all: [{ field: "amount", op: "in", value: [] }] })).toBeNull();
    expect(finishedRules({ all: [{ field: "amount", op: "empty" }] })).toEqual({ all: [{ field: "amount", op: "empty" }] });
    expect(finishedRules({ all: [{ field: "branch", op: "eq", ref: "user.attributes.branch" }] })).toEqual({
      all: [{ field: "branch", op: "eq", ref: "user.attributes.branch" }],
    });
  });
});
