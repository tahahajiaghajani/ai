// @mentions in comments. Same rules as the server (Modules/Forms/Services/Collaboration.cs ParseMentions); the shared
// cases live in server/tests/Raval.Tests/Forms/mention-cases.json and run on both sides (mentions.test.ts here).

/** An @username of a text: `start` is the index of «@», `end` is exclusive. */
export interface MentionToken {
  username: string;
  start: number;
  end: number;
}

/** A person a comment named (GET …/comments → mentions). */
export interface MentionPerson {
  userId: string;
  username: string;
  name: string;
}

const isAlnum = (c: string | undefined) => !!c && /^[A-Za-z0-9]$/.test(c);
const isUsernameChar = (c: string | undefined) => !!c && /^[A-Za-z0-9._@-]$/.test(c);

/**
 * The @usernames of a text: «@» at the start or after a character that cannot be part of a username (so
 * «ali@bank.ir» is no mention), then a username — Latin letters, digits and «. _ @ -», starting with a letter or
 * digit; a trailing «.», «-» or «@» is punctuation, not part of it; 2 to 64 characters.
 */
export function parseMentions(text: string | null | undefined): MentionToken[] {
  const out: MentionToken[] = [];
  if (!text) return out;
  for (let i = 0; i < text.length; i++) {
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

export type Segment = { text: string; mention?: MentionPerson };

/** A comment in pieces for display: the @usernames of the people it named are marked, everything else is plain text. */
export function mentionSegments(text: string, people: MentionPerson[] | null | undefined): Segment[] {
  const byName = new Map((people ?? []).map((p) => [p.username.toLowerCase(), p]));
  const out: Segment[] = [];
  let at = 0;
  for (const t of parseMentions(text)) {
    const person = byName.get(t.username.toLowerCase());
    if (!person) continue;
    if (t.start > at) out.push({ text: text.slice(at, t.start) });
    out.push({ text: text.slice(t.start, t.end), mention: person });
    at = t.end;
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
