# TxnWatch

A learning project: a .NET 10 back end that watches bank transactions for anti-money-laundering (AML)
patterns, built one milestone at a time. **All data is fake.** Nothing here touches a real bank,
real customers or real money.

- **Milestone 1:** a local Kafka in Docker, and `TxnWatch.Generator`, a worker that produces fake transactions to
  Kafka keyed by account, injects four AML patterns (and a near-miss for each) at a configurable rate, and fires any
  of them on demand.
- **Milestone 2:** `TxnWatch.Monitor`, a Kafka consumer group (`aml-monitor`) that evaluates the four
  rules over event-time windows and saves transactions and alerts to PostgreSQL. It is idempotent (a redelivered
  message is recognised and skipped), sends messages that can never succeed to a dead-letter topic, and pauses
  instead of failing while PostgreSQL is down. A `report` command proves after a crash that nothing was missed and
  nothing was alerted twice.
- **Milestone 3:** logs from both programs go to a local **Splunk** (optional, its own compose profile)
  through its HTTP Event Collector, over verified TLS, with account ids masked. Every transaction carries one
  **TraceId** from the generator through Kafka to the monitor's logs, its database row, its alert and its dead
  letter, so one search shows a single transaction's whole journey. A Splunk app in the repo adds a dashboard, saved
  searches and a dead-letter alert.
- **Milestone 4 (this one):** `TxnWatch.Api`, where a signed-in reviewer lists alerts and closes them, protected by
  **Microsoft Entra ID** with two app roles (reader, reviewer). A reader closing an alert gets 403; a reviewer gets
  200, and the alert records who (from the token), when, the outcome and the reason. Two reviewers closing the same
  alert at once: one 200, one 409. Entra is set up by hand with a [portal guide](docs/entra/setup-by-hand.md), and
  checked (or recreated) by `scripts/Setup-Entra.ps1`.

See [BUILD_NOTES.md](BUILD_NOTES.md) for every design decision and what each one simplifies.

```
 dotnet run (host)                           Docker (docker compose)
┌──────────────────────┐ 127.0.0.1:9092   ┌───────────────────────────────┐
│ TxnWatch.Generator   │ ───────────────▶ │ kafka (KRaft, 1 node)         │
│  stream ─┐           │ key = accountId  │  ├─ transactions      3 parts │
│  demo   ─┴ producer  │ + traceparent    │  └─ transactions.dlq  1 part  │
└──────────────────────┘                  │ kafka-init (creates topics)   │
┌──────────────────────┐ ◀─ consume ───── │ kafka-ui  ◀── 127.0.0.1:8081  │
│ TxnWatch.Monitor     │ ── dead letters ▶│                               │
│  group aml-monitor   │                  │ postgres 18                   │
│  rules → alerts      │ 127.0.0.1:5435 ─▶│  transactions, alerts         │
│  report              │             ┌──▶ │  (trace_id on both; review    │
└──────────────────────┘             │    │   columns on alerts, M4)      │
┌──────────────────────┐ list, view, │    │                               │
│ TxnWatch.Api (M4)    │ close ──────┘    │                               │
│  https://localhost:  │                  ├ - - - - profile "splunk" - - -┤
│  7243, /scalar/v1    │                  │ splunk 10.6.2                 │
└──────────────────────┘                  │  index txnwatch, TxnWatch app │
  all three programs' logs, JSON over     │  web UI ◀── 127.0.0.1:8000    │
  HTTPS (HEC, 127.0.0.1:8088, token) ───▶ │ splunk-certs, splunk-init     │
                                          └───────────────────────────────┘
 Microsoft Entra ID (cloud): the docs page signs users in (authorization code + PKCE);
 the API checks their tokens against Entra's published keys. Nothing of Entra runs locally.
```

(Ports as in `.env.example`; without a `.env` the defaults would be 8080 and 5432. Splunk's REST port, 8089, is
on `127.0.0.1` too.)

## The four patterns

| Pattern | Fires when | Near-miss (must not fire) |
|---|---|---|
| Large cash | one cash transaction of $10,000.00 or more | one cash deposit of $9,999.99 |
| Structuring | 3+ cash deposits of $8,000–$9,999.99 on one account within 24 h (event time) | only 2 such deposits |
| Velocity | more than 10 transactions on one account within 10 minutes | exactly 10 |
| High-risk country | counterparty country on the configured list | the same kind of wire to a country not on it |

Normal traffic is engineered never to fire any of these, so every alert comes from an injected scenario.
That makes the monitor measurable against an answer key, but it also means its alert numbers say nothing about
real-world false-positive rates. See [BUILD_NOTES](BUILD_NOTES.md#normal-traffic-is-engineered-never-to-trigger-a-rule).

## Prerequisites

- Windows, macOS or Linux with **Docker Desktop** (or Docker Engine with Compose v2).
- **.NET SDK 10.0.100 or later in the 10.0 line**. `global.json` selects it even if other SDKs are installed.
- About **1.8 GB of disk** for the three images (`apache/kafka:4.4.0` ≈ 705 MB, `kafbat/kafka-ui:v1.5.1` ≈ 619 MB,
  `postgres:18.7-alpine3.24` ≈ 434 MB), plus the Kafka and PostgreSQL volumes (Kafka is bounded by 3-day retention).
- Free ports **9092** (Kafka), **8081** (Kafka UI) and **5435** (PostgreSQL), or whatever you set in `.env`.
- Only for [Splunk](#splunk-milestone-3-optional): another **7.82 GB of disk** for its image, about **1.5 GB of
  RAM**, and ports 8000, 8088 and 8089. Without it, both programs log to the console only.
- Only for [the alerts API](#the-alerts-api-milestone-4): a Microsoft Entra directory you administer (Entra ID Free
  is enough: no Azure subscription, nothing billed), the **Azure CLI**, the ASP.NET Core dev certificate trusted, and
  port **7243** free.
- Only if you change the database schema: `dotnet tool restore` once, for the pinned EF Core tools (see
  [Changing the database schema](#changing-the-database-schema)). Running the apps doesn't need it: in
  Development the monitor applies its migrations itself.

All three ports are published on `127.0.0.1` only, so the plaintext broker, the login-free UI and the
development database aren't reachable from your network.

## Run it (PowerShell)

Create your local `.env`. It's **required** now: it holds the PostgreSQL credentials (development values for fake
data) and the host ports. It's git-ignored, so edit the ports there if they're taken on your machine:

```powershell
Copy-Item .env.example .env
```

Start Kafka, create the topics, start Kafka UI and PostgreSQL:

```powershell
docker compose up -d
```

Check it. `kafka` and `postgres` should be `healthy` and `kafka-init` should be `Exited (0)`:

```powershell
docker compose ps -a
```

Open Kafka UI at http://localhost:8081. You should see `transactions` (3 partitions) and `transactions.dlq`
(1 partition).

### The monitor

Start it in its own terminal. In Development (which `dotnet run` uses) it creates the database tables itself, then
joins the consumer group. Look for `Database ready` and `Assigned +[0,1,2], now owns [0,1,2]`:

```powershell
dotnet run --project src/TxnWatch.Monitor
```

Every 10 s it logs `Processed, redelivered, alerts, dead-lettered, paused`, and each alert is logged as
`ALERT <rule>: <reason>` with the partition, offset, account, transaction id and trace id. Ctrl+C finishes the
current message, commits offsets and leaves the group.

### Fire the patterns

In a second terminal, fire all eight scenarios. It prints the AccountId and each TransactionId, partition and
offset; the monitor logs one `ALERT` for each of the four patterns and nothing for the near-misses:

```powershell
dotnet run --project src/TxnWatch.Generator -- demo all
```

Or one at a time, or list them:

```powershell
dotnet run --project src/TxnWatch.Generator -- demo structuring
```

```powershell
dotnet run --project src/TxnWatch.Generator -- demo list
```

Find a demo's messages in Kafka UI: **Topics → transactions → Messages**, type the AccountId (e.g. `DEMO-3F9A2C71B0`)
in **Search**. Every message for that account is on the same partition, in order. Expand one and open
**Headers** to see `traceparent` and `x-demo-scenario`. The monitor uses that header only to fill a column the
report reads; no rule looks at it.

Or run the continuous stream (Ctrl+C stops it after flushing anything in flight):

```powershell
dotnet run --project src/TxnWatch.Generator
```

### The report

Reads both topics from Kafka and everything from PostgreSQL, prints alerts per rule and per scenario, the DLQ and
the consumer lag, then runs five checks. Exit code 0 means all passed, 4 means a check failed, 2 means Kafka or
PostgreSQL couldn't be read. It changes nothing and never joins `aml-monitor`:

```powershell
dotnet run --project src/TxnWatch.Monitor -- report
```

The checks: no duplicate alerts; every injected trigger batch detected exactly once; no alerts on near-misses or
normal traffic; every message below the group's committed offsets is in PostgreSQL or the DLQ (commits never ran
ahead of the writes); every broken-message demo is in the DLQ with its expected reason. If the monitor is still
catching up, the report shows the lag and says so.

### Broken messages and the dead-letter queue

Four kinds of broken message, each a different path through the monitor: truncated JSON, `schemaVersion: 99`,
a negative amount, and an amount too large for the database (which fails 3 times, then goes to the DLQ):

```powershell
dotnet run --project src/TxnWatch.Generator -- demo broken
```

The monitor logs `Dead-lettered as <reason> …` and keeps going. In Kafka UI, open **Topics → transactions.dlq →
Messages** and expand a record: the value is the original bytes, and the headers include `x-dlq-error-type`,
`x-dlq-error-message`, `x-dlq-original-partition`/`-offset` and `x-dlq-attempts`. Single demos:
`broken-json`, `broken-schema-version`, `broken-amount`, `broken-overflow`.

### Two monitors

A consumer group splits the 3 partitions among its members. Build once, then start each monitor with `--no-build`
in its own terminal. Without it, the second `dotnet run` tries to rebuild while the first monitor has the DLLs
open, and Windows refuses to overwrite them:

```powershell
dotnet build
```

```powershell
dotnet run --no-build --project src/TxnWatch.Monitor
```

Run that last command in two terminals. Within about 5 s the first logs `Revoked -[2], keeps [0,1]` (or similar)
and the second `Assigned +[2], now owns [2]`. Fire `demo all` and the alerts are split between them. Ctrl+C one of
them: it commits and leaves the group, and within a couple of seconds the other logs
`Assigned +[2], now owns [0,1,2]`.

That's the new consumer protocol (KIP-848), the default. To see the classic protocol's two-round cooperative
rebalance instead, run both monitors with these overrides. Use the separate group: one group shouldn't mix
protocols.

```powershell
dotnet run --no-build --project src/TxnWatch.Monitor -- --Monitor:GroupProtocol Classic --Monitor:GroupId aml-monitor-classic
```

A new group starts from the beginning of the topic. It re-reads everything, skips it all (already processed), and
dead-letters the broken messages a second time, marked with its own group in `x-dlq-consumer-group`. Delete the
group when you're done, with no monitor running in it:

```powershell
docker exec -e KAFKA_HEAP_OPTS="-Xms64m -Xmx64m" txnwatch-kafka /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:29092 --delete --group aml-monitor-classic
```

How the three rebalance styles differ, with the log lines from this demo, is in
[BUILD_NOTES](BUILD_NOTES.md#rebalancing-three-ways-in-plain-words).

### Crash test

With the stream running and the monitor processing, kill the monitor without warning:

```powershell
Stop-Process -Name TxnWatch.Monitor -Force
```

Start it again (`dotnet run --project src/TxnWatch.Monitor`). It joins the group but gets no partitions for
**about 45 seconds**: a killed process can't leave the group, so the broker waits for the session timeout before
it gives the dead member's partitions away. (Ctrl+C leaves at once, which is why a graceful stop hands over in a
second.) Then you'll see a few `Already processed: redelivered message skipped` lines: messages written to
PostgreSQL in the last few seconds before the kill, whose offsets weren't committed yet. Stop the generator, let the
lag reach 0, and run the report: 0 duplicates, every trigger batch detected once, and the committed-offset check
passes.

To kill one of two monitors instead, use the PID from its `Monitor starting (PID …)` line:
`Stop-Process -Id <pid> -Force`.

### Database outage

With the monitor running (and the stream, to see a backlog build up), stop PostgreSQL:

```powershell
docker compose stop postgres
```

The monitor retries the current message, then logs `OUTAGE: … Paused [0,1,2] and holding p0@…`. It keeps polling
Kafka so it stays in the group, but processes nothing, dead-letters nothing and commits nothing; the lag grows.
Start PostgreSQL again:

```powershell
docker compose start postgres
```

Within about 40 s it logs `Outage over: p…@… processed after …. Resumed [0,1,2]` and works through the
backlog. (The backoff between retries caps at 30 s, and with the database down each retry itself takes about 10 s,
so the next successful one can be up to ~40 s away.) The report afterwards: 0 duplicates, nothing missing.

### Tests

1,715 tests: 523 unit test methods, which the runner reports as 1,532 cases because theories run once per input
(mostly 25 random seeds per scenario), and 122 integration test methods (183 cases). Most integration tests start
their own Kafka and PostgreSQL containers with Testcontainers, so Docker must be running; they take about 2¼ minutes
and don't touch the compose stack. The API's integration tests sign their own test tokens, so they never need Entra.
Five report themselves skipped unless you ask for them: two need the compose Splunk (see
[The Splunk end-to-end test](#the-splunk-end-to-end-test)), three need real tokens (see
[The optional real-token test](#the-optional-real-token-test)). What each test class covers is in
[BUILD_NOTES](BUILD_NOTES.md#tests-and-ci).

```powershell
dotnet test
```

### Before you push

Look for this machine's real secrets and IDs in what a push would publish: the working tree, untracked files that
git doesn't ignore, staged changes, and the commits in `main..HEAD`.

```powershell
./scripts/Test-NoSecrets.ps1
```

It reads the values from your user-secrets, your `.env` and, if you're signed in, `az` (the tenant, the `txnwatch-*`
users, the `TxnWatch*` apps), and prints where it found one: a label, a file and line, or a commit. It never prints a
value. Exit code 0 means clean, 1 found, 2 it couldn't run. Without an `az` sign-in it checks the rest and says what
it skipped. `-AllHistory` searches every commit on every ref instead of `main..HEAD`. What it checks, and why
`POSTGRES_PASSWORD` isn't one of them:
[BUILD_NOTES](BUILD_NOTES.md#test-nosecretsps1-this-machines-real-values-searched-for-before-a-push).

### Start over

Keep the containers, but empty the database and make the monitor read the topic again from the beginning. Stop
every monitor first (after a `Stop-Process -Force`, wait 45 s), then reset the group's offsets and drop the
database; the next monitor start in Development recreates it:

```powershell
docker exec -e KAFKA_HEAP_OPTS="-Xms64m -Xmx64m" txnwatch-kafka /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:29092 --group aml-monitor --reset-offsets --to-earliest --topic transactions --execute
```

```powershell
docker exec txnwatch-postgres dropdb -U txnwatch --force txnwatch
```

Kafka still holds everything sent in the last 3 days, so the monitor reprocesses it all and the DLQ gets its broken
messages again.

Or delete everything: messages, offsets, tables. Stop the containers and remove both data volumes:

```powershell
docker compose down -v
```

To remove Splunk too, containers and data, add the profile (the next Splunk start is a first start again, up to 15
minutes). For Splunk's data alone, see [Remove Splunk's data only](#remove-splunks-data-only).

```powershell
docker compose --profile splunk down -v
```

Stop everything but keep the data:

```powershell
docker compose down
```

## Splunk (Milestone 3, optional)

Both programs can send their logs to a local Splunk through its HTTP Event Collector (HEC), and every transaction
carries one TraceId from the generator through Kafka to the monitor, its alert, its DLQ record and its database row.
One search then shows a single transaction's whole journey. Splunk is opt-in: plain `docker compose up -d` doesn't
start it, and without it both programs log to the console only.

### What it needs

- **Disk:** the `splunk/splunk:10.6.2` image is 2.16 GB to download and **7.82 GB unpacked**. Its two volumes reached
  about 3.5 GB (`splunk-etc` 2.0 GB, mostly a copy of the image's own config; `splunk-var` 1.5 GB). Check your free
  space first.
- **RAM:** about 1.5 GB (the container is limited to 2 GB).
- **Ports:** **8000** (web UI, HTTP), **8088** (HEC, HTTPS), **8089** (splunkd REST, HTTPS), all on `127.0.0.1`.
  Change them in `.env` (`SPLUNK_WEB_PORT`, `SPLUNK_HEC_PORT`, `SPLUNK_MGMT_PORT`) if they're taken.
- **Time:** the first start takes **up to 15 minutes** (10.5 on the build machine); later starts 1–3 minutes.
- **A licence decision:** starting Splunk means accepting the Splunk General Terms and the image's licence. The
  image runs a 60-day Enterprise trial with a 500 MB/day ingest limit.

### Start it

Read the terms (links in `.env.example`), then uncomment these two lines in **your** `.env`:

```
SPLUNK_START_ARGS=--accept-license
SPLUNK_GENERAL_TERMS=--accept-sgt-current-at-splunk-com
```

Make your own admin password and HEC token, before the first start (the password is set when Splunk's volume is
created). This writes both into `.env` without showing them: a 64-hex-digit password and a new GUID, both from
Windows' cryptographic random generator:

```powershell
$password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
$token = [guid]::NewGuid().ToString()
(Get-Content .env) -replace '^SPLUNK_PASSWORD=.*', "SPLUNK_PASSWORD=$password" -replace '^SPLUNK_HEC_TOKEN=.*', "SPLUNK_HEC_TOKEN=$token" | Set-Content .env
Remove-Variable password, token
```

`.env.example` leaves both empty. An empty or malformed value stops `splunk-certs` (before Splunk starts),
`splunk-init` and `Set-SplunkDevSecrets.ps1` with a message. If your `.env` was copied from `.env.example` before 2026-12-08, it holds the development values this repo
used to publish: replace them as above. Splunk keeps its password in its volume, so for an existing Splunk follow
[rotating them](BUILD_NOTES.md#follow-up-2026-12-08-both-values-rotated-after-the-m4-pre-push-sweep) instead.

Start everything, Splunk included:

```powershell
docker compose --profile splunk up -d
```

Wait until `splunk` is `healthy` and `splunk-certs` and `splunk-init` are `Exited (0)`:

```powershell
docker compose --profile splunk ps -a
```

`splunk-certs` created a private development CA in `docker/splunk/certs/` (git-ignored; the CA's private key is in
`docker/splunk/ca-key/`, which only `splunk-certs` mounts); HEC and the REST port serve a certificate signed by it,
and the apps trust that CA and nothing else. `splunk-init` created the HEC token, limited
to the `txnwatch` index.

Give the apps the token. This copies `SPLUNK_HEC_TOKEN` from `.env` into your user-secrets
(`%APPDATA%\Microsoft\UserSecrets\txnwatch-dev\secrets.json`), once per machine and again after a new token (restart
running apps then: they read it at start):

```powershell
./scripts/Set-SplunkDevSecrets.ps1
```

Log in at http://127.0.0.1:8000 as `admin` with the `SPLUNK_PASSWORD` from your `.env`, and open the **TxnWatch**
app.

### Follow a transaction

Start the monitor as usual. Its first lines say where its logs go:
`Splunk logging on: https://127.0.0.1:8088, index txnwatch, TLS trusting the dev CA only`. Then fire the demos:

```powershell
dotnet run --project src/TxnWatch.Generator -- demo all
```

The demo prints a **TraceId** for every transaction and marks with `<- alert` the transaction that completes each
trigger pattern. Paste one into the **TraceId** box of the TxnWatch **Overview** dashboard, or search for it in
**Search**:

```
| savedsearch "TxnWatch - follow a trace" trace_id=<TraceId>
```

You get `TransactionProduced` (generator, with partition and offset) → `TransactionProcessed` (monitor) →
`AlertRaised`, in time order. The same TraceId is in the Kafka message's `traceparent` header and in
`alerts.trace_id` in PostgreSQL.

For the dead-letter path, run `demo broken`: each broken message's TraceId shows `TransactionProduced` →
(`ProcessingFailed` twice for the overflow) → `DeadLettered`. Within about a minute the **TxnWatch - DLQ: message
dead-lettered** alert appears under **Activity → Triggered Alerts**.

The **Overview** dashboard also shows alerts per rule, dead letters by reason, warnings and errors per program,
redeliveries, and the monitor's pauses during a database outage. Ten ready-made queries, each explained, are in
the [Splunk cheat sheet](BUILD_NOTES.md#splunk-cheat-sheet).

Account ids are masked in every log line (`ACC-000042` → `****0042`). The **TxnWatch - masking check** saved search
must return 0.

**Mind the licence:** 500 MB a day, and under the Free licence three days over it in 30 block searching. A full day
of the stream in Development (Debug, 5 msg/s) is about **350 MB**: 791 bytes per message, measured. Don't leave the
generator stream running with Splunk up.

### Stop Splunk mid-stream

With the stream and the monitor running:

```powershell
docker compose stop splunk
```

Both programs keep working; each prints at most one `[Splunk logging] …` line a minute, and logging never waits
for Splunk. Start it again and the queued events arrive. A 2-minute outage lost nothing when measured; the configured
limits are 10 minutes of retries (`RetryTimeLimit`) and 10,000 queued events (`QueueLimit`), and the programs must
keep running, since the queue is in memory:

```powershell
docker compose --profile splunk start splunk
```

What is lost in longer outages is in [BUILD_NOTES](BUILD_NOTES.md#what-is-lost-when-splunk-is-down-measured).

`docker compose stop splunk` takes 15–20 s: compose gives Splunk up to 2 minutes to shut down cleanly instead of
killing it after the default 10 s. A killed Splunk repairs its indexes at its next start, which can saturate the disk
Docker shares with PostgreSQL and make the monitor fall up to a minute behind (its commits wait for the disk, not for
Splunk; [measured](BUILD_NOTES.md#logging-must-never-slow-the-monitor-the-run-a-slowdown-investigated)).

If you change the `splunk` service in `docker-compose.yml`, stop Splunk **before** `docker compose --profile splunk
up -d`: recreating a running Splunk killed it 1 second after asking it to stop.

### The Splunk end-to-end test

Two tests run against the compose Splunk (they don't start their own): an event through the real logging pipeline,
found again over the REST search with its TraceId and a masked account id; and the token refused for any index but
`txnwatch`. Without the variable they report themselves skipped, which is what CI does:

```powershell
$env:TXNWATCH_SPLUNK_E2E = '1'; dotnet test --project tests/TxnWatch.IntegrationTests; Remove-Item Env:TXNWATCH_SPLUNK_E2E
```

They write a few events per run under `service=txnwatch-e2e-test`.

### Remove Splunk's data only

Stop Splunk and delete its two volumes; the next `--profile splunk up` starts from scratch (a first start again, up
to 15 minutes), with the app's configuration recreated from `docker/splunk/apps/txnwatch`:

```powershell
docker compose --profile splunk rm -s -f splunk splunk-certs splunk-init
```

```powershell
docker volume rm txnwatch_splunk-etc txnwatch_splunk-var
```

To also make new certificates, delete `docker/splunk/certs/` and `docker/splunk/ca-key/` first.

## The alerts API (Milestone 4)

`TxnWatch.Api` lists AML alerts and closes them, for signed-in reviewers only. Sign-in is Microsoft Entra ID's job:
the API never sees a password, it checks the token Entra signed. Two app roles decide what a user may do:
`Alerts.Reader` (list and view) and `Alerts.Reviewer` (list, view and close). How each Entra piece compares with a
home-made JWT + roles setup is in [BUILD_NOTES](BUILD_NOTES.md#entra-id-for-a-jwt--rbac-developer).

| Endpoint | Who | Answers |
|---|---|---|
| `GET /alerts` | reader or reviewer | `status` (Open, Closed, All; default Open), `rule`, `from`/`to`, `page`, `pageSize`; newest first |
| `GET /alerts/{id}` | reader or reviewer | the alert, its transaction, its review, `traceId` and a `splunkSearchUrl` to its journey |
| `POST /alerts/{id}/close` | reviewer | body `{ "outcome": "FalsePositive" \| "Escalated", "reason": "…" }`; 409 if already closed |
| `GET /health/live`, `GET /health/ready` | anyone | `Healthy` or `Unhealthy` (ready = PostgreSQL up and the schema current) |

Errors are Problem Details (`application/problem+json`) with a `traceId` you can search for in Splunk.

### What it needs

- A Microsoft Entra directory you administer. Entra ID Free is enough: M4 creates no Azure resources, so nothing is
  billed and no subscription is needed.
- The Azure CLI. If `az version` doesn't answer:

```powershell
winget install --exact --id Microsoft.AzureCLI
```

- The ASP.NET Core dev certificate, trusted (the API listens on `https://localhost:7243` only):

```powershell
dotnet dev-certs https --trust
```

### Set up Entra

Two ways to the same result. Both create only objects named `TxnWatch*` and never change directory-wide settings.

- **By hand, to learn it:** [docs/entra/setup-by-hand.md](docs/entra/setup-by-hand.md), steps 0–13. Each step says
  what to click, what it does, and what it is in a home-made JWT world.
- **By script:** `scripts/Setup-Entra.ps1` creates the two app registrations, the scope, the roles, the redirect URI,
  the permissions, admin consent and the role assignments, from `scripts/entra/txnwatch-entra.json`. It never creates
  users or touches passwords: create `txnwatch-reader` and `txnwatch-reviewer` in the portal first (guide step 1).

Either way, sign in with the Azure CLI (a browser opens; sign in as the directory's admin), then check:

```powershell
az login --tenant <tenant id> --allow-no-subscriptions
```

```powershell
.\scripts\Setup-Entra.ps1 -Check
```

`-Check` reads everything and changes nothing: one line per item (`OK`, `MISSING`, `DIFFERS`, `EXTRA`, `FAIL`), exit
code 0 when everything matches, 1 on drift, 2 when it can't start (not signed in, wrong tenant, no az). Without
`-Check` the script creates what's missing; changing or removing anything that exists needs `-Force`.

Then store the tenant and client IDs in your user-secrets (keys `Entra:TenantId`, `Entra:ApiClientId`,
`Entra:DocsClientId`, store `txnwatch-dev`). With `-Check` on, Entra stays untouched:

```powershell
.\scripts\Setup-Entra.ps1 -Check -WriteUserSecrets
```

Each test user signs in once at https://myaccount.microsoft.com (a private window) to register Microsoft
Authenticator: security defaults require it (guide step 11).

### Run it

The API reads alerts the monitor wrote, so start the stack, then run the monitor once in Development: it applies the
`AddAlertReview` migration (the API never migrates). `demo all` gives you four fresh alerts to close.

```powershell
docker compose up -d
```

```powershell
dotnet run --project src/TxnWatch.Monitor
```

```powershell
dotnet run --project src/TxnWatch.Generator -- demo all
```

Then, in another terminal:

```powershell
dotnet run --project src/TxnWatch.Api
```

It starts on `https://localhost:7243` and logs the database schema it found. Without a token, only the health probes
answer (and, in Development, the docs page and its OpenAPI document):

```powershell
Invoke-RestMethod https://localhost:7243/health/ready
```

### The demo: 401, 403, 200, 409

Open `https://localhost:7243/scalar/v1` (the docs page, Development only). Use a new private window for each user:
Entra remembers the last sign-in. Scalar opens the sign-in in a popup; allow popups for `localhost`.

1. **Not signed in:** `GET /alerts` → **401** with a `WWW-Authenticate: Bearer` header.
2. **Authorize** as `txnwatch-reader`: `GET /alerts` → **200**. Pick an alert's `id`; `GET /alerts/{id}` → **200**,
   with its `traceId` and a `splunkSearchUrl` (null for alerts from before M3, or when `Alerts:SplunkWebUrl` isn't set).
3. Still the reader: `POST /alerts/{id}/close` → **403**, whatever the body.
4. **Authorize** as `txnwatch-reviewer` (new private window): `POST /alerts/{id}/close` with
   `{ "outcome": "FalsePositive", "reason": "Customer's payroll deposit, confirmed with the branch." }` → **200**, with
   `closedAt` and `closedBy` (your oid and name, taken from the token, never from the body).
5. Close the same alert again → **409** "Alert already closed", with who closed it, when, and the outcome.
6. The row, as stored:

```powershell
docker exec txnwatch-postgres psql -U txnwatch -d txnwatch -c "SELECT id, status, outcome, closed_at, closed_by_oid, closed_by_name, close_reason FROM alerts WHERE status = 'Closed'"
```

Wrong bodies give **400** naming the field: a reason under 10 characters, a missing outcome, or a `closedBy` you
tried to set yourself.

If Splunk is running, the API's logs arrive under `service=txnwatch-api`: one line per request with `UserOid` (never
a name, an email or a token), and an `AlertClosed` event whose `AlertTraceId` is the alert's own TraceId. So the saved
search "follow a trace" for that id shows the transaction's journey and its review.

### Look inside a token

In the browser's DevTools (F12) > **Network**, before you click Authorize: after sign-in, the `POST` to
`…/oauth2/v2.0/token` holds the `access_token` in its **Response**. Copy the token (or the whole response), then:

```powershell
.\scripts\Show-TokenClaims.ps1 -ClearClipboard
```

It reads the clipboard, so the token never lands in a command line or PowerShell's history. It decodes it locally,
prints every claim (never the token), and says what the API will make of it: `aud` = the API's client id (compared
with your user-secrets), `iss` = your tenant's v2 issuer, `scp` = `Alerts.Access`, `roles`, `oid`, expiry, `name`.
It doesn't check the signature; only the API can. https://jwt.io decodes in the browser too, if you prefer: test
users' tokens only. A token is a bearer credential for its 60–90 minutes; never paste one into chat, an issue or a
log.

### The optional real-token test

Integration tests sign their own test tokens with a key made up for each run, so they never need Entra. One class
checks the running API with real tokens instead, and reports itself skipped without them (as in CI). With the API
running, copy the reader's `access_token` (the value only) and run the first line, then the reviewer's and the
second. Build before you start the API (a running API locks its own `bin` folder), then run the one class:

```powershell
$env:TXNWATCH_ENTRA_READER_TOKEN = Get-Clipboard
```

```powershell
$env:TXNWATCH_ENTRA_REVIEWER_TOKEN = Get-Clipboard
```

```powershell
tests/TxnWatch.IntegrationTests/bin/Debug/net10.0/TxnWatch.IntegrationTests.exe -class TxnWatch.IntegrationTests.Api.RealEntraTokenTests
```

```powershell
Remove-Item Env:TXNWATCH_ENTRA_READER_TOKEN, Env:TXNWATCH_ENTRA_REVIEWER_TOKEN
```

It checks 401 without a token, 200 for both users' `GET /alerts`, 403 for the reader's close, and 404 for the
reviewer's close of a random id (authorized, nothing changed). It never prints a token. `TXNWATCH_API_URL` points it
elsewhere (default `https://localhost:7243`).

### If sign-in fails

| Error | Meaning | Fix (guide step) |
|---|---|---|
| **AADSTS50105** | The user isn't assigned to the app, and "Assignment required" is Yes (never shown to a Global Administrator: the setting doesn't apply to them) | 7: assign the user a role |
| **AADSTS65001** | No consent for the docs app's permissions | 9: Grant admin consent |
| **AADSTS9002326** | The redirect URI is on the Web platform | 8: put it on **Single-page application** |
| **AADSTS50011** | The redirect URI doesn't match a registered one | 8: `https://localhost:7243/scalar/v1`, exactly |
| **AADSTS500011** | The API wasn't found in this tenant | 3: wrong tenant, or the scope's `api://` id |
| **401** with a token | Expired, or a token for another app or tenant | `Show-TokenClaims.ps1` names the claim |
| **403** with a token | No TxnWatch role in `roles`, or no `Alerts.Access` in `scp` | 7 or 9; `Show-TokenClaims.ps1` says which |
| The API won't start: `Entra:… must be a GUID` | The IDs aren't in your user-secrets | `.\scripts\Setup-Entra.ps1 -Check -WriteUserSecrets` |

## Configuration

Any value can be overridden on the command line (`--Section:Key value`) or with an environment variable
(`Section__Key`). Invalid values stop the app at startup with a list of what's wrong.

### Generator

`src/TxnWatch.Generator/appsettings.json`, section `Generator`, e.g.
`dotnet run --project src/TxnWatch.Generator -- --Generator:MessagesPerSecond 20 --Generator:NumberOfAccounts 5000`.

| Setting | Default | Meaning |
|---|---|---|
| `BootstrapServers` | `127.0.0.1:9092` | Kafka's host listener. `127.0.0.1`, not `localhost`: Windows resolves `localhost` to `::1` first ([why it matters](BUILD_NOTES.md#127001-not-localhost-windows-resolves-localhost-to-1-first)) |
| `Topic` | `transactions` | Must already exist: the app never creates topics |
| `MessagesPerSecond` | `5` | Average rate, including injected scenarios |
| `NumberOfAccounts` | `2000` | Normal-traffic accounts `ACC-000001`…; must be ≥ 240 × MessagesPerSecond so each stays at ≤ 5 transactions per 10 minutes ([how](BUILD_NOTES.md#how-at-most-5-per-account-per-10-minutes-is-enforced)) |
| `Currency` | `CAD` | ISO 4217 |
| `HighRiskCountries` | `KP`, `IR`, `MM` | ISO 3166-1 alpha-2; illustrative, not a compliance list. Must match the monitor's (a test checks) |
| `InjectionRates` | 0.001–0.004 each | Per scenario name: probability that a generated item is that scenario |
| `RandomSeed` | none | Repeats a run's amounts, timings and choices (ids are always fresh) |
| `FlushTimeout` | `00:00:10` | How long shutdown waits for in-flight messages |

Per-message logs (the generator's `TransactionProduced`, `Delivered … to partition … at offset …`, and the monitor's
`TransactionProcessed`) are at Debug level and shown in the `Development` environment, which `dotnet run` uses via
`launchSettings.json`.

### Monitor

`src/TxnWatch.Monitor/appsettings.json`, section `Monitor`, e.g.
`dotnet run --project src/TxnWatch.Monitor -- --Monitor:GroupProtocol Classic`.

| Setting | Default | Meaning |
|---|---|---|
| `BootstrapServers` | `127.0.0.1:9092` | As for the generator |
| `Topic` / `DeadLetterTopic` | `transactions` / `transactions.dlq` | Both must exist (exit code 2 otherwise) |
| `GroupId` | `aml-monitor` | The consumer group |
| `GroupProtocol` | `Consumer` | `Consumer` = KIP-848 (the broker assigns partitions); `Classic` = classic protocol with cooperative-sticky assignment |
| `SessionTimeout` | none | Classic only, 6 s–5 min. With `Consumer` the broker's setting applies (45 s) |
| `GroupInstanceId` | none | Static membership: a fixed id per instance, so a quick restart keeps its partitions. Never share one between running monitors |
| `HighRiskCountries` | `KP`, `IR`, `MM` | Must match the generator's |
| `MaxProcessingAttempts` | `3` | Attempts for a message that fails on its own before it goes to the DLQ (1–10) |
| `OutageInitialBackoff` / `OutageMaxBackoff` | `00:00:01` / `00:00:30` | Retry delay for the held message while PostgreSQL is down, doubling up to the cap, ±20% jitter |
| `StatsInterval` | `00:00:10` | How often the counters are logged |

The connection string is `ConnectionStrings:TxnWatch`. In Development it comes from
`src/TxnWatch.Monitor/appsettings.Development.json` (`127.0.0.1:5435`, the password from `.env.example`). Anywhere
else, set the environment variable `ConnectionStrings__TxnWatch`; outside Development the monitor also refuses to
start if the database schema isn't up to date ([why](BUILD_NOTES.md#migrations-at-startup-in-development-only-bundles-elsewhere)).

Exit codes: 0 normal stop; 1 invalid configuration or an unexpected error; 2 a topic is missing or PostgreSQL
refused the connection (wrong password, no such database); 3 a fatal Kafka client error. The report: 0 all checks
passed, 4 a check failed, 2 Kafka or PostgreSQL unreachable, 1 bad arguments.

### Splunk

`appsettings.json`, section `Splunk`, the same in both programs. The base file has no `Url`, so Splunk is off unless
an environment turns it on; `appsettings.Development.json` does.

| Setting | Default | Meaning |
|---|---|---|
| `Url` | none (off); `https://127.0.0.1:8088` in Development | HEC's address. https only: the token travels in a header |
| `Token` | none | Development: user-secrets (`scripts/Set-SplunkDevSecrets.ps1`). Elsewhere: the environment variable `Splunk__Token`. Never in an appsettings file (a test checks) |
| `Index` / `SourceType` | `txnwatch` / `txnwatch:log` | Where events go, and which parsing rules apply |
| `TrustedCaFile` | none; the dev CA in Development | A PEM with the one CA trusted for HEC, relative to the program's folder. Unset: the operating system's trust store |
| `QueueLimit` | `10000` | Events held in memory while Splunk is slow or down. When it's full, new events are dropped |
| `BatchSizeLimit` | `100` | Events per request |
| `BufferingTimeLimit` | `00:00:02` | A partial batch goes out after this |
| `RetryTimeLimit` | `00:10:00` | A failing batch is retried with backoff until this, then dropped |
| `RequestTimeout` | `00:00:10` | One request to HEC, answer included. Bounds how long a hung Splunk can hold a batch, and the program's exit |

Anything wrong in the section (no token, a plain-http Url, a missing CA file, a value that doesn't parse) turns
Splunk off with one `Splunk logging off: <reason>` warning at startup, and the program runs with console logging.
Logging never stops a program from starting.

### API

`src/TxnWatch.Api/appsettings.json`. The Splunk section is the same as the other programs'
(`service=txnwatch-api`).

| Setting | Default | Meaning |
|---|---|---|
| `Entra:TenantId`, `Entra:ApiClientId`, `Entra:DocsClientId` | placeholders | Development: user-secrets (`scripts/Setup-Entra.ps1 -Check -WriteUserSecrets`). Elsewhere: `Entra__TenantId` and so on. Not secrets, but kept out of the repo. A placeholder stops the API at startup with the fix in the message; `DocsClientId` is needed only in Development (the docs page) |
| `Entra:Instance` | `https://login.microsoftonline.com/` | Entra's sign-in host (sovereign clouds have their own) |
| `Alerts:DefaultPageSize` / `Alerts:MaxPageSize` | `25` / `100` | `GET /alerts` paging |
| `Alerts:SplunkWebUrl` | none; `http://127.0.0.1:8000` in Development | Splunk Web, for each alert's `splunkSearchUrl`. Unset: the link is null |
| `ConnectionStrings:TxnWatch` | none; Development as the monitor's, with `Application Name=txnwatch-api` | The same database the monitor writes |

The port, `https://localhost:7243`, is in `Properties/launchSettings.json` and in the Entra manifest (the docs app's
redirect URI): change both together.

### Changing the database schema

The model and its migrations live in `src/TxnWatch.Persistence`, shared by the monitor and the API; the monitor
applies them. The EF Core tools are a local tool pinned in `.config/dotnet-tools.json`. Restore them once, then add a
migration after changing the model:

```powershell
dotnet tool restore
```

```powershell
dotnet ef migrations add <Name> --project src/TxnWatch.Persistence --startup-project src/TxnWatch.Monitor
```

Outside Development, apply migrations with a bundle built by a pipeline (`dotnet ef migrations bundle`), not at
startup.

## Layout

```
src/TxnWatch.Domain        Transaction, enums, AML thresholds, and the four rules + rule engine. No dependencies.
src/TxnWatch.Contracts     The v1 wire contract: TransactionEvent JSON, topic, header and dead-letter names. BCL only.
src/TxnWatch.Kafka         Kafka plumbing shared by both apps: producer settings, topic probe, logging, headers,
                           W3C traceparent inject/extract.
src/TxnWatch.Observability Splunk settings check, HEC sink and TLS trust, event formatter, account-id masking,
                           rate-limited SelfLog, the ActivitySource both apps trace with.
src/TxnWatch.Generator     Worker + demo command: scenarios, normal traffic, broken messages, Kafka producer.
src/TxnWatch.Persistence   The EF Core model both apps share: TxnWatchDbContext, rows, migrations (M4).
src/TxnWatch.Monitor       Consumer group, processing, DLQ, outage handling, migrations at startup, report command.
src/TxnWatch.Api           The alerts API (M4): Entra JwtBearer, policies, command/query handlers with a validation
                           decorator, Problem Details, health, the Development docs page (Scalar).
tests/TxnWatch.UnitTests   Rules at their boundaries, scenarios through the real engine, contract, monitor logic,
                           masking, the HEC format, TLS trust, tracing, the API, and the scripts (run for real).
tests/TxnWatch.IntegrationTests   Testcontainers: Kafka round trip, and the monitor end to end against Kafka +
                           PostgreSQL; the Splunk end-to-end tests (opt-in).
docker-compose.yml, docker/kafka/create-topics.sh   Local Kafka, topic provisioning, Kafka UI, PostgreSQL.
docker/splunk/             Splunk (profile "splunk"): the dev-CA script, the token provisioning script, Splunk's
                           defaults, and apps/txnwatch, the Splunk app as code (index, props, searches, dashboard).
scripts/Set-SplunkDevSecrets.ps1   Copies the HEC token from .env into the apps' user-secrets.
scripts/Test-NoSecrets.ps1   Before a push: this machine's real secrets and IDs, searched for in the repo; prints
                           where, never what.
scripts/entra/txnwatch-entra.json   The Entra setup's names and values: what the guide quotes, the script reads and
                           the API's constants must equal (a test checks).
scripts/Setup-Entra.ps1    Creates or checks (-Check) the Entra setup with the Azure CLI; -WriteUserSecrets.
scripts/Show-TokenClaims.ps1   Decodes an access token from the clipboard, locally, without printing it.
docs/entra/setup-by-hand.md   The portal guide.
.env.example               Local compose settings (ports, PostgreSQL credentials, Splunk); copy to .env.
.config/dotnet-tools.json  Pinned dotnet-ef.
```

## Troubleshooting

### `docker compose up` says "copy .env.example to .env"

PostgreSQL's credentials come from `.env`, and compose refuses to start a database without them:

```powershell
Copy-Item .env.example .env
```

### A port is busy (8080, 8081, 5432, 5435)

Another program owns the port, and `docker compose up` fails with "ports are not available". Change
`KAFKA_UI_PORT` or `POSTGRES_PORT` in your `.env` and run `docker compose up -d` again. If you move PostgreSQL, also
change `Port=` in `src/TxnWatch.Monitor/appsettings.Development.json`, or set `ConnectionStrings__TxnWatch`. A
locally installed PostgreSQL usually holds 5432, which is why the example uses 5435.

### The monitor sits there without `Assigned` for about 45 seconds

A monitor was killed (`Stop-Process -Force`, a crash, a closed terminal) and the broker hasn't noticed yet. It hands
the partitions over when the dead member's session times out. Ctrl+C avoids this.

### `dotnet run` fails with "The file is locked by: TxnWatch.Monitor" (or TxnWatch.Api)

A monitor (or the API) is running from the same build output, and the build can't overwrite its DLLs. Stop it first
(Ctrl+C), or build once and use `dotnet run --no-build` (see [Two monitors](#two-monitors)). A `dotnet build` of the
whole solution or of the tests hits the same lock while the API runs, because the tests reference it.

### I see `__consumer_offsets` in Kafka UI

That is Kafka's own internal topic for consumer-group offsets. The broker creates it the first time any
consumer group asks for its coordinator (Kafka UI, `kafka-console-consumer`, the monitor). It is
labelled `IN` (internal). Untick **Show Internal Topics** to hide it. Application topics still only come
from `kafka-init`.

### A warning `Failed to acquire idempotence PID … Coordinator load in progress`

It appears once right after Kafka starts, from the generator or from the monitor's dead-letter producer: the
idempotent producer asks for a producer id while the broker is still loading its transaction coordinator. The
client retries by itself; nothing is lost.

### Splunk: the first start takes forever

The first start on new volumes took 10.5 minutes on the build machine; the health check allows 15. Follow it with
`docker logs -f txnwatch-splunk` (ansible prints each step; "Start Splunk via CLI" is the long one). Later starts
take 1–3 minutes.

### Splunk: a port is busy (8000, 8088, 8089)

Set `SPLUNK_WEB_PORT`, `SPLUNK_HEC_PORT` or `SPLUNK_MGMT_PORT` in your `.env`. If you move HEC, also change
`Splunk:Url` in both `appsettings.Development.json` files.

### Splunk refuses to start: licence, or the trial expired

Without the two licence lines uncommented in your `.env`, Splunk doesn't start: the image requires both. The trial
runs 60 days
from the first start (on the build machine, until 2027-02-04). An expired trial doesn't become the Free licence by
itself: you'd switch to Free in the web UI, and Free isn't enough here either. Logs still arrive and the dashboard
works, but the dead-letter alert never fires, the web UI has no login, and `splunk-init` and the Splunk end-to-end
tests fail, because Free refuses remote REST logins
([measured](BUILD_NOTES.md#licences-trial-vs-free-measured)). Start a new trial instead, by removing Splunk's data
([Remove Splunk's data only](#remove-splunks-data-only)).

### Splunk: certificate errors

`splunk-certs` makes the dev CA and Splunk's certificate once, valid for a year, in `docker/splunk/certs/` (the CA's
key in `docker/splunk/ca-key/`). It keeps existing ones, even expired, and prints their expiry dates at every start:
`docker logs txnwatch-splunk-certs`. To make new ones, stop Splunk, delete both folders, and run
`docker compose --profile splunk up -d` again; both programs pick up the new CA at their next start.

### Splunk was killed (`OOMKilled`) or is slow

`docker inspect -f "{{.State.OOMKilled}}" txnwatch-splunk`. The container is limited to 2 GB and used about
1.5 GB on the build machine. If it was killed, raise `memory:` under `splunk` in `docker-compose.yml`.

### A Splunk setting "doesn't work"

Splunk merges its configuration from several places. Ask it what it actually uses, and which file each line comes
from (run as the `splunk` user; as root it shows only the defaults):

```powershell
docker exec -u splunk txnwatch-splunk /opt/splunk/bin/splunk btool props list txnwatch:log --debug
```

### No events in Splunk

Look at the first lines of the monitor or the generator. `Splunk logging on: https://127.0.0.1:8088, …` means it's
sending; `Splunk logging off: <reason>` says what's missing, most often the token (run
`./scripts/Set-SplunkDevSecrets.ps1`). Lines starting with `[Splunk logging]` are the sink's own errors, at most one
a minute. Search with a time range that covers the run: `index=txnwatch` over "Last 15 minutes".

### Free space on the disk doesn't come back

Docker Desktop keeps its data in one virtual disk (`docker_data.vhdx`) that grows but never shrinks by itself.
Deleting Splunk's volumes frees space inside it, not on your drive. Compacting it means stopping Docker Desktop (every
container on the machine) and running `wsl --shutdown`, then `diskpart` (`select vdisk file=<path to
docker_data.vhdx>`, `attach vdisk readonly`, `compact vdisk`, `detach vdisk`).

## License

[MIT](LICENSE) © 2026 Satyendra Varma Nadimpalli
