# Web edition («نسخهٔ وب»): Vercel, Supabase, Google AI Studio

Raval's main edition is a server of the organisation's own: one installer on Windows Server, without the Internet. The
web edition is the **same server** for who has no server: a container on **Vercel Functions**, its database a project at
**Supabase**, its models those of **Google AI Studio**. How an owner sets it up, step by step, is
`docs/SETUP_WEB_FA.md`; the administration shows the same document («مدیریت» ← «راهنمای نسخهٔ وب»).

One code base, two editions: nothing is ported, no second web app. What differs is decided by `RavalOptions.Web.Enabled`
and lives in `App/Web`. A server of one's own runs none of it.

It is for getting to know Raval, for showing it and for small groups. Vercel's container runtime is still **Beta**, which
Vercel does not recommend for full production on any plan, and the data leaves the organisation's network: an
organisation's own work belongs on a server of its own, and the guide says so first.

## 1. What the host is like

| | Consequence |
|---|---|
| A process is **paused between requests**, stopped when nobody asks for five minutes, and there may be several | No loop, no timer, no held connection (hub, `LISTEN`) works. Work is done inside requests (§5), what other processes change is read from the database (§4) |
| Its disk is its own and goes with it | Files live in the database, the disk is a cache (§7) |
| A request body is at most 4.5 MB, and so is an answer, except a streamed one | Large uploads come in parts (§7); `WebHost.Streamed` drops the length of a large answer so that it is streamed |
| A request may take 300 s | A pass ends within 240 s (`WebEdition.WorkLimit`), a job's run within 3 min (`RunLimit`), a call to a model within 150 s (`ModelLimit`): §5 |
| Supabase is reached through its **transaction pooler** (6543): no session state, no prepared statements | `DbOptions.Pooled`; what needs a session (advisory locks of a session, `pg_dump`) goes to port 5432 (`DbOptions.SessionAddress`) |
| The way there is the Internet | The connection is encrypted (`sslmode=require` when the address says nothing); the database server's certificate is **not checked**, as Supabase signs it with a root of its own. The guide says so; `sslmode=verify-full` with a root certificate is not offered |
| The free plans have limits per month (requests, processor time, memory) | Nothing asks for work or news without a reason (§5, §6) |
| Supabase turns a database whose disk is nearly full read-only | Whoever is signed in goes on reading (`Sessions`, `DbErrors.ReadOnly`), what writes answers 503 `db_readonly` and says so; the health page warns from 400 MB on (`HealthRules.FreePlan`) |

`Dockerfile.vercel` is the image (Vercel picks the file by its name when the project's Root Directory is `raval`), and
`vercel.json` the region (`fra1`), the daily call of the timer and the Ignored Build Step. `functions` is left out on
purpose: the default limits are the ones above.

## 2. Configuration

Only from environment variables (`WebEdition.Apply`; there is no raval.json):

| Variable | |
|---|---|
| `RAVAL_WEB` | set by the image; empty, `0`, `off` and `false` leave it a server of one's own |
| `DATABASE_URL` | the pooler's address as Supabase shows it. Its password may be pasted raw. The direct address (IPv6 only) is refused with an explanation |
| `DATABASE_SESSION_URL` | only for a pooler other than Supabase's: the address that holds a session |
| `APP_SECRET` | the master key (`MasterKeyOf`: 64 hex digits or 44 base64 characters are the key itself, any other text is hashed). Never changed: the stored secrets are encrypted with it |
| `CRON_SECRET` | what the timer sends as a bearer token |
| `SETUP_TOKEN` | the code of the first run (`/?token=…`), of no use afterwards |

A variable that is missing or wrong never stops the deployment: `WebHost.NotConfigured` answers every request with 503 and
a page that names each variable and what to do (never a value).

## 3. Start

The process listens at once; the first request of the API prepares the database (`WebStart`: pending migrations under the
migrator's lock, the built-in seed once) and whoever asks meanwhile waits up to 25 s, then hears 503 `starting` or
`migrating` with `Retry-After`. A database that does not answer is told by its kind (`WebStart.Told`: `db_auth`,
`db_tenant`, `db_circuit`, `db_busy`, `db_name`, `db_readonly`, `db_host`, `db_unreachable`) in Persian, never in the
database's own words. The browser shows these and asks again (`web/src/app/auth.tsx`).

The first administrator is made with `SETUP_TOKEN`; the address they came by becomes «نشانی عمومی سامانه».

## 4. What another process changed

Migration 0620: triggers write a row into `core.change_events` when something is changed that a process keeps in a cache
(settings, sessions, people, rights, groups, AI services …); they do nothing in a database without the row `edition` of
`core.web_state`. `WebCaches.Check` reads the new rows at most every two seconds, before a request or a pass decides
anything, and drops what they name; after five minutes without a look it drops everything. So a session ended, a right
taken back or a setting saved in one process holds in the others within two seconds. A module with a cache of its own
registers an `IWebCache`, and its table gets a trigger in a new migration.

## 5. Work

`JobWorker`'s loops do not run. A **pass** (`WebWork.Run` → `JobWorker.Drain`) does the queue's upkeep, runs what is due
in every lane by the same rules as the loops, then what other modules do in loops (`IWebUpkeep`), and writes what they
hold in memory (`IWebFlush`, also at the end of every request).

A pass takes up new jobs for 25 s (`Claiming`), then waits for those it runs. A run lasts three minutes at most
(`RunLimit`, whatever the kind's own limit is) and its grace 18 s, so the last one taken up has ended before the pass does
(25 + 180 + 18 < 240): work that never fits is a failed attempt and, after the last, a dead job that is told, instead of
beginning again in every pass. **Work that may take longer goes on in steps**: a handler does a part, keeps how far it came
with what it did (`JobContext.Keep(tx, state)`, in the transaction of the step) and returns `JobOutcome.Continue`; so do
the nightly insights and a scheduled report with many recipients. `JobContext.OutOfTime` and `LastAttempt` tell a handler
that must leave something behind (a document marked as failed) why it ends.

Whoever asks while a pass of this process still takes up jobs is heard by it (`JobWorker.Intake`: it looks at the queue
again at once, also while it waits for a long run) and told to come back (`{ran: 0, more: true, wait: 5}`). Past its 25 s
a second pass runs beside it: a person's upload does not wait for somebody else's long summary. The two share the lanes'
places (one at a time looks for free ones and takes jobs for them). Before the jobs a pass claimed run, it reads what other
processes changed (§4): a job may have been queued together with the change it is about.

Who asks for a pass:

- **the timer**: `pg_cron` with `pg_net` in the Supabase project calls `/api/cron/tick` every minute with `CRON_SECRET`
  (Vercel's own, once a day on the free plan, is the fallback). The health page warns when it does not come;
- **the browser** of a person whose request queued work that is due, or wrote something a regular round reads
  (`IWebOutbox`: the rules' outbox). The answer of such a request carries `X-Raval-Work: 1`, the page then sends
  `POST /api/work/tick` and goes on as the answer says (`{ran, more, wait}`, `web/src/app/work.ts`). A pass answers when
  its last run has ended, minutes later perhaps: for work queued meanwhile the page asks beside it, a second after, with
  three passes open at most;
- **any open page**, when `GET /api/live` says that work has waited for 10 s, or a regular round for 90 s (no timer).

Regular rounds (`AddRecurringJob`) count neither in `ran` nor in `wait`: some keep themselves going every few seconds,
and a page that asked again for their sake would never stop. They run in every pass; a pass a browser asks for lets them
take their turn at once. A page that hears `more` and sees nothing run waits longer each time (up to 30 s) and stops after
six such answers: the next request that queues work, or the timer, starts it again.

A new hosted service goes into `WebHost.On` (it may run while requests are served) or `WebHost.Off` (with what does its
work here); `WebHostTests` fails until it is in one of them.

## 6. Live news

No hub. `LiveFeed` keeps each event for 15 minutes in `core.live_events`; `GET /api/live?after=<id>` answers
`{last, missed, events, work}`: this person's events and everyone's, those of the last seconds again (one committed late
may have a lower id), 200 at most, `missed` when there were more. Pages ask every 20 s, every 45 s when nobody has touched
them for five minutes, never while the tab is hidden (`web/src/app/news.ts`, behind the same `useLiveEvent`). Events of one
answer come together: a handler without an argument is called once for all of them.

## 7. Files

`BlobContent` keeps the content of every file in `core.blob_chunks` (1 MB pieces, by SHA-256), written in the transaction
of its row. `BlobStore.Here` fetches it onto this process's disk before it is read and checks it; code that opens a blob's
file goes through `Here` (or `ReadAll`).

An upload larger than about 4 MB is sent in parts: `PUT /api/uploads/{id}/{n}` (4.4 MB each, 100 at most), then the
request itself without a body and with `X-Raval-Upload: {id}/{count}` and `X-Raval-Upload-Type`
(`web/src/app/uploads.ts` does it for `api.upload`). Parts belong to who sent them, count against the largest file of the
settings (twice that per person) and are given up, all of an upload together, when none came for ten minutes.

## 8. What is not here

Backups, hardware, the key's escrow, antivirus, Active Directory, Windows sign-in, the bundled models and their files:
their endpoints answer 409 `not_in_web_edition`, and the web app leaves their pages out (`isWeb()`,
`web/src/app/edition.ts`). Backups are Supabase's, or the owner's own `pg_dump` on port 5432 (the guide's section 6).
The audit log is never shortened: old events are deleted only once they are archived in a file, and there is no folder
for it (`AuditChain.Prune`); the retention page says so.
Demo mode has nobody to sign in (its accounts come with the demo package, which only a server of one's own restores): its
settings are not shown, and no page asks for its accounts.

Nobody is ever at the server's console (`WebHost.Client`): the client's address is the one the host's proxy names, and a
loopback one is never believed. In place of `raval reset-admin` and `raval reset-security`, the owner of the database runs
`select iam.reset_admin('NAME')` and `select iam.reset_security()` in Supabase's SQL editor (audited and announced like
the commands; only the database's owner may call them).

**The sign-in page is open to the whole Internet**, so wrong passwords do not lock an account there as on a server of
one's own, where anybody who knows a name could keep its owner out (`Core/Auth/SignInLock.cs`, table
`iam.sign_in_failures`): the policy's number of tries locks the name for the network they came from alone (an IPv4
address, an IPv6 /64), twenty times as many from everywhere together lock it for all, never an emergency account.

- A try is **taken before its password is looked at**, one of its network's and one of those all networks have together, and
  given back once the password was right (or was not looked at after all): a hundred tries sent at once, from one network or
  from many, are looked at no more often than a hundred sent one by one. So more people than the policy's tries who sign in
  to one account with the right password at the very same moment, from one network, are not all let in: who comes too late is
  told to try again, and a moment later gets in.
- Who hangs up is counted as who waits for the answer: what a refused try leaves behind is written without the request's
  token (on a server of one's own too, `AuthModule.CountFailure`), and once the password was right the sign-in is finished
  without it. Half done it would give the tries back and leave neither a session nor a line in the audit log, and the next
  answer would tell, to nobody but the guesser, that one of the guesses was right.
- The owner's sign-in gives back the tries of their own network only, or a stranger would learn from the others' lifting
  that the name exists; of all networks together it gives back its own try, and lifts no lock but the one that try had set.
  An administrator's unlock or new password and `iam.reset_admin` lift them all.
- While a name is locked for all, the guesses at an emergency account are counted (by their network) only until that lock
  ends: nobody else's are counted then, and the answers afterwards would tell which name it is.
- Names that nobody has, and accounts whose password is not looked at, are counted alike, answered alike and take as long
  (`PasswordHasher.Nobody`).
- Guesses at an emergency account from outside the allowed networks are counted apart (`SignInLock.FromOutside`), so the
  alert comes however many tries the audit log still lists: it lists the first 50 refused tries of a network within the
  lockout's minutes and then one `auth.login_flood`, because it takes no deletion and a stranger must not fill the database.

## 9. Google AI Studio

One card of the AI page («مدیریت» ← «هوش مصنوعی» ← «Google AI Studio»), in the web edition, whose AI page opens with it; a
server of one's own that may reach Google adds it like any other service. Paste the key, choose models in order, test: the
key is kept when a chat model answers, or would if it did not rest just now. `GoogleAdmin` (`/api/ai/admin/google`) writes
ordinary rows of `ai.providers` and `ai.models`, so routing, limits and the queue are those of every service: chat through
Google's OpenAI-compatible address, embeddings through `:batchEmbedContents` (`GoogleApi`). A model whose quota is used up
rests until Google says and the next of the list answers; what Google's rules on content refuse is refused once, not asked
of every model in turn. `ConnectionTest` says in Persian what Google answered.

## 10. Checks

- `tests/Raval.Tests/WebHosting`: the environment, the start, and two processes on one database.
- `RAVAL_TEST_POOLER` runs any test through a transaction pooler (`TestDb.ThroughPooler`): what such a pooler refuses
  shows only there. Dumps, `LISTEN` and sessions' locks cannot pass through one by design.
- CI job `web-edition`: builds the image and goes through a first run with two containers of it
  (`packaging/scripts/web-edition-smoke.mjs`).
- `web/src/modules/admin/setupGuide.test.ts` holds the guide to the names the code uses.

Measured with one processor (January 2027): 3 s from nothing to the first answer, 212 MB, 4 ms a pass with nothing to do,
2 ms a look at the news.
