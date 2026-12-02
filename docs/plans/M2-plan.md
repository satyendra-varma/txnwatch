# TxnWatch M2: Monitor consuming, alerts saved, DLQ, crash-safe

## Context
M1 (on `main`) produces fake transactions to Kafka (`transactions`, 3 partitions, key = accountId) and injects 4 AML
patterns + near-misses. Nothing consumes them yet. M2 adds `TxnWatch.Monitor`: consumer group `aml-monitor`, the 4
rules as pure Domain code over event-time windows, PostgreSQL via EF Core, idempotent writes + offset after DB commit,
DLQ for messages that can never succeed, pause/resume while PostgreSQL is down. Done = hard-kill mid-run, restart,
0 duplicate and 0 missing alerts, proven by a `report` command. Interview prep, so every choice gets a BUILD_NOTES
entry with a RabbitMQ/MassTransit comparison.

Working rules: branch `m2-monitor` in this folder (no worktree), local commits only, no push/PR. Check S: free space
before pulling images (4.44 GB free now; stop under 2 GB). Every port on 127.0.0.1. Pinned versions in
Directory.Packages.props.

## Chosen variations (user's pick, 2026-12-02)
- **Offsets (c):** `EnableAutoOffsetStore=false`, `EnableAutoCommit=true`, `AutoCommitIntervalMs=5000` (explicit). `StoreOffset()` only after the DB commit (or after the DLQ ack). Explicit synchronous `Commit()` in the partitions-revoked handler (ignore `Local_NoOffset`) and before `Close()`, each logging the committed offsets. Hard kill → up to ~5 s redelivered, absorbed by the inbox gate.
- **Idempotent writes (c), transaction row = inbox:** `INSERT … ON CONFLICT (transaction_id) DO NOTHING` via `Database.ExecuteSqlAsync` (interpolated → parameterized). 1 row → first delivery: history query (account, `[occ-24h, occ]`, id ≠ current, AsNoTracking), engine, alerts via normal EF `AddRange` + `SaveChanges`, COMMIT. 0 rows → already committed with its alerts: compare business fields with the stored row; equal → skip ("already processed", counted); different → ValidationFailed to the DLQ ("TransactionId reused with different content"). UNIQUE (transaction_id, rule_id) kept as the safety net. Concurrent zombie processing is serialized by the PK (second insert waits, then sees the conflict). BUILD_NOTES trade-off: offset reset ≠ re-evaluation; a rule fix needs a backfill job over PostgreSQL.
- **Rebalance protocol:** default `GroupProtocol=Consumer` (KIP-848, GA since librdkafka 2.12; no client-side session timeout or assignor allowed). `Monitor:GroupProtocol=Classic` switches to classic + `CooperativeSticky` (+ `SessionTimeoutMs` option). Both documented; the 2-monitor demo can be run either way.

## Versions (Haiku agent, checked 2026-12-02)
| Package / image | Version | Note |
|---|---|---|
| Microsoft.EntityFrameworkCore (+ .Design, PrivateAssets) | 10.0.15 | 11.x exists, stay on 10.x |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | EF Core [10.0.15, 11) |
| Polly.Extensions (brings Polly.Core) | 8.9.1 (verify Extensions has 8.9.1 at restore) | Microsoft.Extensions.Resilience 10.11.1 only adds HTTP-oriented enrichment and pins older Polly 8.4.2; not needed for a DB pipeline |
| Testcontainers.PostgreSql | 4.17.0 | same line as Testcontainers.Kafka |
| dotnet-ef (local tool manifest `.config/dotnet-tools.json`) | 10.0.15 | |
| postgres image | `postgres:18.7-alpine3.24` (120,245,127 bytes compressed, linux/amd64; updated 2026-11-21) | User's call: latest 18.x, not 19.0. 19 went GA only on 2026-11-19, and 18 is mature and better tested with Npgsql 10. BUILD_NOTES records this reason. 18+ mounts the volume at `/var/lib/postgresql`, not `/data` |

## Project changes

### TxnWatch.Kafka (new, extracted from Generator)
- `KafkaProducerSettings.Create(bootstrapServers, clientId)`: acks=all, idempotence, Murmur2Random, AllowAutoCreateTopics=false. Generator and the DLQ producer both use it (keys route identically).
- `KafkaClientLogging`: librdkafka SyslogLevel → LogLevel mapping + FAIL downgrade (today in `TransactionProducer.OnLog`).
- `TopicProbe.Check(Handle, topic, timeout)` + `TopicCheckResult` (moved from `TransactionProducer.CheckTopic` / `TopicCheckResult.cs`).
- `TransactionEventSerializer` (moved), `TraceParent.NewRoot()` (moved) + `TraceParent.TryGetTraceId` via BCL `ActivityContext.TryParse`.
- `HeaderExtensions`: `GetString(name)`, `AddString(name, value)` over Confluent `Headers`.
- Generator: `KafkaProducerConfig`, `TransactionProducer` switch to these; behaviour identical; `KafkaRoundTripTests` must stay green.

### TxnWatch.Contracts (small, no wire change)
- `DeadLetterHeaders`: `x-dlq-error-type`, `x-dlq-error-message`, `x-dlq-exception-type`, `x-dlq-original-topic`, `x-dlq-original-partition`, `x-dlq-original-offset`, `x-dlq-attempts`, `x-dlq-failed-at`, `x-dlq-consumer-group`.
- `DeadLetterReasons`: `DeserializationFailed`, `UnsupportedSchemaVersion`, `ValidationFailed`, `ProcessingFailed`.
- `TransactionEventJson.TryReadSchemaVersion(bytes)`: peeks `schemaVersion` with `Utf8JsonReader` before full deserialization, so a future v2 (renamed fields) is classified as "unsupported version", not "bad JSON". `Deserialize` unchanged (existing contract tests stay valid).
- `BrokenMessageNames` (separate from `ScenarioNames`, so the M1 catalog reflection test stays true): `broken-json`, `broken-schema-version`, `broken-amount`, `broken-overflow`.

### TxnWatch.Domain: rules (pure, no DB/Kafka)
- `Rules/IRule { string RuleId; TimeSpan LookBack; Alert? Evaluate(Transaction current, IReadOnlyList<Transaction> history); }`
- `Alert` record: TransactionId, AccountId, RuleId, Reason, RelatedTransactionIds. `AlertStatus { Open, Closed }`. `RuleIds` constants.
- `LargeCashRule`: current.IsCash && Amount >= 10,000.00.
- `StructuringRule`: current is a CashDeposit in [8,000.00, 10,000.00) and in-band CashDeposits in [occ-24h, occ] incl. current >= 3.
- `VelocityRule`: transactions in [occ-10min, occ] incl. current > 10 (both ends inclusive, as M1).
- `HighRiskCountryRule(IEnumerable<string>)`: counterparty country on the configured list.
- Each rule filters history to its own window, so history wider than needed never changes a result.
- `AmlRuleEngine`: holds the rules, exposes `MaxLookBack` (24 h, drives the DB query), and refuses history that contains the current TransactionId or another account (the no-double-count invariant lives in the domain). Returns 0..4 alerts, at most one per rule: "one alert per triggering transaction".
- All thresholds from `AmlThresholds`. Rule tests assert literal amounts (the M1 drift guard moves from the oracle to literal boundary tests).

### TxnWatch.Monitor (new, Worker SDK, InternalsVisibleTo tests)
- `Program.cs` + `CommandLine` (`report` subcommand, same one-shot pattern as the generator's `demo`). Serilog console, invariant culture, `[LoggerMessage]` events in `MonitorLog.cs`. Host shutdown timeout 30 s.
- `MonitorOptions` (+ `IValidateOptions`, ValidateOnStart): BootstrapServers `127.0.0.1:9092`, Topic, DeadLetterTopic, GroupId `aml-monitor`, GroupProtocol, optional GroupInstanceId (static membership, off by default), HighRiskCountries `KP, IR, MM`, MaxProcessingAttempts 3, outage backoff 1 s → 30 s cap, StatsInterval 10 s. `ConnectionStrings:TxnWatch` required.
- Dev connection string in `appsettings.Development.json`, same dev password as `.env.example`, overridable by env var `ConnectionStrings__TxnWatch`. Simplification noted: fake data, loopback-only container; production uses managed identity (M5), no password at all.
- **Persistence**: `MonitorDbContext`, entities `TransactionRow`, `AlertRow`; snake_case names via a small model-building convention (no extra package); amounts `numeric(18,2)`; enums stored as strings (same reason as the wire); `IDesignTimeDbContextFactory` so `dotnet ef` never boots Kafka; one `InitialCreate` migration.
  - `transactions`: transaction_id uuid PK, account_id, occurred_at timestamptz, amount, currency, type, channel, counterparty_country, demo_scenario (report only), source_partition, source_offset (traceability), processed_at; index (account_id, occurred_at).
  - `alerts`: id uuid (v7) PK, transaction_id FK, account_id, rule_id, reason, related_transaction_ids uuid[], status (Open/Closed, default Open), created_at, closed_at, closed_by; UNIQUE (transaction_id, rule_id).
  - `DatabaseInitializer` hosted service registered before the worker: Development → `MigrateAsync` (EF's migration lock covers two monitors starting together), retrying while PostgreSQL starts; other environments → refuse to start if migrations are pending ("run the migration bundle"). Never in `report`.
- **Processing** (all unit-testable):
  - `MessageParser`: raw `byte[]` key/value → `Parsed(Transaction, scenario)` or `Rejected(reason, message)`. Order: null/empty body → DeserializationFailed; schemaVersion peek ≠ 1 → UnsupportedSchemaVersion; JSON/shape errors → DeserializationFailed; Domain constructor throws or key ≠ accountId → ValidationFailed. Never reads `x-demo-scenario` for detection; it is passed through only to fill `demo_scenario`.
  - `TransactionProcessor`: one DB transaction per message (inbox gate above), wrapped in a Polly retry pipeline (transient Npgsql errors, exponential + jitter, ~4 tries in a few seconds, each retry logged). Returns `Processed(newAlerts)` / `AlreadyProcessed` / `Conflict`.
  - `FailureClassifier`: transient (connection, timeout, 08xxx, 53xxx, 57Pxx, 40001, 40P01, `NpgsqlException.IsTransient`) and environment errors (28xxx auth, 3D000 no database, 42xxx missing table/column) → **outage** (pause, never DLQ: a broken environment is not a bad message). Data errors (22xxx, 23xxx) and any other exception → **message failure** → up to 3 attempts, then DLQ as ProcessingFailed.
  - `DeadLetterPublisher`: `IProducer<byte[], byte[]>` from the shared settings; original key, value bytes and headers kept byte-for-byte, error headers added; awaits the broker ack before the offset is recorded. A failed DLQ publish is treated as an outage (seek back, retry later), never as "skip".
- **Consumer** (`MonitorWorker`):
  - Consumes `byte[]`/`byte[]` and deserializes in the handler, so a poison message is data to route, not an exception thrown out of `Consume()`.
  - Config: GroupId `aml-monitor`, AutoOffsetReset Earliest, offset store/commit settings above, GroupProtocol per option, MaxPollIntervalMs 300000 explicit, AllowAutoCreateTopics false, ClientId `txnwatch-monitor-{pid}` (tells two monitors apart in Kafka UI and logs).
  - Startup: both topics must exist (exit 2 if missing, like the generator); logs PID so one of two monitors can be killed by id.
  - Loop on a dedicated named thread started from `ExecuteAsync` (host startup not blocked). Async DB work is awaited synchronously on that thread (safe: no SynchronizationContext in the generic host).
  - Per-message log scope: TransactionId, AccountId, Partition, Offset, TraceId (from traceparent). Console template shows them.
  - Rebalance handlers log at Information: "Assigned +[..], now owns [..]", "Revoked -[..], keeps [..]".
  - **Partitions lost** (session expired or member fenced): log at Warning and **never commit**. The group has already given those partitions to another member, so a commit would fail, and our stored position for them is stale. If the held outage message is on a lost partition, drop it. The new owner reprocesses from the last committed offset, and the inbox gate absorbs the overlap. Only the revoked handler commits, because revocation is a clean handover in which we still own the partitions.
  - **Outage mode** (after Polly gives up): pause all assigned partitions, keep the failed message in hand, keep calling `Consume(1 s)` during the backoff (stays in the group, under max.poll.interval.ms, rebalance callbacks still run), retry the same message on exponential backoff with jitter (cap 30 s). A message that arrives from a newly assigned (unpaused) partition is seeked back and its partition paused. If the held message's partition is revoked meanwhile, drop it (the new owner reprocesses from the committed offset). On success: record offset, resume, log how long it was paused. Nothing is committed or dead-lettered during an outage.
  - Graceful shutdown: finish the current message, record its offset, explicit `Commit()` (logs the committed offsets), `Close()` (hands partitions over immediately).
  - Stats every 10 s: processed, redelivered (already processed), alerts raised, dead-lettered, paused yes/no.
- **Report** (`dotnet run --project src/TxnWatch.Monitor -- report`, exit 0 = all checks pass, 4 = a check failed, 2 = Kafka/DB unreachable):
  - "Sent" comes from **Kafka**, not the DB: a throwaway consumer (manual assign, auto-commit off, never joins `aml-monitor`) scans `transactions` and `transactions.dlq` from low to high watermark. A DB-based "sent" can't see a message the monitor skipped, which is exactly the bug the crash test hunts. "Detected" comes from PostgreSQL (alerts joined to `demo_scenario`).
  - Prints: alerts per rule; per scenario: batches sent, batches processed, detected, alerts, unexpected alerts; DLQ count per error type and per broken-message demo; consumer lag per partition (AdminClient, read-only).
  - Checks: duplicate (TransactionId, RuleId) pairs = 0 (the UNIQUE index guarantees it; the query is the evidence); every trigger batch detected exactly once; no alerts on near-miss or normal traffic; **every message below `aml-monitor`'s committed offset is in PostgreSQL or the DLQ** (the at-least-once invariant itself: commit never runs ahead of the write); lag shown, with a "still catching up" note when > 0.
  - Report math is a pure function (inputs → rows + checks), unit-tested without infrastructure.

### Generator additions
- `BrokenMessageCatalog` + `demo broken-json | broken-schema-version | broken-amount | broken-overflow | broken`:
  - broken-json: truncated JSON → DeserializationFailed.
  - broken-schema-version: valid v1 shape with `schemaVersion: 99` → UnsupportedSchemaVersion.
  - broken-amount: valid v1 JSON with a negative amount → ValidationFailed (Domain rejects it).
  - broken-overflow: amount 99,999,999,999,999,999.99 passes contract and Domain but overflows `numeric(18,2)` → 3 attempts → ProcessingFailed. Shows the "unexpected exception" path on cue. BUILD_NOTES: in production you'd add a Domain limit once known, turning it into ValidationFailed.
- Fresh `DEMO-` account each, real traceparent, `x-demo-scenario` = the broken name, produced as raw bytes with the shared producer settings. `demo all` stays the 8 AML scenarios; `demo list` shows both groups.

### docker-compose / env
- `x-postgres-image: &postgres-image postgres:18.7-alpine3.24`; service `postgres`: `127.0.0.1:${POSTGRES_PORT:-5432}:5432`, named volume `postgres-data` at `/var/lib/postgresql`, `POSTGRES_DB/USER/PASSWORD` from `.env` with `${VAR:?copy .env.example to .env}` (no credentials in compose), `pg_isready` healthcheck, memory limit 512m.
- `.env.example`: add POSTGRES_DB=txnwatch, POSTGRES_USER=txnwatch, POSTGRES_PASSWORD (dev value), POSTGRES_PORT=5432. Append the same keys to the user's local `.env` (git-ignored; KAFKA_UI_PORT kept).
- Integration tests read the postgres tag from the anchor, as they do for Kafka.

## Tests
- **Rule unit tests (Sonnet sub-agent A, after Domain rules are committed)**: delete `ReferenceAmlRules.cs`; add a test harness that replays a batch through the real `AmlRuleEngine` the way the monitor does (each transaction vs. previously processed ones of its account); `ScenarioRuleTests` (8 scenarios × 25 seeds: each trigger gives exactly one alert of its rule on the last transaction, each near-miss none) and `BaselineTrafficTests` use it; `ReferenceAmlRulesTests` becomes per-rule boundary tests with literals ($10,000.00 vs $9,999.99, withdrawal vs wire, band edges $7,999.99/$8,000.00/$9,999.99/$10,000.00, 24 h inclusive vs 24 h + 1 tick, 10 vs 11 in exactly 10 min, listed vs unlisted, accounts don't combine, 12th transaction fires again) + engine guards. Plus a drift test: monitor and generator appsettings have the same HighRiskCountries.
- **Monitor unit tests (me)**: MessageParser classification table, FailureClassifier by SqlState, DLQ header building, outage backoff bounds, options validator, CommandLine, Contracts→Domain mapper (every wire member maps), report math, TraceParent parsing, schemaVersion peek.
- **Integration + replay tests (Sonnet sub-agent B, after the Monitor API is settled; runs in parallel with A/docs)**: Testcontainers Kafka + PostgreSQL (tags from docker-compose.yml), shared assembly fixture, fresh topics/group/database per test, monitor run in-process via the same `AddMonitor(...)` registration as Program.
  1. All 8 demo scenarios + the 4 broken messages → exactly 4 alerts on the expected TransactionIds, 0 for near-misses, each broken message in the DLQ with all error headers (attempts=3 for overflow), report exit code 0.
  2. Replay: process, stop gracefully, reset the group's offsets to earliest (AdminClient), run again → same transaction and alert counts, redelivered counter = message count; plus processor called twice on one message → second is a no-op.
  3. DB outage: `PauseAsync` the PostgreSQL container mid-stream → no DLQ messages, committed offset doesn't advance; `UnpauseAsync` → catches up, 0 duplicates, nothing missing.
- Sub-agents build with their own `--artifacts-path` under the repo on S: (`.artifacts/agent-rules/`, `.artifacts/agent-integration/`) and run the test executables directly, so parallel builds don't fight over `bin/obj` on Windows. `.artifacts/` is added to `.gitignore` in commit 1. Free space on S: is checked before each agent starts, and `.artifacts/` is deleted at the end (the final free-space figure is measured after that). Nothing project-related goes to C:.

## Docs
- BUILD_NOTES: new "Consuming, for a RabbitMQ/MassTransit user" table (prefetch/fetch, ack/offset commit, competing consumers/group, redelivery/seek, DLX/DLQ topic, consumer_timeout/max.poll.interval.ms, MassTransit retry/kill switch vs attempts/pause, outbox/inbox vs idempotent writes); entries for every item in the brief (commit strategy; consumer groups and rebalancing vs competing consumers; auto.offset.reset; max.poll.interval.ms; idempotent writes vs outbox/inbox; DB-down vs DLQ; late-arrival simplification; one alert per transaction vs cases; DemoScenario only for reporting) plus: **rebalancing, three ways, in plain words**: eager (classic range/roundrobin: every member gives up every partition, then the group reassigns, so everything stops briefly), classic cooperative-sticky (the group leader, a client, recomputes the assignment; only the partitions that move are revoked, which takes two rounds), and KIP-848 (the broker computes the assignment and tells each member via heartbeats what to drop and pick up; no group-wide barrier). Each has a short "what you see in the 2-monitor demo logs" line and its RabbitMQ contrast (competing consumers never rebalance; the broker hands any message to any consumer, which is why per-account order is lost there). Also: partitions lost vs revoked (why lost never commits), static membership (optional), raw-bytes consumption, schemaVersion peek, failure classification table, why pause instead of block, dedicated thread, Polly vs EF `EnableRetryOnFailure`, migrations at startup in Dev vs bundles in a pipeline, migration lock, numeric(18,2), single-currency simplification, attempt counts in memory (a message that crashes the process loops forever: simplification), no DLQ replay tool (simplification), report from Kafka + committed-offset reconciliation, session timeout after a hard kill, dev password (simplification), honest test counts, verified-on-this-machine rows, updated "Not built yet".
- README: M2 intro and diagram, prerequisites (postgres image size, port 5432, `.env` now required, `dotnet tool restore`), run the monitor, report, 2-monitor demo (build once, then `dotnet run --no-build` in two windows, Windows file-lock reason; Ctrl+C one, or `Stop-Process -Id <pid>`), crash test (`Stop-Process -Name TxnWatch.Monitor -Force`, ~45 s session timeout explained), DB stop/start, broken-message demos, start over (reset group offsets + drop DB), config table.

## Commits on `m2-monitor` (each builds and tests green)
1. Extract TxnWatch.Kafka; generator uses it.
2. Domain: IRule, the four rules, engine.
3. Rule tests replace the oracle (agent A).
4. PostgreSQL in docker-compose and .env.example.
5. Monitor: persistence + migration.
6. Monitor: parser, processor, DLQ, consumer loop, outage handling + unit tests.
7. Generator: broken-message demos.
8. Monitor: report command.
9. Integration and replay tests (agent B).
10. BUILD_NOTES and README.
11. Fixes from the review (fresh Sonnet agent C, read-only review against the brief and the 10 checks).

## Verification (I run all 10 of the brief's checks myself before handing over)
1. Free space ≥ 2 GB → `docker compose up -d` → kafka, postgres healthy; kafka-init Exited (0); kafka-ui up.
2. `dotnet run --project src/TxnWatch.Monitor` → logs "Assigned +[0,1,2]"; Kafka UI → Consumers → aml-monitor lag → 0.
3. Generator `demo all` → `report`: 1 alert each for the 4 patterns, 0 for near-misses, exit 0.
4. Generator stream for a few minutes → report: injected sent = detected, 0 alerts on normal traffic.
5. Crash test: stream running, `Stop-Process -Name TxnWatch.Monitor -Force`, wait, restart → logs show redelivered messages skipped; report: 0 duplicates, every injected scenario detected, committed-offset reconciliation passes.
6. Second monitor → partitions split (e.g. 2+1); Ctrl+C one → survivor logs "Assigned" for the rest within seconds.
7. `demo broken` → 4 messages in `transactions.dlq` with error headers in Kafka UI; monitor keeps going.
8. `docker compose stop postgres` → retries + "paused" logged, DLQ unchanged, lag grows; `docker compose start postgres` → resumes, report 0 duplicates, nothing missing.
9. `dotnet test` → all green incl. Testcontainers.
10. BUILD_NOTES covers every listed entry (reviewer agent checks too).
Finish by deleting `.artifacts/`, then report: summary, simplifications, anything that didn't work, `docker system df`, free space on S:.
