/**
 * The kinds a request to work together may be, in the order of the chips and of the margin note («message»
 * belongs to the contact page). A plain module: the server page and the client form both read it.
 */
export const KINDS = ["edit", "translate", "write", "design", "publish", "digital", "org", "intl", "other"] as const;
export type Kind = (typeof KINDS)[number];
export const isKind = (v: unknown): v is Kind => (KINDS as readonly string[]).includes(String(v));
