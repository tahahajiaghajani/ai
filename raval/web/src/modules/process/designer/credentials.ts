// Credentials typed into a service task's connector — the designer's mirror of the server's InlineSecrets (Model/
// InlineSecrets.cs), which refuses to store them: a header that carries one (Authorization, X-Api-Key, Cookie …) with
// literal text in its value, a user name and password in the URL, a query parameter, SOAP element or JSON body property
// named like a credential (password, token, apiKey …) with a literal value. A value made only of placeholders
// ({{loginToken}}, {{secret.apiKey}}) comes from the case or the connection at run time and is fine.

const CREDENTIAL_HEADER = /auth|token|secret|passw|pwd|api[-_]?key|access[-_]?key|private[-_]?key|credential|cookie|session|signature/i;
const VALUE_WORDS = new Set(["password", "passwd", "pwd", "pass", "passcode", "pin", "secret", "token", "apikey", "accesskey", "privatekey", "credential", "credentials", "signature"]);
const PLACEHOLDER = /\{\{[\s\S]*?\}\}/g;
const AUTH_SCHEME = /^(?:Basic|Bearer|Token|Digest|Negotiate|NTLM|ApiKey|Api-Key|SSWS|Key)(?=\s)/i;
const NAME_BEFORE_PLACEHOLDER = /(?<![^\s;,])[A-Za-z][A-Za-z0-9_.-]*=$/;
const SECRET_PLACEHOLDER = /\{\{\s*secret\.([A-Za-z_$][A-Za-z0-9_$]*)\s*\}\}/g;

export const isCredentialHeader = (name: string) => CREDENTIAL_HEADER.test(name);

/** Password, user_pwd, access-token, apiKey, ClientSecret, cardPin — not «key», «bypass» or «spinner». */
export function isCredentialValueName(name: string): boolean {
  const words = name.trim().replace(/([a-z0-9])([A-Z])/g, "$1_$2").toLowerCase().split(/[-_. ]+/).filter(Boolean);
  if (words.length === 0) return false;
  return VALUE_WORDS.has(words[words.length - 1]) || (words.length > 1 && VALUE_WORDS.has(words[words.length - 2] + words[words.length - 1]));
}

/** Whether a template has credential material outside its placeholders (in a header: after the scheme word, not a «name=» before a placeholder). */
export function hasLiteral(template: string, header = false): boolean {
  const runs = template.split(PLACEHOLDER);
  return runs.some((run, i) => {
    let text = i === 0 && header ? run.replace(AUTH_SCHEME, "") : run;
    text = text.trim();
    if (header && i < runs.length - 1) text = text.replace(NAME_BEFORE_PLACEHOLDER, "");
    return /[\p{L}\p{N}]/u.test(text);
  });
}

const decode = (s: string) => { try { return decodeURIComponent(s); } catch { return s; } };

/** Where a connector holds a credential typed into the model, in Persian (empty when it holds none). */
export function inlineCredentials(c: Record<string, any> | null | undefined): string[] {
  if (!c || (c.type !== "http" && c.type !== "soap")) return [];
  const found: string[] = [];
  for (const [name, value] of Object.entries((c.headers ?? {}) as Record<string, unknown>))
    if (isCredentialHeader(name) && typeof value === "string" && hasLiteral(value, true)) found.push(`سرآیند «${name}»`);
  const url = typeof c.url === "string" ? c.url : "";
  const info = /^[A-Za-z][A-Za-z0-9+.-]*:\/\/([^/?#@]*)@/.exec(url);
  if (info && hasLiteral(info[1])) found.push("نام کاربری و گذرواژهٔ درون نشانی");
  const q = url.indexOf("?");
  if (q >= 0)
    for (const part of url.slice(q + 1).split("#")[0].split("&")) {
      const eq = part.indexOf("=");
      if (eq <= 0) continue;
      const name = decode(part.slice(0, eq));
      if (isCredentialValueName(name) && hasLiteral(part.slice(eq + 1))) found.push(`پارامتر «${name}» نشانی`);
    }
  if (typeof c.envelope === "string")
    for (const m of c.envelope.matchAll(/<((?:[\w.-]+:)?([\w.-]+))(\s[^<>]*)?>([^<]*)<\/\1\s*>/g))
      if (isCredentialValueName(m[2]) && hasLiteral(m[4])) found.push(`مقدار «${m[2]}» در پاکت SOAP`);
  const body = typeof c.body === "string" ? c.body : c.body && typeof c.body === "object" ? JSON.stringify(c.body) : "";
  for (const m of body.matchAll(/"([^"\\]{1,100})"\s*:\s*"((?:[^"\\]|\\.)*)"/g))
    if (isCredentialValueName(m[1]) && !m[2].includes("{{") && hasLiteral(m[2])) found.push(`مقدار «${m[1]}» در بدنهٔ درخواست`);
  return found;
}

/** The {{secret.name}} placeholders a connector's request uses. */
export function secretNames(c: Record<string, any> | null | undefined): string[] {
  if (!c) return [];
  const texts = [c.url, ...Object.values(c.headers ?? {}), typeof c.body === "string" ? c.body : c.body ? JSON.stringify(c.body) : "", c.envelope];
  const names = new Set<string>();
  for (const t of texts) if (typeof t === "string") for (const m of t.matchAll(SECRET_PLACEHOLDER)) names.add(m[1]);
  return [...names].sort();
}
