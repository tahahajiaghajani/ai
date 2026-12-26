# Raval load test harness

A .NET 10 console program (`raval-loadtest`) that drives a running Raval server with virtual users and measures what
the server does with them: latency histograms per endpoint group and HTTP status, latency over time, the resource
governor, the AI scheduler, the job queue, PostgreSQL connections, lock waits and deadlocks, and the integrity of what
was written (record and case numbers). It embeds a mock OpenAI-compatible model server, so the AI paths (queueing,
priorities, fairness, `429` + `Retry-After`, cancellation) can be tested without a GPU.

It uses no package beyond the server's own (Npgsql for the database checks; Kestrel for the mock comes with the
ASP.NET Core shared framework). Requests carry Persian content (names, loan requests, questions, regulation texts).

## What it measures

| Piece | How |
|---|---|
| Virtual users | Each has its own connections bound to a distinct loopback source address (`127.0.x.y`), its own session cookie and the `X-Raval-Request` header, so the server sees one client address per person, as in a bank's network. Ramp-up, duration and think time are options. |
| Latency | Log-bucketed histograms (1 % precision) per endpoint group × status (`ERR_TIMEOUT`, `ERR_CONN` for transport failures), plus p50/p95/p99 per 15-second window for office, AI and probe traffic. |
| Probes | `/api/health` and `/api/auth/me` every second (thread-pool starvation shows here first); a process with a 1-second timer every 10 s (engine-lane latency); in the AI scenarios a process whose service task calls the model (the engine lane waiting on AI). |
| Server | Every 2 s: load average, RSS/threads/CPU of the server process (`--server-pid`), `/api/admin/resources` (governor pressure, throttled lanes), `/api/ai/admin/queue` (waiting/running per class), PostgreSQL `pg_stat_activity` of the test database (connections, lock waits, idle in transaction, longest transaction), `core.jobs` (backlog per lane, oldest due job, expired leases), `pg_stat_database` deadlocks and rollbacks. |
| After a run | `ai.usage` by priority/feature/status (queue times), fairness between assistant users (Jain index), job dispatch lag per lane, automation lag (record written → run finished), engine probe durations, duplicate record/case numbers, stuck jobs; the mock's counters; WRN/ERR lines of the Raval log and lock waits, deadlocks and slow statements in the PostgreSQL log during the run. |
| Mock model server | `/v1/models`, `/v1/chat/completions` (SSE at a fixed tokens per second, or one JSON answer; JSON-schema answers are synthesised from the schema), `/v1/embeddings` (deterministic vectors). Fixed capacity per pool (chat, embeddings, or one shared pool): over it, `429` with `Retry-After`. It records the highest concurrency it saw, the `429`s it sent, refused requests sent again before their `Retry-After`, streams the client abandoned and the `max_tokens` it was asked for. `GET /mock/stats`, `POST /mock/config` (capacity, speed at run time). |

Each run writes `<out>/<scenario>[-label]-<time>.txt` (the report) and `.json` (the numbers).

## Build

```bash
cd raval/server/tools/Raval.LoadTest
dotnet build -c Release
BIN=$PWD/bin/Release/net10.0/raval-loadtest
```

## Prepare a server

```bash
S=/tmp/raval-load                       # any scratch folder
cd raval/server && dotnet publish src/Raval.Server -c Release -o $S/app
cd ../web && npm ci --no-audit --no-fund && npx vite build && cp -r dist/. $S/app/wwwroot/
PGPASSWORD=raval createdb -h 127.0.0.1 -U raval raval_load2
# optional, the test database only: log lock waits (> deadlock_timeout) and statements slower than 2 s
psql -h 127.0.0.1 -U raval -d postgres -c "alter database raval_load2 set log_lock_waits = on" -c "alter database raval_load2 set log_min_duration_statement = 2000"
$S/app/raval dev-init --data-dir $S/data --db-name raval_load2 --db-user raval --db-password raval --http-port 5280
RAVAL_DATA_DIR=$S/data RAVAL_AI__RUNTIME=off nohup $S/app/raval serve > $S/server.log 2>&1 & echo $! > $S/server.pid
```

Start the mock model server and leave it running for the whole session (the provider points at it):

```bash
nohup $BIN mock --port 18555 --chat-capacity 2 --embed-capacity 2 --tps 25 --answer-tokens 120 > $S/mock.log 2>&1 &
```

Seed (first administrator from loopback, 4 org units, 3 groups, 120 people `lt001`…`lt120` — the first 40 are
approvers — a workspace open to everyone, a published 14-field loan form, the approval process «تأیید درخواست تسهیلات»
(start form + one task for the approvers' group), a 1-second timer process, a process with an AI task, a library with
8 Persian regulations and automatic summaries, a saved report, an automation rule on new records, the mock as an
OpenAI-compatible provider with chat and embedding models and 2 concurrent requests, 1500 records and 200 cases):

```bash
$BIN seed --state $S/state.json --users 120 --approvers 40 --records 1500 --cases 200
```

The seed also moves the off-peak window away from now (the scenarios are peak hours) and raises the automation limit of
runs per rule per hour (`--rule-hour-limit`, default 100000; `0` keeps the server default of 1000).

Common options of every scenario:

```bash
COMMON="--state $S/state.json --out $S/results --server-pid $(cat $S/server.pid) --server-log $S/data/logs \
        --pg-log /var/log/postgresql/postgresql-16-main.log"
```

Before each run the harness waits (up to 10 minutes) while the load average is above 8 (`--max-load`); the report shows
the load average at start and end and in every monitor sample, so a busy shared machine can be told apart from the server.

## Scenarios

### a. Mixed office load

People sign in, then loop: kartable and counts, open a task (approvers claim and complete it), record lists with a
filter and with an RQL query, a record, a new record, a new case, a document search, the home page endpoints, a saved
report — with think time between steps.

```bash
$BIN office $COMMON --users 25  --duration 180 --ramp 30 --think 1-3 --label u25
$BIN office $COMMON --users 50  --duration 180 --ramp 30 --think 1-3 --label u50
$BIN office $COMMON --users 100 --duration 180 --ramp 30 --think 1-3 --label u100 --shared-ip-logins 30
```

`--shared-ip-logins N` first signs N people in from one address (`127.0.0.1`), as a bank behind one reverse proxy or NAT
would; look at group `auth.login.one_address`.

Every signed-in person keeps the live hub connection a browser keeps (`--no-live` turns it off). With `--live-refetch`
each person also behaves like the web app's open kartable page: every `kartable.changed` push refetches the kartable
list and counts at once, a newer push cancelling the refetch in flight (`useKartableLive`); look at `live.refetch.*`.

### b. AI peak hour

30 people ask the assistant (`POST /api/ai/chat`, SSE), 20 keep doing scenario a, 2 upload documents (embeddings and
summaries in the background), one greedy person asks 6 questions at a time. For the run the AI queue limit is set to 15
(`--max-queue`) and the daily quota to 6000 tokens (`--quota`), restored afterwards. 6 % of the questions are abandoned
while queued and 6 % after three text chunks (`--cancel-queued`, `--cancel-streaming`). From second 130
(`--provider-429-at`) the mock serves one chat call at a time while Raval still allows two, so the provider's own `429`
and `Retry-After` are exercised.

```bash
$BIN ai-peak $COMMON --ai-users 30 --office-users 20 --uploaders 2 --greedy 6 --duration 180
```

Look at: `ai.chat` statuses, `ai.refused429.*` (Persian message, `Retry-After` header, reason), queue positions, the
mock's highest concurrency and early retries, `ai.usage` queue times per class, fairness, office latency against run a,
the probes.

### c. Memory pressure

The memory thresholds are `resources.memoryHighPercent` / `resources.memoryCriticalPercent` in `raval.json`
(`RavalOptions.Resources`, read by `ResourceGovernor` at start). Set them below the machine's current memory load,
restart, run a short AI peak, then restore and run again:

```bash
$BIN set-thresholds --data-dir $S/data --high 5 --critical 95     # High pressure (background lanes and AI paused)
kill $(cat $S/server.pid); RAVAL_DATA_DIR=$S/data RAVAL_AI__RUNTIME=off nohup $S/app/raval serve >> $S/server.log 2>&1 & echo $! > $S/server.pid
$BIN pressure $COMMON --server-pid $(cat $S/server.pid) --duration 60 --label high

$BIN set-thresholds --data-dir $S/data --high 5 --critical 10     # Critical pressure (only interactive AI, brownout)
# restart as above
$BIN pressure $COMMON --server-pid $(cat $S/server.pid) --duration 60 --label critical

$BIN set-thresholds --data-dir $S/data --high 85 --critical 93    # back to the defaults
# restart as above
$BIN pressure $COMMON --server-pid $(cat $S/server.pid) --duration 60 --label recovered
```

The pressure runs keep the server's AI queue limit (200) and start a case of the AI-task process every 15 s
(`--ai-task-every`): its service task calls the model at Background priority from the engine lane, next to the 1-second
timer probe. Look at: governor pressure samples and throttled lanes, the ingest/AI backlog in `core.jobs`, `ai.usage`
per class, the mock's `max_tokens` (brownout), the timer probe and the AI-task cases (engine lane), and whether the
backlog drains after recovery.

### d. Burst and recovery

100 people sign in within 2 s and work flat out for 10 s (30 % ask the assistant once), then nobody works for 90 s.

```bash
$BIN burst $COMMON --users 100 --burst 10 --quiet 90
```

Look at: the drain line (AI queue, due jobs, database connections), RSS and GC heap from peak to end, expired leases
and jobs running longer than 5 minutes.

### Other commands

```bash
$BIN check --state $S/state.json --minutes 60          # numbering duplicates, stuck and failed jobs
$BIN mock --port 18555 --shared-capacity               # one pool for chat and embeddings (a single GPU server)
curl -s -X POST localhost:18555/mock/config -d '{"chatCapacity":1}'
```

## Clean up

```bash
kill $(cat $S/server.pid); pkill -f "raval-loadtest mock"
PGPASSWORD=raval dropdb -h 127.0.0.1 -U raval raval_load2
```
