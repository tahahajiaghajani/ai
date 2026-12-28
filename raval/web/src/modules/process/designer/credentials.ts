// Credentials typed into a service task's connector — the designer's mirror of the server's InlineSecrets (Model/
// InlineSecrets.cs), which refuses to store them: a header that carries one (Authorization, X-Api-Key, Cookie, any «…-Key»
// of a client …) with text written into its value, a user name and password in the URL, a query parameter, SOAP element or
// JSON body property named like a credential (password, token, apiKey, pin …) with a value written into the model.
// At such a place only a placeholder that reads a value from the case or the connection is fine ({{loginToken}},
// {{secret.apiKey}}, {{toNumber(secret.pin)}}): text between placeholders and any other placeholder's expression
// ({{'eyJ…'}}, {{'Bearer ' + t}}) are written into the model. The request's structure is read around placeholders, never
// inside one, and a name a placeholder writes (?{{'apikey'}}=…) is read as a credential's name.

const CREDENTIAL_HEADER = /auth|token|secret|passw|pwd|api[-_]?key|access[-_]?key|private[-_]?key|credential|cookie|session|signature/i;
const NOT_CLIENT_KEYS = new Set(["idempotency", "idempotence", "partition", "routing", "cache", "dedup", "dedupe", "deduplication", "socket", "websocket", "public", "sort", "correlation", "request", "message", "trace", "tracking", "lock"]);
const VALUE_WORDS = new Set([
  "password", "passwd", "pwd", "pass", "passcode", "pin", "secret", "token", "apikey", "accesskey", "privatekey", "credential", "credentials", "signature",
  "subscriptionkey", "clientkey", "functionkey", "functionskey", "appkey", "authkey", "secretkey", "consumerkey", "masterkey", "signingkey",
]);
/** A placeholder as the server's Templates.Render reads one (group 1: the expression). */
const PLACEHOLDER = /\{\{\s*([\s\S]+?)\s*\}\}/g;
const TO_NUMBER_OF = /^toNumber\s*\(\s*([^()]*?)\s*\)$/;
const AUTH_SCHEME = /^(?:Basic|Bearer|Token|Digest|Negotiate|NTLM|ApiKey|Api-Key|SSWS|Key)(?=\s)/i;
const NAME_BEFORE_PLACEHOLDER = /(?<![^\s;,])[A-Za-z][A-Za-z0-9_.-]*=$/;
const JSON_NUMBER = /^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$/;
/** A placeholder's characters in a masked text. */
const MASK = "\uE000";

const words = (name: string) => name.trim().replace(/([a-z0-9])([A-Z])/g, "$1_$2").toLowerCase().split(/[-_. ]+/).filter(Boolean);

/** Authorization, X-Auth-Token, Cookie, X-Api-Key … and any header whose last word is «key» (Ocp-Apim-Subscription-Key, x-functions-key), not Idempotency-Key. */
export function isCredentialHeader(name: string): boolean {
  if (CREDENTIAL_HEADER.test(name)) return true;
  const w = words(name);
  return w.length > 0 && w[w.length - 1] === "key" && !(w.length > 1 && NOT_CLIENT_KEYS.has(w[w.length - 2]));
}

/** Password, user_pwd, access-token, apiKey, ClientSecret, cardPin, subscriptionKey — not «key», «bypass» or «spinner». */
export function isCredentialValueName(name: string): boolean {
  const w = words(name);
  if (w.length === 0) return false;
  return VALUE_WORDS.has(w[w.length - 1]) || (w.length > 1 && VALUE_WORDS.has(w[w.length - 2] + w[w.length - 1]));
}

// JsonVars.IsIdentifier, unit by unit (a C# char is a UTF-16 unit)
const isIdentifier = (s: string) => {
  const units = s.split("");
  return units.length > 0 && /^[\p{L}_$]$/u.test(units[0]) && units.every((c) => /^[\p{L}\p{Nd}_$]$/u.test(c));
};
const isPath = (e: string) => e.trim().split(".").every(isIdentifier);

/** Whether a placeholder only reads a value of the case or the connection: a variable path or toNumber(one). */
export function readsValue(expression: string): boolean {
  const e = expression.trim();
  if (isPath(e)) return true;
  const m = TO_NUMBER_OF.exec(e);
  return !!m && m[1].length > 0 && isPath(m[1]);
}

const masked = (text: string) => text.replace(PLACEHOLDER, (m) => MASK.repeat(m.length));

const decodeUrl = (s: string) => { try { return decodeURIComponent(s); } catch { return s; } };
const decodeXml = (s: string) => s.replace(/&(#x[0-9a-f]+|#[0-9]+|amp|lt|gt|quot|apos);/gi, (all, e: string) => {
  const k = e.toLowerCase();
  if (k.startsWith("#x")) return String.fromCodePoint(parseInt(k.slice(2), 16));
  if (k.startsWith("#")) return String.fromCodePoint(parseInt(k.slice(1), 10));
  return ({ amp: "&", lt: "<", gt: ">", quot: '"', apos: "'" } as Record<string, string>)[k] ?? all;
});
const decodeJson = (s: string) => { try { return JSON.parse(`"${s}"`) as string; } catch { return s; } };
const hasLetterOrDigit = (s: string) => /[\p{L}\p{Nd}]/u.test(s);

/**
 * Whether a template at a place that holds a credential carries credential material: text between placeholders (in a
 * header after the scheme word, not a «name=» before a placeholder; in a bare JSON value not true, false or null) or a
 * placeholder that does more than read a value.
 */
export function hasLiteral(template: string, header = false, decode: (s: string) => string = (s) => s, json = false): boolean {
  const runs: string[] = [];
  const expressions: string[] = [];
  let pos = 0;
  for (const m of template.matchAll(PLACEHOLDER)) {
    runs.push(template.slice(pos, m.index));
    expressions.push(m[1]);
    pos = m.index! + m[0].length;
  }
  runs.push(template.slice(pos));
  if (expressions.some((e) => !readsValue(e))) return true;
  return runs.some((run, i) => {
    let text = i === 0 && header ? run.replace(AUTH_SCHEME, "") : run;
    text = text.trim();
    if (json && (text === "true" || text === "false" || text === "null")) return false;
    if (header && i < runs.length - 1) text = text.replace(NAME_BEFORE_PLACEHOLDER, "");
    return hasLetterOrDigit(header ? text : decode(text));
  });
}

/** An element's text as plain text: comments and processing instructions dropped, CDATA sections unwrapped. */
const xmlText = (text: string, mtext: string) => {
  let out = "";
  let pos = 0;
  for (const m of mtext.matchAll(/<!\[CDATA\[([\s\S]*?)\]\]>|<!--[\s\S]*?-->|<\?[\s\S]*?\?>/dg)) {
    out += text.slice(pos, m.index);
    if (m[1] !== undefined) {
      const [start, end] = m.indices![1];
      for (let i = start; i < end; i++) out += mtext[i] === MASK ? text[i] : text[i].replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);
    }
    pos = m.index! + m[0].length;
  }
  return out + text.slice(pos);
};

/** Where a connector holds a credential typed into the model, in Persian (empty when it holds none). */
export function inlineCredentials(c: Record<string, any> | null | undefined): string[] {
  if (!c || (c.type !== "http" && c.type !== "soap")) return [];
  const found: string[] = [];
  for (const [name, value] of Object.entries((c.headers ?? {}) as Record<string, unknown>))
    if (isCredentialHeader(name) && typeof value === "string" && hasLiteral(value, true)) found.push(`سرآیند «${name}»`);

  const url = typeof c.url === "string" ? c.url : "";
  const murl = masked(url);
  const info = /^[A-Za-z][A-Za-z0-9+.-]*:\/\/([^/?#@]*)@/d.exec(murl);
  if (info && hasLiteral(url.slice(...info.indices![1]), false, decodeUrl)) found.push("نام کاربری و گذرواژهٔ درون نشانی");
  const q = murl.indexOf("?");
  if (q >= 0) {
    const hash = murl.indexOf("#", q);
    const end = hash < 0 ? url.length : hash;
    for (let start = q + 1; ;) {
      const amp = murl.indexOf("&", start);
      const stop = amp < 0 || amp > end ? end : amp;
      const eq = murl.slice(start, stop).indexOf("=");
      if (eq > 0) {
        const written = murl.slice(start, start + eq).includes(MASK);
        const name = written ? url.slice(start, start + eq) : decodeUrl(url.slice(start, start + eq));
        if ((written || isCredentialValueName(name)) && hasLiteral(url.slice(start + eq + 1, stop), false, decodeUrl)) found.push(`پارامتر «${name}» نشانی`);
      }
      if (stop === end) break;
      start = stop + 1;
    }
  }

  if (typeof c.envelope === "string") {
    const env: string = c.envelope;
    const menv = masked(env);
    const element = /<(?:[\w.\uE000-]+:)?([\w.\uE000-]+)(?:\s[^<>]*)?>((?:[^<]|<!\[CDATA\[[\s\S]*?\]\]>|<!--[\s\S]*?-->|<\?[\s\S]*?\?>)*)<\/[^<>]*>/dg;
    for (const m of menv.matchAll(element)) {
      const [ls, le] = m.indices![1];
      const local = env.slice(ls, le);
      if (!m[1].includes(MASK) && !isCredentialValueName(local)) continue;
      const [ts, te] = m.indices![2];
      if (hasLiteral(xmlText(env.slice(ts, te), menv.slice(ts, te)), false, decodeXml)) found.push(`مقدار «${local}» در پاکت SOAP`);
    }
  }

  const body = typeof c.body === "string" ? c.body : c.body && typeof c.body === "object" ? JSON.stringify(c.body) : "";
  const mbody = masked(body);
  // a string that names nothing (skipped whole), or a property: its name quoted or written by a placeholder, its value a string or bare
  const property = /"(?:[^"\\]|\\.)*"(?!\s*:)|(?:"([^"\\]{1,100})"|(\uE000+))\s*:\s*(?:"((?:[^"\\]|\\.)*)"|([^\s,{}[\]"]+))/dg;
  for (const m of mbody.matchAll(property)) {
    const n = m[1] !== undefined ? 1 : m[2] !== undefined ? 2 : 0;
    if (n === 0) continue;
    const name = body.slice(...m.indices![n]);
    if (!m[n].includes(MASK) && !isCredentialValueName(name)) continue;
    const quoted = m[3] !== undefined;
    const raw = body.slice(...m.indices![quoted ? 3 : 4]);
    if (quoted ? hasLiteral(raw, false, decodeJson) : hasLiteral(raw, false, (s) => s, true)) found.push(`مقدار «${name}» در بدنهٔ درخواست`);
  }
  return found;
}

/** The secret values a connector's request reads ({{secret.name}}, {{toNumber(secret.name)}}). */
export function secretNames(c: Record<string, any> | null | undefined): string[] {
  if (!c) return [];
  const texts = [c.url, ...Object.values(c.headers ?? {}), typeof c.body === "string" ? c.body : c.body ? JSON.stringify(c.body) : "", c.envelope];
  const names = new Set<string>();
  for (const t of texts)
    if (typeof t === "string")
      for (const m of t.matchAll(PLACEHOLDER)) {
        let e = m[1].trim();
        const n = TO_NUMBER_OF.exec(e);
        if (n) e = n[1];
        const parts = e.split(".");
        if (parts.length === 2 && parts[0] === "secret" && isIdentifier(parts[1])) names.add(parts[1]);
      }
  return [...names].sort();
}
