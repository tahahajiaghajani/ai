// The web edition's image (Dockerfile.vercel) as its host runs it: two processes of it on one empty database, gone through as
// its owner would — the first run with the code of the project, work asked for by the browser and by the timer, a file and a
// large upload that cross from one process to the other, a printed form. Node's own modules only.
// usage: node web-edition-smoke.mjs http://127.0.0.1:8081 http://127.0.0.1:8082   (CRON_SECRET and SETUP_TOKEN as the processes have them)
import { randomBytes, randomUUID } from "node:crypto";

const bases = process.argv.slice(2);
const { CRON_SECRET, SETUP_TOKEN } = process.env;
if (bases.length !== 2 || !CRON_SECRET || !SETUP_TOKEN) {
  console.error("usage: CRON_SECRET=… SETUP_TOKEN=… node web-edition-smoke.mjs URL URL");
  process.exit(2);
}
const [one, two] = bases;
let cookie = "";

async function call(base, method, path, { json, body, headers = {}, token = true } = {}) {
  const r = await fetch(base + path, {
    method,
    redirect: "manual",
    headers: {
      ...(token ? { "X-Raval-Request": "1" } : {}), ...(cookie ? { Cookie: cookie } : {}), ...(json ? { "Content-Type": "application/json" } : {}), ...headers,
    },
    body: json ? JSON.stringify(json) : body,
    signal: AbortSignal.timeout(60_000),
  });
  for (const c of r.headers.getSetCookie()) if (c.startsWith("raval_session=")) cookie = c.split(";")[0];
  const bytes = Buffer.from(await r.arrayBuffer());
  const text = bytes.toString();
  let value = null;
  if (r.headers.get("content-type")?.includes("json")) value = JSON.parse(text);
  return { status: r.status, headers: r.headers, bytes, text, value };
}

let failed = 0;
function check(what, good, found) {
  if (!good) failed++;
  console.log(`${good ? "ok  " : "FAIL"} ${what}${good ? "" : `: ${typeof found === "string" ? found.slice(0, 400) : JSON.stringify(found)?.slice(0, 400)}`}`);
  return good;
}

async function until(what, done, seconds = 60) {
  let last;
  for (const end = Date.now() + seconds * 1000; Date.now() < end;) {
    try {
      last = await done();
      if (last?.ok) return last.value;
    } catch (e) {
      last = String(e?.cause ?? e);
    }
    await new Promise((r) => setTimeout(r, 500));
  }
  check(what, false, last);
  process.exit(1);
}

// ---- the start: pages at once, the API once the database is prepared
for (const base of bases) {
  await until(`${base} answers`, async () => {
    const r = await call(base, "GET", "/api/health");
    return { ok: r.status === 200, value: r.value, text: r.text };
  }, 120);
}
const page = await call(one, "GET", "/admin/setup-guide");
check("the web app is served for any of its addresses", page.status === 200 && page.text.includes('id="root"'), page.status);
const meta = await until("the database is prepared", async () => {
  const r = await call(one, "GET", "/api/meta");
  return { ok: r.status === 200, value: r.value, text: r.text };
}, 180);
check("it is the web edition, on its first run", meta.edition === "web" && meta.firstRun === true, meta);

// ---- the first administrator, with the code of the project
const admin = { username: "admin", displayName: "مدیر سامانه", password: "Smoke-Test-Pass-1405", orgName: "سازمان نمونه" };
const wrong = await call(one, "POST", "/api/setup/first-admin", { json: { token: "not the code", ...admin } });
check("another code makes no administrator", wrong.status === 403, wrong);
const made = await call(one, "POST", "/api/setup/first-admin", { json: { token: SETUP_TOKEN, ...admin } });
check("the project's code makes the first one", made.status === 200, made.text);
const me = await call(two, "GET", "/api/auth/me");
check("who is signed in at the other process too", me.value?.user?.username === "admin", me.text);
const general = await call(two, "GET", "/api/admin/settings/general");
check("the address of the first visit is the site's", general.text.includes(JSON.stringify(one)), general.text);

// ---- work: what a request queues is done by the pass its browser asks for, through any process
const asked = await call(one, "POST", "/api/admin/retention/run", { json: {} });
check("a request that queues work says so", asked.status === 200 && asked.headers.get("x-raval-work") === "1", asked.text);
await until("the work is done", async () => {
  await call(two, "POST", "/api/work/tick");
  const r = await call(one, "GET", "/api/admin/retention/status");
  return { ok: r.value?.lastRun?.status === "done", value: true, text: r.text };
});
check("the work is done by a pass of the other process", true);
const shut = await call(one, "GET", "/api/cron/tick", { token: false });
const timer = await call(one, "GET", "/api/cron/tick", { token: false, headers: { Authorization: `Bearer ${CRON_SECRET}` } });
check("the timer comes in with its secret only", shut.status === 401 && timer.status === 200 && timer.value?.ok === true, [shut.status, timer.text]);
const news = await call(two, "GET", "/api/live");
check("the news is there to be asked for", typeof news.value?.last === "number", news.text);

// ---- files: kept in the database, so one process reads what another stored; larger than a request may be, in parts
function form(content, name) {
  const boundary = "----raval" + randomUUID();
  const head = `--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${name}"\r\nContent-Type: application/pdf\r\n\r\n`;
  return { body: Buffer.concat([Buffer.from(head), content, Buffer.from(`\r\n--${boundary}--\r\n`)]), type: `multipart/form-data; boundary=${boundary}` };
}
const small = randomBytes(300_000);
const sent = form(small, "small.pdf");
const stored = await call(one, "POST", "/api/files", { body: sent.body, headers: { "Content-Type": sent.type } });
const back = await call(two, "GET", `/api/files/${stored.value?.[0]?.id}`);
check("a file of one process is read in the other", back.bytes.equals(small), [stored.text, back.status]);
const large = randomBytes(9_000_000);
const parts = form(large, "large.pdf");
const upload = randomUUID();
let n = 0;
for (let at = 0; at < parts.body.length; at += 4_000_000, n++) {
  const r = await call(bases[n % 2], "PUT", `/api/uploads/${upload}/${n}`, { body: parts.body.subarray(at, at + 4_000_000), headers: { "Content-Type": "application/octet-stream" } });
  if (r.status !== 200) check(`part ${n}`, false, r.text);
}
const whole = await call(two, "POST", "/api/files", { headers: { "X-Raval-Upload": `${upload}/${n}`, "X-Raval-Upload-Type": parts.type } });
const again = await call(one, "GET", `/api/files/${whole.value?.[0]?.id}`);
check("a large upload arrives in parts and is whole", again.bytes.equals(large), [whole.text, again.status]);

// ---- a form, a record and its print (the PDF library's native part is the image's own)
const ws = await call(one, "POST", "/api/workspaces", { json: { key: "smoke", name: "فضای آزمون" } });
const empty = await call(one, "POST", "/api/forms", { json: { workspaceId: ws.value?.id, key: "smoke", title: "فرم آزمون", kind: "list" } });
const formId = empty.value?.id;
const detail = await call(one, "GET", `/api/forms/${formId}`);
const schema = { components: [{ type: "text", key: "title", label: "عنوان", required: true }, { type: "currency", key: "amount", label: "مبلغ" }] };
const saved = await call(one, "PUT", `/api/forms/${formId}`, { json: { schema, rev: detail.value?.draftRev } });
const published = await call(one, "POST", `/api/forms/${formId}/publish`, { json: { note: "نسخهٔ نخست" } });
const record = await call(two, "POST", `/api/forms/${formId}/records`, { json: { data: { title: "قرارداد نمونه", amount: 1250000 } } });
check("a form is made in one process and filled in the other", record.status < 300 && record.value?.id, [ws.status, empty.text, saved.text, published.text, record.text]);
const printed = await call(two, "POST", `/api/forms/${formId}/records/${record.value?.id}/print`, { json: {} });
check("and printed", printed.bytes.subarray(0, 5).toString() === "%PDF-", printed.text);

// ---- what the owner sees on the health page
const health = await call(one, "GET", "/api/admin/health");
const checks = health.value?.checks ?? [];
console.log("     " + checks.map((c) => `${c.key}=${c.status}`).join(" "));
check("nothing on the health page is critical", checks.length > 0 && !checks.some((c) => c.status === "critical"), checks.filter((c) => c.status === "critical"));
check("the database and the timer are well", ["db", "timer"].every((k) => checks.some((c) => c.key === k && c.status === "ok")), checks);

console.log(failed ? `${failed} checks failed` : "the web edition's image works");
process.exit(failed ? 1 : 0);
