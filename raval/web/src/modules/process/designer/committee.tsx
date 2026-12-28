// A committee step: one parallel vote per member, decided by a quorum of approvals, the chair's approval and veto
// (server: CommitteeRule / EngineRun.Committee, Linter.CheckCommittee). The panel writes the multi-instance settings
// and each member's assignment, so the designer does not have to wire the collection and the element variable by hand.
import { Col, InputNumber, Radio, Row, Select, Switch } from "antd";
import { PrincipalPicker, type Principal } from "@/components/PrincipalPicker";
import { faNum } from "@/lib/persian";
import { Field, LazyInput } from "./editors";

export interface CommitteeMember {
  id: string;
  name: string;
}

export interface CommitteeConfig {
  /** The members picked in the designer (their ids are the collection); absent when the members come from a form or an expression. */
  members?: CommitteeMember[];
  /** A member's id, or an expression naming one (the chair chosen in a form). */
  chair?: string;
  /** Approvals needed; empty: more than half of the members. */
  quorum?: number;
  chairMustApprove?: boolean;
  /** The chair's vote with this outcome rejects at once. */
  vetoOutcome?: string;
  approveOutcome?: string;
  rejectOutcome?: string;
}

/** The members' ids written out as the multi-instance collection (the engine evaluates it as is; the linter checks it). */
export const membersCollection = (members: CommitteeMember[]) => JSON.stringify(members.map((m) => m.id));

/** The ids of a collection written out as a list (["id", …]); null for any other expression. */
export function listedMembers(collection?: string | null): string[] | null {
  if (!collection || !collection.trim().startsWith("[")) return null;
  try {
    const v = JSON.parse(collection);
    return Array.isArray(v) ? v.map(String) : null;
  } catch {
    return null;
  }
}

/** The approvals the rule needs out of n members (CommitteeRule.Needed). */
export const neededApprovals = (c: CommitteeConfig, n: number) => (c.quorum && c.quorum > 0 ? c.quorum : Math.floor(n / 2) + 1);

/**
 * What a committee writes into a step: an approval task, one parallel instance per member with the member in «member»
 * (the collection is the picked members, or the given expression), each instance assigned to its member, the votes kept
 * in «votes», and the rule itself. A chair who is no longer a member is dropped.
 */
export function committeePatch(cfg: Record<string, any>, committee: CommitteeConfig, collection?: string): Record<string, any> {
  const mi = cfg.multiInstance ?? {};
  const variable = mi.elementVariable || "member";
  const c = { ...committee };
  if (c.members) {
    collection = membersCollection(c.members);
    if (c.chair && !c.members.some((m) => m.id === c.chair)) c.chair = undefined;
  }
  return {
    approval: true,
    assignment: { rule: "variable", variable },
    multiInstance: { ...mi, collection: collection ?? mi.collection, elementVariable: variable, outputCollection: mi.outputCollection || "votes" },
    committee: c,
  };
}

/** The committee of a user task: who sits on it, the chair, how many approvals carry it and whether the chair may veto. */
export function CommitteeEditor({ cfg, onChange, outcomes }: {
  cfg: Record<string, any>;
  onChange: (patch: Record<string, any>) => void;
  outcomes: { key: string; label?: string }[];
}) {
  const c: CommitteeConfig | undefined = cfg.committee;
  const collection: string | undefined = cfg.multiInstance?.collection;
  const people = !!c?.members || listedMembers(collection) !== null;
  const members = c?.members ?? (listedMembers(collection) ?? []).map((id) => ({ id, name: id }));
  const set = (patch: Partial<CommitteeConfig>, nextCollection?: string) => onChange(committeePatch(cfg, { ...c, ...patch }, nextCollection));
  const outcomeOptions = outcomes.map((o) => ({ value: o.key, label: o.label || o.key }));
  return (
    <div>
      <Field label="رأی‌گیری کمیته" help="هر عضو کار رأی خود را می‌گیرد؛ تصمیم کمیته نتیجهٔ این مرحله است و صورتجلسه در پرونده می‌ماند">
        <Switch checked={!!c} aria-label="رأی‌گیری کمیته"
          onChange={(on) => onChange(on
            // a step without members yet starts with people to pick; one reading a form's list keeps it
            ? committeePatch(cfg, { members: people || !collection ? members : undefined, chairMustApprove: false })
            : { committee: undefined })} />
      </Field>
      {c && (
        <>
          <Field label="اعضا">
            <Radio.Group value={people ? "people" : "expression"} optionType="button" style={{ marginBottom: 6 }}
              options={[{ value: "people", label: "افراد مشخص" }, { value: "expression", label: "از فرم یا عبارت" }]}
              onChange={(e) => (e.target.value === "people" ? set({ members: [], chair: undefined }) : set({ members: undefined, chair: undefined }, ""))} />
            {people ? (
              <PrincipalPicker multiple types={["user"]} style={{ width: "100%" }} placeholder="اعضای کمیته"
                value={members.map((m): Principal => ({ type: "user", id: m.id, name: m.name }))}
                onChange={(ps: Principal[]) => set({ members: ps.filter((p) => p.id).map((p) => ({ id: p.id!, name: p.name })) })} />
            ) : (
              <LazyInput ltr value={collection} placeholder="committeeMembers" onCommit={(expr) => set({}, expr)} />
            )}
          </Field>
          <Field label="رئیس کمیته" help={people ? undefined : "عبارتی که شناسهٔ یکی از اعضا را می‌دهد، مثل chairId"}>
            {people ? (
              <Select allowClear value={c.chair} aria-label="رئیس کمیته" placeholder="بدون رئیس" style={{ width: "100%" }}
                options={members.map((m) => ({ value: m.id, label: m.name }))} onChange={(chair) => set({ chair })} />
            ) : (
              <LazyInput ltr value={c.chair} placeholder="chairId" onCommit={(chair) => set({ chair: chair || undefined })} />
            )}
          </Field>
          <Row gutter={8}>
            <Col span={12}>
              <Field label="رأی موافق لازم" help="خالی: بیش از نیمی از اعضا">
                <InputNumber min={1} max={people && members.length ? members.length : undefined} value={c.quorum} aria-label="رأی موافق لازم" style={{ width: "100%" }}
                  placeholder={people && members.length ? `اکثریت: ${faNum(neededApprovals({}, members.length))} از ${faNum(members.length)}` : "اکثریت"}
                  onChange={(quorum) => set({ quorum: quorum ?? undefined })} />
              </Field>
            </Col>
            <Col span={12}>
              <Field label="موافقت رئیس لازم است">
                <Switch checked={!!c.chairMustApprove} aria-label="موافقت رئیس لازم است" onChange={(chairMustApprove) => set({ chairMustApprove })} />
              </Field>
            </Col>
          </Row>
          <Field label="حق وتوی رئیس" help="اگر رئیس این نتیجه را بدهد، رأی‌گیری همان‌جا با رد پایان می‌یابد">
            <Select allowClear value={c.vetoOutcome} aria-label="حق وتوی رئیس" placeholder="ندارد" style={{ width: "100%" }}
              options={outcomeOptions.filter((o) => o.value !== (c.approveOutcome ?? "approve"))} onChange={(vetoOutcome) => set({ vetoOutcome })} />
          </Field>
        </>
      )}
    </div>
  );
}
