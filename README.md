# TxnWatch

A learning project: a .NET 10 back end that watches bank transactions for anti-money-laundering (AML)
patterns, built one milestone at a time. **All data is fake.** Nothing here touches a real bank,
real customers or real money.

- **Milestone 1:** a local Kafka in Docker, and `TxnWatch.Generator`, a worker that produces fake transactions to
  Kafka keyed by account, injects four AML patterns (and a near-miss for each) at a configurable rate, and fires any
  of them on demand.
- **Milestone 2 (this one):** `TxnWatch.Monitor`, a Kafka consumer group (`aml-monitor`) that evaluates the four
  rules over event-time windows and saves transactions and alerts to PostgreSQL. It is idempotent (a redelivered
  message is recognised and skipped), sends messages that can never succeed to a dead-letter topic, and pauses
  instead of failing while PostgreSQL is down. A `report` command proves after a crash that nothing was missed and
  nothing was alerted twice.

See [BUILD_NOTES.md](BUILD_NOTES.md) for every design decision and what each one simplifies.

```
 dotnet run (host)                           Docker (docker compose)
┌──────────────────────┐ 127.0.0.1:9092   ┌───────────────────────────────┐
│ TxnWatch.Generator   │ ───────────────▶ │ kafka (KRaft, 1 node)         │
│  stream ─┐           │ key = accountId  │  ├─ transactions      3 parts │
│  demo   ─┴ producer  │                  │  └─ transactions.dlq  1 part  │
└──────────────────────┘                  │ kafka-init (creates topics)   │
┌──────────────────────┐ ◀─ consume ───── │ kafka-ui  ◀── 127.0.0.1:8081  │
│ TxnWatch.Monitor     │ ── dead letters ▶│                               │
│  group aml-monitor   │                  │ postgres 18                   │
│  rules → alerts      │ 127.0.0.1:5435 ─▶│  transactions, alerts         │
│  report              │                  └───────────────────────────────┘
└──────────────────────┘
```

(Ports as in `.env.example`; without a `.env` the defaults would be 8080 and 5432.)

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

1,000 tests: 240 unit test methods, which the runner reports as 993 cases because theories run once per input
(mostly 25 random seeds per scenario), and 7 integration tests. The integration tests start their own Kafka and
PostgreSQL containers with Testcontainers, so Docker must be running; they take about 90 s and don't touch the
compose stack. What each test class covers is in [BUILD_NOTES](BUILD_NOTES.md#tests-and-ci).

```powershell
dotnet test
```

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

Stop everything but keep the data:

```powershell
docker compose down
```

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

Per-message delivery logs (`Delivered … to partition … at offset …`) are at Debug level and shown in the
`Development` environment, which `dotnet run` uses via `launchSettings.json`.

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

### Changing the database schema

The EF Core tools are a local tool pinned in `.config/dotnet-tools.json`. Restore them once, then add a migration
after changing the model:

```powershell
dotnet tool restore
```

```powershell
dotnet ef migrations add <Name> --project src/TxnWatch.Monitor
```

Outside Development, apply migrations with a bundle built by a pipeline (`dotnet ef migrations bundle`), not at
startup.

## Layout

```
src/TxnWatch.Domain        Transaction, enums, AML thresholds, and the four rules + rule engine. No dependencies.
src/TxnWatch.Contracts     The v1 wire contract: TransactionEvent JSON, topic, header and dead-letter names. BCL only.
src/TxnWatch.Kafka         Kafka plumbing shared by both apps: producer settings, topic probe, logging, headers.
src/TxnWatch.Generator     Worker + demo command: scenarios, normal traffic, broken messages, Kafka producer.
src/TxnWatch.Monitor       Consumer group, processing, DLQ, outage handling, EF Core persistence, report command.
tests/TxnWatch.UnitTests   Rules at their boundaries, scenarios through the real engine, contract, monitor logic.
tests/TxnWatch.IntegrationTests   Testcontainers: Kafka round trip, and the monitor end to end against Kafka + PostgreSQL.
docker-compose.yml, docker/kafka/create-topics.sh   Local Kafka, topic provisioning, Kafka UI, PostgreSQL.
.env.example               Local compose settings (ports, PostgreSQL credentials); copy to .env.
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

### `dotnet run` fails with "The file is locked by: TxnWatch.Monitor"

A monitor is running from the same build output, and the build can't overwrite its DLLs. Stop it first, or build
once and use `dotnet run --no-build` (see [Two monitors](#two-monitors)).

### I see `__consumer_offsets` in Kafka UI

That is Kafka's own internal topic for consumer-group offsets. The broker creates it the first time any
consumer group asks for its coordinator (Kafka UI, `kafka-console-consumer`, the monitor). It is
labelled `IN` (internal). Untick **Show Internal Topics** to hide it. Application topics still only come
from `kafka-init`.

### A warning `Failed to acquire idempotence PID … Coordinator load in progress`

It appears once right after Kafka starts, from the generator or from the monitor's dead-letter producer: the
idempotent producer asks for a producer id while the broker is still loading its transaction coordinator. The
client retries by itself; nothing is lost.

## License

[MIT](LICENSE) © 2026 Satyendra Varma Nadimpalli
