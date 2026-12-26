// @mentions in comments. Same rules as the server (Modules/Forms/Services/Collaboration.cs ParseMentions and
// ParseGroupMentions); the shared cases live in server/tests/Raval.Tests/Forms/mention-cases.json and run on both sides
// (mentions.test.ts here).

/** An @username of a text: `start` is the index of «@», `end` is exclusive. */
export interface MentionToken {
  username: string;
  start: number;
  end: number;
}

/** An @«name» of a text — a group or an org unit: `start` is the index of «@», `end` is exclusive (after «»»). */
export interface GroupMentionToken {
  name: string;
  start: number;
  end: number;
}

/** A person a comment named (GET …/comments → mentions). */
export interface MentionPerson {
  userId: string;
  username: string;
  name: string;
}

/** A group or org unit a comment named (GET …/comments → groupMentions), with the name as written. */
export interface MentionGroup {
  type: "group" | "org_unit";
  id: string;
  name: string;
}

const isAlnum = (c: string | undefined) => !!c && /^[A-Za-z0-9]$/.test(c);
const isUsernameChar = (c: string | undefined) => !!c && /^[A-Za-z0-9._@-]$/.test(c);

/** The longest name of an @«name». */
export const MAX_GROUP_NAME = 100;

/** The @«name» starting at `i`, if one does: «@» where a person's mention may start, «, a name of 1 to 100 characters
 * (trimmed) without « » or a line break, then ». */
function groupAt(text: string, i: number): GroupMentionToken | null {
  if (text[i] !== "@" || (i > 0 && isUsernameChar(text[i - 1])) || text[i + 1] !== "«") return null;
  let j = i + 2;
  while (j < text.length && !"»«\n\r".includes(text[j])) j++;
  if (j >= text.length || text[j] !== "»") return null;
  const name = text.slice(i + 2, j).trim();
  return name.length >= 1 && name.length <= MAX_GROUP_NAME ? { name, start: i, end: j + 1 } : null;
}

/**
 * The @usernames of a text: «@» at the start or after a character that cannot be part of a username (so
 * «ali@bank.ir» is no mention), then a username — Latin letters, digits and «. _ @ -», starting with a letter or
 * digit; a trailing «.», «-» or «@» is punctuation, not part of it; 2 to 64 characters. The text of an @«name» names
 * no person.
 */
export function parseMentions(text: string | null | undefined): MentionToken[] {
  const out: MentionToken[] = [];
  if (!text) return out;
  for (let i = 0; i < text.length; i++) {
    const group = groupAt(text, i);
    if (group) { i = group.end - 1; continue; }
    if (text[i] !== "@" || (i > 0 && isUsernameChar(text[i - 1]))) continue;
    let j = i + 1;
    if (j >= text.length || !isAlnum(text[j])) continue;
    while (j < text.length && isUsernameChar(text[j])) j++;
    let end = j;
    while (end > i + 1 && (text[end - 1] === "." || text[end - 1] === "-" || text[end - 1] === "@")) end--;
    const username = text.slice(i + 1, end);
    if (username.length >= 2 && username.length <= 64) out.push({ username, start: i, end });
    i = j - 1;
  }
  return out;
}

/** The @«name»s of a text: groups and org units, as the comment box inserts them. */
export function parseGroupMentions(text: string | null | undefined): GroupMentionToken[] {
  const out: GroupMentionToken[] = [];
  if (!text) return out;
  for (let i = 0; i < text.length; i++) {
    const t = groupAt(text, i);
    if (t) { out.push(t); i = t.end - 1; }
  }
  return out;
}

export type Segment = { text: string; mention?: MentionPerson; group?: MentionGroup };

/** A text in pieces for display: the @usernames of the people the comment named and the @«name»s of the groups and units
 * it named are marked, everything else is plain text. */
export function mentionSegments(text: string, people: MentionPerson[] | null | undefined, groups?: MentionGroup[] | null): Segment[] {
  const byName = new Map((people ?? []).map((p) => [p.username.toLowerCase(), p]));
  const byLabel = new Map((groups ?? []).map((g) => [g.name, g]));
  const marks: { start: number; end: number; mention?: MentionPerson; group?: MentionGroup }[] = [];
  for (const t of parseMentions(text)) {
    const person = byName.get(t.username.toLowerCase());
    if (person) marks.push({ start: t.start, end: t.end, mention: person });
  }
  for (const t of parseGroupMentions(text)) {
    const group = byLabel.get(t.name);
    if (group) marks.push({ start: t.start, end: t.end, group });
  }
  marks.sort((a, b) => a.start - b.start);
  const out: Segment[] = [];
  let at = 0;
  for (const m of marks) {
    if (m.start > at) out.push({ text: text.slice(at, m.start) });
    out.push(m.mention ? { text: text.slice(m.start, m.end), mention: m.mention } : { text: text.slice(m.start, m.end), group: m.group });
    at = m.end;
  }
  if (at < text.length || out.length === 0) out.push({ text: text.slice(at) });
  return out;
}

/** The distinct usernames a text names, in order (case-insensitive, as the server compares them). */
export function mentionedUsernames(text: string | null | undefined): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const t of parseMentions(text)) {
    const k = t.username.toLowerCase();
    if (seen.has(k)) continue;
    seen.add(k);
    out.push(t.username);
  }
  return out;
}
