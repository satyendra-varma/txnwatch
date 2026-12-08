# Build notes

One entry per decision: **what**, **why**, and **Simplification** where this is not production-grade.
Milestones 1 to 4 are built. Anything said about M5–M7 is a plan, and is labelled as one.

M2 (2026-12-04): TxnWatch.Monitor (group aml-monitor) → PostgreSQL 18. 4 pure Domain rules over event-time windows; transaction row = inbox (INSERT … ON CONFLICT DO NOTHING) + UNIQUE (TransactionId, RuleId); offsets stored after the DB commit, auto-committed every 5 s and on handover. DLQ only for messages that can never succeed (9 error headers); DB outage → pause, never DLQ. Verified: hard kill, an accidental full reboot (6 redelivered, 0 duplicates), 2 monitors (KIP-848 and classic), DB stop/start. 247 test methods / 1,000 cases. Not exercised: a held message's partition revoked during an outage; lost partitions; two monitors migrating at the same instant. Simplifications: 1 broker, migrations at startup (Development only), dev password, DLQ is at-least-once, no DLQ replay tool.

M3 (2026-12-06): Serilog → Splunk 10.6.2 via HEC (HTTPS, private dev CA, hostname checked; token limited to index txnwatch, created by splunk-init). Splunk configured as code (index 14 d / 1 GB, saved searches, Dashboard Studio dashboard, DLQ alert). One W3C TraceId per transaction: generator Activity → traceparent header → monitor child Activity → every log line, alerts.trace_id and DLQ records. Account ids masked centrally (****1234). Measured: 2-min Splunk outage lost 0 of 1,591 events; 3-min outage with a 1-min retry limit lost 38% of the monitor's logs; a hung HEC is bounded by RequestTimeout (10 s). Root-caused a 25–52 s consumer stall to Splunk's dirty-start index repair saturating the shared disk; fixed with stop_grace_period 2 min. Free licence checked: HEC works; alerts and remote REST login don't. 361 test methods / 1,206 cases. Simplifications: single Splunk, no HEC ack, in-memory buffer only, unencrypted dev CA key, Web UI over HTTP on loopback; one DB-outage test failed once under disk load (cause not established).

M4 (2026-12-07): TxnWatch.Api (Minimal APIs) behind Microsoft Entra ID: `GET /alerts` (filters, paging), `GET /alerts/{id}` (transaction, review, TraceId, a Splunk link to its journey), `POST /alerts/{id}/close` (FalsePositive or Escalated with a reason; exactly one close wins, by a conditional UPDATE; the rest get 409). Plain JwtBearer with explicit validation (RS256, v2 issuer, aud = the API's client id, 2-min skew), delegated scope `Alerts.Access` plus app roles Alerts.Reader / Alerts.Reviewer, fallback policy = signed in + scope. Commands and queries behind a FluentValidation decorator, no MediatR (licence, gate G8); Problem Details with a traceId on every error; who closed an alert comes from the token's oid and name, never the body. The EF model moved to TxnWatch.Persistence; migration AddAlertReview, applied by the Monitor (the API never migrates). Entra set up from one manifest, by a portal guide or by Setup-Entra.ps1 with a read-only -Check (25 OK on the user's directory); tokens decoded locally by Show-TokenClaims.ps1. Seen on the real directory: reader 200; an unassigned admin gets a token without roles and a 403; an unassigned reader is refused at sign-in (AADSTS50105). Found while testing: 400s logged as 500 (fixed: request logging outermost), a trace-id regex ending in $. Before the push (2026-12-08): a sweep for this machine's real values found M3's Splunk HEC token in .env.example; both Splunk values rotated, empty placeholders, and the sweep kept as scripts/Test-NoSecrets.ps1. Its first CI run caught a Windows-only assumption in the script tests' fake az (fixed; a windows-latest job now runs the script tests under Windows PowerShell 5.1). 646 test methods / 1,716 cases. Simplifications: offset paging, the Monitor's database user, one review per alert (no history), delegated users only (no app-only callers, groups or Conditional Access), dev certificate on loopback.

- [Kafka for a RabbitMQ user](#kafka-for-a-rabbitmq-user)
- [Consuming, for a RabbitMQ/MassTransit user](#consuming-for-a-rabbitmqmasstransit-user)
- [Solution and build](#solution-and-build)
- [Docker and the broker](#docker-and-the-broker)
- [PostgreSQL](#postgresql)
- [Message contract](#message-contract)
- [Producer](#producer)
- [Scenarios and traffic](#scenarios-and-traffic)
- [Generator app](#generator-app)
- [Rules](#rules)
- [Monitor: consuming](#monitor-consuming)
- [Monitor: processing and failures](#monitor-processing-and-failures)
- [Monitor: persistence](#monitor-persistence)
- [Monitor: report](#monitor-report)
- [Splunk for a Seq user](#splunk-for-a-seq-user)
- [Splunk in Docker](#splunk-in-docker)
- [Splunk: index, searches, dashboard, alert](#splunk-index-searches-dashboard-alert)
- [Logging: Serilog → Splunk HEC](#logging-serilog--splunk-hec)
- [Tracing: one TraceId end to end](#tracing-one-traceid-end-to-end)
- [Splunk cheat sheet](#splunk-cheat-sheet)
- [Entra ID for a JWT + RBAC developer](#entra-id-for-a-jwt--rbac-developer)
- [Entra setup: manifest, guide, script](#entra-setup-manifest-guide-script)
- [API](#api)
- [Tests and CI](#tests-and-ci)
- [Verified on this machine](#verified-on-this-machine)
- [Not built yet](#not-built-yet)

---

## Kafka for a RabbitMQ user

The one-sentence version: RabbitMQ is a **smart broker that routes and deletes messages**; Kafka is an
**append-only log that keeps messages and lets each consumer track its own position**.

| Concept | RabbitMQ (MassTransit) | Kafka | What it means for TxnWatch |
|---|---|---|---|
| Where messages live | Queues. A message is gone once acked. | **Partitions** of a topic: ordered, append-only logs. Messages stay until **retention** removes them, whether or not anyone read them. | `transactions` has 3 partitions. A consumer can re-read history by moving its offsets back. The monitor's inbox then skips what it already processed ([replay is not re-evaluation](#replay-is-not-re-evaluation)). |
| Progress tracking | Per-message **ack/nack**; the broker tracks delivery state. | Per-partition **offset**: "I've processed up to here". The consumer commits it (stored in the internal `__consumer_offsets` topic). No per-message ack. | The monitor stores an offset only after the PostgreSQL commit, and librdkafka commits stored offsets every 5 s. A crash in between means re-reading, so processing is idempotent ([the inbox](#idempotent-writes-the-transaction-row-is-the-inbox)). |
| Routing | Exchanges + **routing keys** + bindings decide which queues get a copy. | The producer picks the topic; the **message key** picks the partition (`hash(key) % partitions`). No broker-side routing logic. | Key = `accountId`, so one account's transactions always go to one partition, in order. |
| Scaling consumers | **Competing consumers** on one queue; any consumer gets any message, so ordering across consumers is lost. | A **consumer group** splits a topic's partitions among its members: each partition goes to exactly one member at a time. Max parallelism = partition count. | Group `aml-monitor` runs up to 3 working instances (verified with 2). Each account is still handled by one instance, in order. That's what per-account, stateful rules need. |
| Fan-out | One queue per subscriber, bound to an exchange. | Another consumer group on the same topic. Each group has its own offsets. | A future reporting service would just be a second group. No change to the producer. |
| Failed messages | Dead-letter exchange, configured on the broker. Redelivery is built in. | No broker-side DLQ. The consumer decides: retry, skip, or publish to a DLQ topic itself. | The monitor publishes messages that can never succeed to `transactions.dlq`, with the original bytes and 9 `x-dlq-*` headers. |
| Ordering | Per queue, until there are competing consumers or redeliveries. | Per partition, always. Nothing across partitions. | Ordering is guaranteed per account, which is all the rules need. |

---

## Consuming, for a RabbitMQ/MassTransit user

The same table, from the consumer's side: what each MassTransit/RabbitMQ habit becomes, and what the monitor does.

| You know (RabbitMQ / MassTransit) | Kafka | The monitor |
|---|---|---|
| **Prefetch** (`PrefetchCount`): the broker *pushes* up to N unacked messages to the consumer. | **Fetch**: the client *pulls* batches into a local queue (`fetch.min.bytes`, `max.partition.fetch.bytes`), and `Consume()` hands them out one at a time. The broker keeps no "in flight" state. | librdkafka's fetch defaults; one message at a time on one thread. |
| **Ack / nack** per message. You can ack message 7 and leave 6 pending. | **Commit an offset** per partition: "everything before N is done". There is no ack for one message. | Store the offset after the message is settled (DB commit, redelivery recognised, or DLQ acknowledged); librdkafka commits every 5 s; explicit commits on revoke and shutdown ([commit strategy](#commit-strategy-store-after-the-write-auto-commit-every-5-s)). |
| **Competing consumers**: add consumers to a queue and the broker spreads messages. | **Consumer group**: add members and the group spreads *partitions* (a rebalance). | `aml-monitor`; 3 partitions, so up to 3 members do work ([rebalancing](#rebalancing-three-ways-in-plain-words)). |
| **Redelivery / requeue**: a nacked or unacked message goes back to the queue, possibly to another consumer, out of order. | No requeue. Re-reading means **seeking** a partition back to an offset; everything after it comes again, in order. After a crash the next owner starts at the last committed offset. | Retries happen in-process. During an outage, stray messages are sought back ([pause](#pause-instead-of-block-during-an-outage)). |
| **Dead-letter exchange**: the broker moves rejected or expired messages. | No broker-side DLQ. The consumer publishes to a DLQ topic itself, then commits past the message. | `DeadLetterPublisher`; the offset is stored only after the DLQ write is acknowledged ([failure classification](#failure-classification)). |
| **`consumer_timeout`** (30 min default): the broker closes the channel if a delivery isn't acked in time. | **`max.poll.interval.ms`**: if the app doesn't call `Consume()` within it, the client leaves the group and its partitions move. Heartbeats and the session timeout detect dead *processes* separately. | 5 min, explicit. Nothing blocks that long; an outage pauses and keeps polling ([max.poll.interval.ms](#maxpollintervalms--5-minutes)). |
| **MassTransit retry** (`UseMessageRetry`), **delayed redelivery**, **kill switch** (stop the endpoint when too many messages fail). | Nothing built in. Retry is a loop in your handler; a kill switch is `Pause()` on partitions. | 3 attempts for a failing message, then DLQ. A broken environment pauses every partition and retries the held message on a backoff. |
| **Outbox / inbox** (MassTransit's EF Core outbox keeps an inbox table keyed by MessageId per consumer, so a redelivery is skipped). | Nothing built in. Idempotence is the consumer's job. | The `transactions` row *is* the inbox: `INSERT … ON CONFLICT (transaction_id) DO NOTHING`, in the same DB transaction as the alerts. |
| Message order: per queue, lost with competing consumers or requeues. | Per partition, always. | Per account, because the key is `accountId`. |

---

## Solution and build

### Project layout: Domain, Contracts, Kafka, Observability, Generator, Monitor
- **What:**
  - `TxnWatch.Domain`: Transaction, enums, `AmlThresholds`, and `Rules/` (`IRule`, the four rules, `AmlRuleEngine`,
    `Alert`). No dependencies.
  - `TxnWatch.Contracts`: the v1 wire contract; BCL only, **no Domain reference**, its own enums. M2 added the
    dead-letter header and reason names, the broken-message names, and `TryReadSchemaVersion`. No wire change.
  - `TxnWatch.Kafka`: the Confluent.Kafka plumbing both apps share: `KafkaProducerSettings` (acks=all,
    idempotence, `Murmur2Random`, no topic auto-creation), librdkafka log mapping, the startup topic probe, the
    serializer adapter, `TraceContext` (W3C `traceparent` inject/extract, M3), the OpenTelemetry messaging tag
    names, header helpers. The plan named the reader `GetString`; it is
    `GetLastString`, because Kafka headers can repeat a name and the name should say which one you get (the last,
    as Confluent's own `GetLastBytes` does).
  - `TxnWatch.Observability` (M3): what both apps need for Splunk and tracing: the `Splunk` settings check, the HEC
    sink wiring and its TLS trust, the HEC event formatter, account-id masking, the rate-limited SelfLog, and the
    shared `ActivitySource`. It references no TxnWatch project; its packages are Serilog, `Serilog.Sinks.Splunk`, and
    the configuration binder and logging abstractions (for options binding and its one startup line).
  - `TxnWatch.Generator` (worker, scenarios, producer, demo command) and `TxnWatch.Monitor` (Worker SDK: consumer,
    processing, persistence, report). The Monitor doesn't reference the Generator.
- **Why:** The wire format is a published language that must change slower than the domain model: if Contracts
  reused Domain's enums, renaming `Channel.Atm` would silently change `"channel":"ATM"` on the wire. With separate
  enums, a rename doesn't compile or fails the "every member maps" unit tests (one mapper per app) and the
  golden-file test. Contracts doesn't reference Confluent.Kafka, so any reader can use it without pulling in
  librdkafka's native binaries.
- **Why `TxnWatch.Kafka` now:** M1 kept the Kafka code in the Generator until a second user showed what's really
  shared. M2's DLQ producer is that user: it must partition exactly like the generator (`Murmur2Random`), or a
  dead letter could land on a different partition than its account's other dead letters once the DLQ has more
  than one partition. One `KafkaProducerSettings.Create` gives both producers the same settings.
- Tests see internals through `InternalsVisibleTo`. The Monitor's types are `internal`: it's an app, not a library.

### `global.json` pins SDK 10.0.x
- **What:** `"version": "10.0.100", "rollForward": "latestFeature"`. Any 10.0 SDK at 10.0.100 or later; never 6.0 or 11.
  CI installs from the same file (`setup-dotnet` with `global-json-file`).
- **Why:** SDK 6 is also installed here, and .NET 11 shipped in November 2026. Without the pin, `dotnet` may pick another SDK,
  and local and CI builds would differ.
- Also selects **Microsoft.Testing.Platform** for `dotnet test` (`"test": { "runner": ... }`). xUnit v3 4.x is
  built on MTP v2. That's the .NET 10-native runner, so there's no VSTest adapter or `Microsoft.NET.Test.Sdk` package.

### Build strictness and package management
- **What:** `Directory.Build.props`: Nullable, `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, code
  style enforced in build. `Directory.Packages.props`: central package management. `nuget.config`: nuget.org only, with
  package source mapping.
- **Why:** A warning nobody fixes hides the next real one. The analyzers already caught real issues: a
  culture-dependent log sink (CA1305), and log arguments computed even when the level was off (CA1873), which in
  M2 meant formatting partition lists for log lines nobody would see.
  Central versions mean one file to review and one file for Dependabot (M7). Source mapping stops a package from
  being pulled from an unexpected feed (dependency confusion).
- **Pinned on purpose:** Serilog's hosting packages track .NET majors. `Serilog.Extensions.Hosting` 11.x depends on
  `Microsoft.Extensions.*` **11.0.0**, so these net10.0 apps stay on the 10.x line (10.0.0 / 10.0.1). The same goes
  for EF Core: **10.0.15**, not 11.x, with `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4 (which requires
  EF Core `[10.0.15, 11)`).
- Analyzer rules turned off, each with its reason in `.editorconfig`: CA2007 (`ConfigureAwait`; there's
  no SynchronizationContext in a generic host), and, in tests only, CA1707/CA1515 (test naming, test visibility).
  CA1031 (catching `Exception`) stays on and is suppressed with a reason only at the deliberate catch-alls: the
  last-resort handler in `Program`, the consume thread's top level, and the message handler, which classifies
  every failure.
- **`dotnet-ef` is a local tool**, pinned to 10.0.15 in `.config/dotnet-tools.json` (`dotnet tool restore`). A global
  tool would be whatever version each machine happened to install.

### `.gitattributes`
- **What:** `*.sh text eol=lf`, golden JSON files LF too, and everything under `docker/splunk/` (M3).
- **Why:** On Windows, Git converts text to CRLF on checkout. `docker/kafka/create-topics.sh` runs inside a
  Linux container, and a CRLF script fails with `/bin/sh^M: bad interpreter`. The golden file is compared
  byte-for-byte, so it must not change between OSes. Splunk's `.conf` files are read inside a Linux container
  too, where a CRLF line would end its value in `\r` (`index = txnwatch\r`) and silently not match.

### No MediatR; commands and queries only in the API (M4)
- **Why:** The generator is a producer loop: tick, build a transaction, hand it to Kafka. The monitor is a consume
  loop with one handler. There's no request to dispatch and no pipeline behaviour to add. A mediator would be
  ceremony that hides the one thing worth reading.
- **M4:** the API has requests to dispatch and one pipeline step (validation), so it has command and query handlers
  behind a validation decorator, still without MediatR. See
  [Handlers](#handlers-commands-queries-and-a-decorator-without-mediatr-variation-1b) for the licence (gate G8).

---

## Docker and the broker

### Image: `apache/kafka:4.4.0`, single node, KRaft combined mode
- **What:** The official Apache image, pinned to the latest stable 4.x tag (never `latest`). One process acts as
  both **broker** and **controller** (`process.roles=broker,controller`). Kafka 4.x has no ZooKeeper at all: cluster
  metadata lives in an internal Raft log (KRaft).
- **Why:** Pinning makes `docker compose up` reproducible and makes upgrades a deliberate, reviewable change.
- **Simplification:** Apache documents combined mode as unsuitable for production. Production runs dedicated
  controllers (3, for a Raft quorum that survives one loss) separate from 3+ brokers.

### Memory
- **What:** `KAFKA_HEAP_OPTS=-Xms512m -Xmx512m`, container limit 1 GB. Kafka UI: `-Xmx256m`, limit 512 MB.
  PostgreSQL: limit 512 MB. The healthcheck CLI gets `-Xmx64m`.
- **Why:** 16 GB laptop, and Splunk joined in M3 (2 GB limit; see [Splunk in Docker](#memory-2-gb-limit)). Kafka needs little heap: it relies on the OS page cache for
  log data, which is why the container limit is well above the heap. The healthcheck runs a second JVM inside
  the container, and without its own small heap it would inherit the broker's 512 MB. (Same trap with the Kafka
  CLI tools: run them with `KAFKA_HEAP_OPTS="-Xms64m -Xmx64m"`. Adding only `-Xmx64m` fails, because the
  inherited `-Xms512m` is then larger than the maximum.)

### Two listeners (the classic Kafka-in-Docker bug)
- **What:**

  | Listener | Binds | Advertised as | Used by |
  |---|---|---|---|
  | `INTERNAL` | `0.0.0.0:29092` | `kafka:29092` | other containers (kafka-init, kafka-ui) |
  | `EXTERNAL` | `0.0.0.0:9092` | `127.0.0.1:9092` | programs on the host (generator and monitor under `dotnet run`) |
  | `CONTROLLER` | `0.0.0.0:9093` | not advertised | KRaft quorum only; never published |

- **Why:** A Kafka client connects twice. First it contacts any **bootstrap** server and asks for metadata. The
  broker answers with its **advertised** address for that listener. Then the client reconnects to *that* address
  for everything else. With one listener advertised as `kafka:9092`, the host's first connection works, but the
  second fails: `kafka` doesn't resolve on Windows. Advertise `127.0.0.1:9092` instead, and Kafka UI inside Docker
  would connect to *its own* loopback. Each kind of client needs a listener that advertises an address valid
  from where that client runs. `listeners` is where the broker binds *inside* the container (`0.0.0.0` there is
  the container's network, not your LAN). `advertised.listeners` is what it tells clients.
  `inter.broker.listener.name=INTERNAL` says which one brokers use among themselves.
- **Simplification:** PLAINTEXT, no authentication. Production uses SASL (OAUTHBEARER/SCRAM) over TLS, with ACLs per
  service principal.

### `127.0.0.1`, not `localhost` (Windows resolves `localhost` to `::1` first)
- **What:** The broker advertises `EXTERNAL://127.0.0.1:9092`, both apps default to `BootstrapServers`
  `127.0.0.1:9092`, and compose has a single port binding for Kafka, `127.0.0.1:9092:9092`.
- **The problem:** Windows resolves `localhost` to `::1` (IPv6) *before* `127.0.0.1`, and librdkafka tries the
  addresses in that order. The port was only published on IPv4, so with `localhost` the first attempt went to
  `[::1]:9092` and failed. At every start, librdkafka logged two connection errors and lost about 2 s before it fell
  back to IPv4. Browsers hide this (they race both addresses); Kafka clients don't.
- **Rejected fix 1, also publish `[::1]:9092`:** my first attempt. It's fragile: on a machine with IPv6 disabled,
  Docker can't bind `[::1]` and `docker compose up` fails for `kafka`. The repo is public, so it has to start on
  machines I haven't seen.
- **Rejected fix 2, `BrokerAddressFamily = V4` in the producer:** it works, but only for this one client. Every
  other host-side client (the monitor, a Kafka CLI or Java client on the host) would need its own setting. A
  literal IPv4 address in `advertised.listeners` fixes it at the source: there's no name left to resolve.
- **Verified:** after the change, a generator start logs no IPv6 errors and finds the topic in about 0.1 s.
- **Caveat:** if you override `BootstrapServers` to `localhost:9092`, the *bootstrap* connection can still hit `::1`
  first. Every connection after it uses the advertised `127.0.0.1:9092`. The same reasoning puts the monitor's
  connection string on `Host=127.0.0.1`.

### Published ports are bound to `127.0.0.1` only
- **What:** Kafka `127.0.0.1:9092`, Kafka UI `127.0.0.1:${KAFKA_UI_PORT:-8080}`, PostgreSQL
  `127.0.0.1:${POSTGRES_PORT:-5432}`, and with the `splunk` profile (M3) Splunk's web UI `127.0.0.1:8000`, HEC
  `127.0.0.1:8088` and splunkd's REST port `127.0.0.1:8089`. The internal listener (29092), the controller (9093)
  and Splunk's forwarder input (9997) aren't published at all.
- **Why:** The broker is plaintext with no authentication, Kafka UI has no login and can produce and delete
  messages, and PostgreSQL has a development password. A short `"9092:9092"` binds on **all** interfaces, which
  would offer all three to anyone on the same network.
- **Verified:** `Get-NetTCPConnection -State Listen` shows Docker (`com.docker.backend`) listening on
  `127.0.0.1:9092`, `127.0.0.1:8081` and `127.0.0.1:5435` only (8081 and 5435 from `.env`; see Kafka UI and
  PostgreSQL below). M3: 8000, 8088 and 8089 on `127.0.0.1` only too.
- **Not covered:** the Testcontainers integration tests start their own throwaway containers (and Testcontainers'
  Ryuk cleanup container) on random high ports. Docker publishes those on all interfaces (`::`), its default when no
  host IP is given. They live only while the tests run, with test data only. To change Docker's default for every
  container on a machine, set `"ip": "127.0.0.1"` in Docker Desktop → Settings → Docker Engine.

### Topics are provisioned, never auto-created
- **What:** `auto.create.topics.enable=false` on the broker, **and** `allow.auto.create.topics=false` on every
  client (producers and the monitor's consumer). A one-shot `kafka-init` container (same image, so no second
  download) runs `docker/kafka/create-topics.sh` after the broker is healthy. The script uses
  `--create --if-not-exists`, then **checks the partition count** and exits 1 if an existing topic has the wrong
  shape (`--if-not-exists` alone would silently accept it). Kafka UI starts only after `kafka-init` exits with code 0.
- **Why:** Topics have owners, partition counts, retention and ACLs. In a bank, a platform team or IaC (Terraform,
  Strimzi `KafkaTopic`, etc.) provisions them, not the application on first use. With auto-create on, a typo in a
  topic name would quietly create a new, empty topic. The generator would happily write to it while the monitor
  reads the real one. Both apps check their topics at startup and **stop** (exit code 2) if one is missing.
- `__consumer_offsets` is not an app topic. The broker creates it the first time any consumer group asks for a
  coordinator (Kafka UI, `kafka-console-consumer`, the monitor). `auto.create.topics.enable` doesn't apply to
  internal topics.
- The broker warns that topic names mixing `.` and `_` can collide in metric names. These topics use only `.`.

### `transactions`: 3 partitions, 3-day retention, 6-hour segments
- **Partitions:** 3 lets the monitor run up to 3 working instances and shows key distribution in Kafka UI. You can
  add partitions later, but never remove them. Adding them **remaps keys** (`hash % n` changes), which breaks
  per-account ordering at the moment of the change. So pick the count up front, from target throughput per
  consumer.
- **`retention.ms=259200000` (3 days):** longer than the longest rule window (24 h structuring), with margin to
  replay a day after an incident. It also bounds disk use on a small drive.
- **`segment.ms=21600000` (6 h):** retention only deletes **closed segments**. With the defaults (1 GiB or 7 days
  per segment), a low-volume topic would keep its active segment, and data far older than 3 days, for up to
  a week.
- **Simplification:** Production retention follows replay, audit and regulatory needs (often 7+ days on Kafka).
  The system of record for transactions is elsewhere.

### `transactions.dlq`: 1 partition, 14-day retention
- **Why:** Dead letters wait for a human to investigate, so they're kept longer. The volume is tiny, and one
  partition is a single ordered list of failures, which still preserves per-account order.
  Partitions can be added later if a replay tool needs parallelism.

### Replication factor 1
- **What:** Both topics and all internal topics (`offsets`, `transaction.state.log`, `share.coordinator.state`)
  use RF=1 and min ISR 1.
- **Simplification (important):** One broker can only hold one copy, so a lost disk is lost data, and
  `acks=all` means "the leader has it" and nothing more. **Production: 3+ brokers, RF=3, `min.insync.replicas=2`.**
  Then `acks=all` means at least 2 brokers have every acknowledged write. One broker can fail without losing
  data, and the topic still accepts writes. If two fail, producers get `NotEnoughReplicas` instead of writing
  into a single copy.
- Kafka's durability comes from replication, not from `fsync`: by default the broker leaves flushing to the OS.
  An unplanned Windows reboot during this build (see [Verified](#verified-on-this-machine)) lost nothing, but on a
  single broker that's luck plus a clean VM shutdown, not a guarantee. A power cut could lose the last
  acknowledged messages.

### Kafka UI: `kafbat/kafka-ui:v1.5.1`
- **What:** The original `provectus/kafka-ui` stopped getting releases. **kafbat/kafka-ui** is its actively
  maintained continuation; its README says it carries that project forward. Its latest release, v1.5.1, came out in November 2026. Pinned tag, read-only config
  (`DYNAMIC_CONFIG_ENABLED=false`), loopback-only port.
- **Host port:** `127.0.0.1:${KAFKA_UI_PORT:-8080}`. On the build machine, 8080 was already taken by a local `httpd`,
  so the port can be overridden without editing the compose file: `Copy-Item .env.example .env` gives
  `KAFKA_UI_PORT=8081`. Compose reads `.env` from the project folder by itself, and `.env` is git-ignored, so each
  machine keeps its own.
- **The demo's hint stays generic (decided in M3):** `demo` prints "Kafka UI: http://localhost:8080 (or the
  KAFKA_UI_PORT in your .env)". The generator doesn't read compose's `.env`, and teaching it to, just for one hint
  line, would couple a .NET program to a compose file. The line names the default and the variable instead.
- **Simplification:** No login. Kafka UI can produce and delete messages, so a shared environment would put it
  behind SSO with read-only roles.

### `group.initial.rebalance.delay.ms=0`
- **What:** The broker setting that makes a *classic* group wait (3 s by default) after its first member joins,
  hoping more members arrive before the first assignment. Set to 0.
- **Why:** On a laptop, one monitor starts at a time, and waiting 3 s for members that aren't coming just slows
  every start. Production keeps the default: a deployment starting 3 replicas at once then gets one assignment
  instead of three rebalances. The KIP-848 protocol doesn't use this setting.

---

## PostgreSQL

### Image: `postgres:18.7-alpine3.24`
- **What:** The official image, Alpine variant (about 120 MB compressed, 434 MB unpacked), pinned to the latest 18.x.
- **Why 18, not 19:** PostgreSQL 19 went GA on 2026-11-19, two weeks before this was built. 18 is mature, and it's
  what Npgsql 10 has been tested against the longest. A major-version upgrade is a deliberate migration
  (`pg_upgrade` or dump/restore), not a tag bump, so it should be a choice made later on purpose.
- **Volume:** `postgres-data` is mounted at `/var/lib/postgresql`, **not** `/var/lib/postgresql/data`. From 18 on, the
  image keeps data in `/var/lib/postgresql/<major>/docker`, so a later major upgrade sits next to the old data instead
  of on top of it. Mounting the old path would put the data outside the volume.
- **Healthcheck:** `pg_isready` for the configured user and database, so `docker compose ps` shows `healthy` only
  when the database accepts connections.

### Port 5435 on this machine; credentials from `.env`
- **What:** `127.0.0.1:${POSTGRES_PORT:-5432}:5432`. `.env.example` sets `POSTGRES_PORT=5435`, and the monitor's
  development connection string uses 5435. `POSTGRES_DB/USER/PASSWORD` come from `.env` with
  `${VAR:?copy .env.example to .env}`.
- **Why 5435 (a deviation from the plan's 5432):** on the build machine, 5432 belongs to a locally installed
  PostgreSQL 15 Windows service, and 5433/5434 to other projects' containers. Docker would fail to bind 5432, or
  worse, the monitor would connect to the wrong server. The default stays 5432 for machines without that conflict.
- **Why `:?`:** compose stops with "copy .env.example to .env" instead of starting a database with an empty
  password. No credentials are in `docker-compose.yml`. `.env` is now required, not optional.
- **Simplification:** a development password in a git-ignored `.env` and in the checked-in
  `appsettings.Development.json` is acceptable only because the data is fake and the port is loopback-only.
  Production has no password at all: the monitor would authenticate with a managed identity and an Entra ID token
  (M5, plan).

---

## Message contract

### JSON with `schemaVersion: 1`
- **What:** UTF-8 JSON, camelCase, source-generated `System.Text.Json` (no runtime reflection). Fields:
  `schemaVersion, transactionId, accountId, occurredAt, amount, currency, type, channel, counterpartyCountry`.
  Example (the golden file):
  `{"schemaVersion":1,"transactionId":"0193a5b2-…","accountId":"ACC-000042","occurredAt":"2026-03-15T14:30:05.123Z","amount":9999.99,"currency":"CAD","type":"CashDeposit","channel":"ATM","counterpartyCountry":"CA"}`
- **Compatibility rules:**
  - Readers ignore unknown fields (tolerant reader), so *adding* an optional field is non-breaking.
  - Renaming, removing or retyping a field, or changing an enum's wire name, is breaking and means `schemaVersion: 2`.
  - The **golden-file test** pins the exact bytes of a v1 message and reads them back. Any change to the wire
    format fails a test, and someone has to decide which kind of change it is.
- **Strict on what matters:** `required` members, nullability enforced, enums as names with **integers rejected**,
  amount must be a JSON number, timestamp must carry `Z` or an offset, an unknown `schemaVersion` is rejected.
  The monitor sends every reject to the DLQ with its reason ([failure classification](#failure-classification)).
- **Simplification:** **Avro or Protobuf with a Schema Registry** is the production alternative. The registry
  enforces compatibility (BACKWARD/FORWARD/FULL) *at produce time*, payloads are smaller (binary, with a schema id
  instead of field names), and every team's consumers get generated types. JSON + `schemaVersion` relies on the
  golden test and discipline instead. It's chosen here for readability in Kafka UI and zero extra infrastructure.

### Field decisions
- **`amount` is `decimal`, never `double`.** `0.1 + 0.2` is `0.30000000000000004` in binary floating point. A unit
  test proves the JSON says `0.3`. Two decimal places are kept on the wire (`10000.00`, not `10000`).
  **Risk to note:** JSON numbers have arbitrary precision, but a consumer that parses them into a double (JavaScript, or a
  careless Java mapper) loses it. Common alternatives are amounts as strings or integer minor units (`amountMinor: 999999`).
- **`transactionId` is a UUIDv7** (`Guid.CreateVersion7()`): time-ordered, so as the PostgreSQL primary key new
  rows append to the index instead of splitting random pages. Note: .NET fills the bits after the millisecond
  timestamp randomly, so ids created in the same millisecond aren't ordered among themselves.
- **`occurredAt` is event time, in UTC, written with `Z`.** It's when the transaction happened, not when it was
  published or processed. The monitor's 24 h and 10 min windows use it. Readers accept `+02:00` and normalize to
  UTC, but reject timestamps with no offset, whose meaning would depend on the reader's time zone.
- The Kafka **record timestamp** is left as `CreateTime` (publish time). Event time travels in the payload.
  Overwriting the record timestamp with `occurredAt` would mix two meanings, and time-based retention would treat
  back-dated events as older than they are.
- `currency` ISO 4217, `counterpartyCountry` ISO 3166-1 alpha-2. The Domain constructor enforces both,
  plus amount > 0, a UTC offset, a non-empty id and defined enum values.

### Headers
- **`traceparent`** (W3C Trace Context, `00-<32 hex trace id>-<16 hex span id>-01`): a new root trace per
  transaction, because each one starts here with no upstream caller. Since M3 it comes from a real `Activity` (the
  producer span), and the monitor continues that trace, so one TraceId follows a transaction through generator →
  Kafka → monitor → PostgreSQL → Splunk. See [Tracing](#tracing-one-traceid-end-to-end).
- **`x-demo-scenario`** (`none`, `structuring`, `structuring-near-miss`, `broken-json`, …): ground truth for measuring
  what the monitor catches (true positives, false positives on near-misses, misses). **The monitor never uses it for
  detection**, and the same goes for the `DEMO-`/`INJ-` account prefixes. `MessageParser` doesn't read headers at
  all; the handler copies the header into the `demo_scenario` column, which only the report reads. A rule that reads
  the answer key isn't a rule. In production, no such header exists.

---

## Producer

### Key = `accountId`
- **Why:** Kafka orders messages per partition, and the key decides the partition. Keying by account puts all of
  one account's transactions on one partition, in production order. The rules are per-account and stateful
  (counting deposits in 24 h, transactions in 10 min), so one consumer instance sees all of an account's
  transactions, in order, without coordination.
- **Trade-off:** A single very busy account (a large business) is a **hot partition** that one consumer has to keep up
  with. Re-keying would break per-account order, so in production you'd see it in partition-lag metrics first.

### `Partitioner = Murmur2Random`
- **Why:** librdkafka's (and so Confluent.Kafka's) default partitioner is `consistent_random` (CRC32). The Java
  client hashes keys with **murmur2**. In a bank, Java and .NET services share topics. With different
  partitioners, the same account produced from both would land on two partitions, and per-account ordering is gone.
  `murmur2_random` = Java-compatible murmur2 for keyed messages, random for null keys. Set once in
  `KafkaProducerSettings`, so the generator and the monitor's DLQ producer can't differ.
- **Proven:** The integration test ports Java's `Utils.murmur2` and checks that every one of 60 messages landed on
  `toPositive(murmur2(key)) % 3`.

### `Acks = All`, `EnableIdempotence = true`
- **`acks=all`:** The leader acknowledges only once every in-sync replica has the write, so an acknowledged
  message survives losing the leader. With RF=1 here, that's just the leader (see the RF note above).
- **Idempotence:** The broker gives the producer an id (PID). Each message carries a per-partition sequence number,
  and the broker discards a retry it has already written. Effects: **no duplicates caused by the producer's own
  retries**, and **per-partition order survives retries**, even with up to 5 requests in flight. It implies
  `acks=all` and unlimited retries within `delivery.timeout`.
- **What idempotence does NOT give you (no end-to-end exactly-once):**
  - It covers one producer *session*. If the generator crashes after Kafka wrote a message but before the ack
    arrived, and the app re-sends after a restart, that's a new PID, and the duplicate is accepted.
  - It does nothing for consumers. The monitor commits offsets after writing to PostgreSQL, so a crash between the
    write and the commit re-processes messages (**at-least-once**). The monitor is idempotent itself: the
    `transactions` table is an inbox keyed by `transactionId` ([how](#idempotent-writes-the-transaction-row-is-the-inbox)).
  - Kafka **transactions** (`transactional.id` + `read_committed`) give exactly-once only for read-from-Kafka →
    write-to-Kafka. Nothing in Kafka makes "write to PostgreSQL + commit offset" atomic. That's the same problem the
    MassTransit transactional outbox solves on the producing side.

### Fire-and-forget produce with delivery reports; counters
- **What:** The stream uses `Produce(topic, message, deliveryHandler)`: it hands the message to librdkafka's buffer
  and returns. The outcome arrives later on the delivery handler, which logs partition and offset at **Debug**
  and counts delivered/failed. Every 10 s the app logs `Produced / delivered / failed / in flight`.
  The demo uses `ProduceAsync` and awaits the acks, because it prints offsets.
- **Why:** Awaiting each `ProduceAsync` one by one caps throughput at one round trip per message. The counters
  prove at shutdown that nothing was dropped: `Produced 163, delivered 163, failed 0, undelivered 0`.
- **Backpressure:** If librdkafka's local queue fills up (`Local_QueueFull`, 100,000 messages by default), the loop waits
  and retries instead of dropping.
- **Broker down:** librdkafka keeps buffered messages and retries for `message.timeout.ms` (default **5 minutes**,
  deliberately unchanged), logging connection errors through the error handler. Verified: a 28 s outage took the
  in-flight count to 115, and after the restart `Produced 350, delivered 350, failed 0`. An outage longer than 5
  minutes would fail those messages, and they'd be counted and logged as failed. The app never crashes for that.

### Flush on shutdown
- **What:** On Ctrl+C or SIGTERM the loop stops, `Flush(FlushTimeout = 10 s)` waits for buffered messages, and
  final counters are logged. The host shutdown timeout is set to 30 s, and validation keeps `FlushTimeout` below it.
  `Dispose` does **not** flush in Confluent.Kafka, so this has to be explicit.
- **Simplification:** Messages still undelivered when the flush times out (broker down at shutdown) are lost and logged as
  such. That's acceptable for a generator, whose data is fake and re-creatable. A real producer of business events
  would write to a transactional outbox first.

### Missing topic vs. broker down
- **What:** At startup the producer asks for the topic's metadata (5 s timeout).
  - Topic missing → **Critical log, exit code 2**: that's a configuration error, and retrying won't fix it.
  - Broker unreachable → warning, then keep producing into the buffer: that's transient.
  - A fatal client error (e.g. idempotence sequence broken) → Critical log, clean stop with exit code 3, because
    that producer instance can't recover. A supervisor restarts the process.
- The monitor uses the same probe (`TopicProbe`, now in `TxnWatch.Kafka`) for both of its topics, with the same
  exit codes.

### Settings deliberately left at their defaults
`linger.ms` (5 ms), `batch.size`, `compression.type` (none), `message.timeout.ms` (5 min),
`max.in.flight.requests.per.connection` (5, the maximum idempotence allows while keeping order). Every setting
that *is* changed has a reason in `KafkaProducerSettings.cs` and above. The DLQ producer is the one exception,
with its own reason ([DLQ record](#the-dlq-record)).

---

## Scenarios and traffic

### Each scenario fires exactly one rule; each near-miss fires none
| Scenario | Shape | Why this shape |
|---|---|---|
| `large-cash` | 1 cash deposit of **exactly $10,000.00** | Tests the boundary itself: `>=`, not `>`. |
| `large-cash-near-miss` | 1 cash deposit of **$9,999.99** | One cent under. |
| `structuring` | **3** cash deposits of $8,000–$9,999, sent now, `occurredAt` spread over the past ~20 h | Minimum count; each under large cash, so only structuring fires. |
| `structuring-near-miss` | **2** such deposits | One short. |
| `velocity` | **11** card payments, 30 s apart (5 min) | One over the limit. Small card payments, so no cash rule fires. |
| `velocity-near-miss` | **exactly 10**, 30 s apart | At the limit. |
| `high-risk-country` | 1 online **wire** to a listed country | A wire isn't cash, so large cash can't fire. |
| `high-risk-country-near-miss` | the same kind of wire to a foreign country **not** on the list | Only the country differs. |

- **No gap between the structuring band and large cash:** the band is `[8,000.00, 10,000.00)`. Read naively,
  "$8,000–$9,999" leaves $9,999.50 belonging to neither rule. The generator uses whole dollars 8,000–9,999, so it
  fits either reading.
- **Structuring and event time:** the deposits are *produced* within one second but *dated* hours apart. A rule
  that counted by processing time would see 3 deposits in 1 second (right answer, wrong reason). Re-run the
  near-miss tomorrow and processing-time counting could fire on a day's worth of unrelated deposits. Event time is
  the only correct basis, and it's what the rules use.
- **Background, not built:** in Canada, FINTRAC's Large Cash Transaction Report covers $10,000+ in cash, either in a
  single transaction or in several within 24 consecutive hours (the "24-hour rule"). The large-cash rule only checks
  single transactions. Two $8,500 deposits (our structuring near-miss) would be reportable under the 24-hour rule.
  That's a good example of why rule definitions need compliance sign-off. Check current FINTRAC guidance before
  quoting any of this.
- **High-risk list:** default `KP, IR, MM` (the jurisdictions on FATF's "call for action" list when I wrote this).
  It's illustrative. Production loads a governed, versioned reference list. The generator and the monitor each
  configure it, and a unit test fails if their `appsettings.json` lists differ.

### Scenario accounts are always new and never shared with normal traffic
- **What:** Normal traffic uses `ACC-000001…ACC-00N`. Every demo run uses a new `DEMO-xxxxxxxxxx`, and every
  scenario the stream injects uses a new `INJ-xxxxxxxxxx` (40 random bits from a v4 GUID). **Never seeded.**
- **Why:** If normal traffic reached a near-miss account, the velocity near-miss (exactly 10) would become 11 and
  fire. The test would then fail for the wrong reason. Running a demo twice must not add up across runs either
  (2 + 2 structuring deposits = 4).

### Normal traffic is engineered never to trigger a rule
- **Plainly:** the normal traffic (`ACC-` accounts) is built so that it **cannot** fire any of the four rules.
  Every alert the monitor raises comes from an injected scenario. So its alert numbers only show whether it catches
  the planted patterns and stays quiet on the near-misses. **They say nothing about real-world false-positive
  rates.** Real customers make legitimate $12,000 cash deposits, pay suppliers in listed countries and have busy
  days, and that's where real false positives come from. None of that is in this data, on purpose.
- **Why build it that way:** so "what did the monitor catch" has an exact answer key (`x-demo-scenario`). Measuring
  false positives would need realistic messy traffic and labels for it. That's a separate exercise, not planned.
- **How (by construction, not by filtering afterwards):**
  - Cash ≤ $3,000, far below the $8,000 structuring floor and the $10,000 large-cash threshold.
  - Counterparties are home (CA) or foreign countries minus the configured list. Validation rejects a list that
    contains CA.
  - At most **5 transactions per account in any 10-minute window**, half the velocity limit. See next.
- **Tested:** 20,000 normal transactions (3 seeds) replayed through the real `AmlRuleEngine`, the way the monitor
  processes them, raise nothing.

### How "at most 5 per account per 10 minutes" is enforced
- **Mechanism:** `BaselineTraffic` keeps, for each normal account, a queue of the event times of its transactions in
  the last 10 minutes. To place a normal transaction it picks an account, drops timestamps *strictly* older than
  now − 10 min, and uses the account only if fewer than 5 remain (then records the new time). A transaction
  exactly 10 minutes old still counts, which matches the velocity rule's inclusive window.
  - It tries up to 64 random accounts first. With valid settings at most about half the slots are in use, so the
    first or second try almost always works.
  - Then it scans every account once, from a random start. If any account has room, it's found.
  - If none has room, it **throws** instead of sending a sixth. The cap is never exceeded; the generator would stop
    first.
- **It depends on rate and accounts, so startup validation enforces it.** Each account offers 5 slots per 10
  minutes, `5 × NumberOfAccounts` in total. The loop's token budget lets through at most about
  `600 × MessagesPerSecond` transactions in any 10 minutes, plus a small burst (a full budget of
  `max(rate, 1) + 1` and an 11-message velocity scenario overdrawing it by 10). Normal traffic is part of that.
  - Just fitting needs `NumberOfAccounts ≥ ~120 × MessagesPerSecond`.
  - `ValidateOnStart` requires **`NumberOfAccounts ≥ 240 × MessagesPerSecond`** (and at least 10): twice that, so
    normal traffic uses at most about half the slots and random picks stay cheap. Worked through, every combination
    the validator accepts fits, including tiny rates where the 10-account minimum takes over.
  - Example: 5 msg/s needs at least 1,200 accounts (appsettings uses 2,000). With 1,199 the app exits at startup
    with exit code 1 and a message naming `NumberOfAccounts`.
- **Tested:** no account gets a 6th transaction within 10 minutes over 20,000 transactions at 5 msg/s on exactly
  1,200 accounts. In another test, 1,000 accounts are filled to exactly 5 at one instant (all 5,000 slots, which
  forces the scan fallback). The next pick throws, still throws exactly 10 minutes later, and succeeds one tick
  after that. The validator test checks 1,200 passes and 1,199 fails at 5 msg/s.
- **Limit: the history is per process.** It lives in memory. A restart within 10 minutes starts from zero, so an
  account can reach 5 + 5 = 10, still not over the limit. That's why the cap is half the limit and not 10. Three
  runs inside 10 minutes, or two generators running at the same time, could push an `ACC-` account to 11 and fire
  velocity. Demo and injected scenarios use their own new `DEMO-`/`INJ-` accounts and don't touch `ACC-` ones.

### Injection rates and seed
- **What:** `InjectionRates` maps scenario name → probability that a generated item is that scenario. Unknown names
  fail validation, which catches typos in config the same way the topic check does. Each rate is capped at 0.1, and the
  total at 0.5. `RandomSeed` repeats a run's amounts, timings and scenario choices. Ids (`transactionId`, scenario
  accounts) are always new, so a seed repeats the *shape* of a run, not its *identities*.

---

## Generator app

- **Hosting:** `Host.CreateApplicationBuilder` with a `BackgroundService`. The loop ticks every 100 ms with a token
  budget, so injected bursts (11 messages) don't break the average rate.
- **Options pattern + `ValidateOnStart`:** a hand-written `IValidateOptions<GeneratorOptions>` covers cross-field rules
  (accounts vs. rate, country codes, home country not on the list, rate keys and sums, flush timeout vs. shutdown
  timeout). Invalid config exits at startup with every failure listed.
- **Logging:** Serilog is the `ILogger` provider (console sink, invariant culture). All events are source-generated
  `[LoggerMessage]` methods in `GeneratorLog.cs`: stable EventIds, no allocations when a level is off (that matters for
  the per-message Debug line), and named properties (`AccountId`, `TransactionId`, `Partition`, `Offset`, `Scenario`)
  that stay structured fields for any sink. librdkafka's own logs go through the same pipeline instead of stderr.
  M3 added the Splunk HEC sink and account-id masking through `TxnWatch.Observability`
  ([Logging: Serilog → Splunk HEC](#logging-serilog--splunk-hec)); the EventIds stayed, and four event names
  changed so a journey reads well in Splunk.
- **Demo command, option (a):** `dotnet run --project src/TxnWatch.Generator -- demo <scenario|all|list>`. Same binary,
  same DI registrations, same `TransactionProducer`, so a demo message can't be partitioned or serialized differently
  from a stream message. A separate CLI would be a second producer setup that could drift. An HTTP endpoint would be
  an unauthenticated "inject transactions" API. The demo checks the topic first and exits 2 if Kafka isn't up,
  instead of waiting out the 5-minute delivery timeout.

### Broken-message demos
- **What:** `demo broken-json | broken-schema-version | broken-amount | broken-overflow`, or `demo broken` for all
  four. Each uses a fresh `DEMO-` account as key, a real `traceparent`, and `x-demo-scenario` = its name.

  | Demo | What's wrong | The monitor's verdict |
  |---|---|---|
  | `broken-json` | a valid message cut off mid-way | `DeserializationFailed`, at once |
  | `broken-schema-version` | a valid v1 shape with `schemaVersion: 99` | `UnsupportedSchemaVersion`, at once |
  | `broken-amount` | valid JSON with amount −250.00 | `ValidationFailed` (the Domain refuses it), at once |
  | `broken-overflow` | amount 99,999,999,999,999,999.99: valid JSON, valid Domain, too big for `numeric(18,2)` | PostgreSQL error 22003 on 3 attempts, then `ProcessingFailed` |

- **How they're sent:** as raw bytes through a *dependent* producer (`DependentProducerBuilder<string, byte[]>`)
  that shares the main producer's librdkafka handle: same connection, same settings (acks=all, idempotence,
  `Murmur2Random`). The normal serializer can't write broken JSON on purpose, and a second producer setup could drift.
- `demo all` stays the 8 AML scenarios, and `demo list` shows both groups. `BrokenMessageNames` is separate from
  `ScenarioNames`, so the scenario catalogue (and the tests that walk it) only ever means "AML pattern".
- A unit test runs the monitor's own `MessageParser` over each broken message and checks the expected reason, so
  the demo and the monitor can't drift apart unnoticed.

---

## Rules

### Rules are pure Domain code
- **What:** `IRule { RuleId; LookBack; Evaluate(current, history) }`: no database, no Kafka, no clock. Everything a
  rule needs is in its arguments. `AmlRuleEngine` runs the four rules on one transaction and returns 0 to 4 alerts,
  at most one per rule.

  | Rule | Fires when | Window |
  |---|---|---|
  | `large-cash` | a cash deposit or withdrawal of **≥ $10,000.00** | the transaction alone |
  | `structuring` | the current transaction is a cash deposit in **[$8,000.00, $10,000.00)**, and such deposits in the window, current included, number **≥ 3** | `[occurredAt − 24 h, occurredAt]` |
  | `velocity` | transactions of any kind in the window, current included, number **> 10** | `[occurredAt − 10 min, occurredAt]` |
  | `high-risk-country` | the counterparty country is on the configured list | the transaction alone |

- **Event time, both ends inclusive.** A deposit exactly 24 h earlier counts; 24 h + 1 tick doesn't. The same for
  velocity's 10 minutes. Tests pin both edges with literals.
- **Why pure:** the rules are the part a compliance reviewer reads. Pure functions can be tested at every boundary
  in microseconds, replayed over any history, and reused by a backfill job or an API later without dragging the
  consumer along.
- **The engine guards the inputs:** history must not contain the current transaction (it would be counted twice) or
  another account's transactions (accounts never combine). These are the "no double count" invariants. They live
  in the Domain, not in a SQL `WHERE` clause that someone could edit. `MaxLookBack` (24 h, the widest rule window)
  tells the monitor how much history to load, and each rule filters that history to its own window, so loading
  more never changes a result (tested).
- All thresholds come from `AmlThresholds`, which the generator also uses to build its scenarios.

### Tests assert literals; the oracle is gone
- **What:** M1 had a test-only reference implementation of the rules (an "oracle") to judge the scenarios. Now that
  real rules exist, the oracle is deleted (sub-agent A). Per-rule tests assert **literal** boundaries ($10,000.00
  vs $9,999.99, $7,999.99/$8,000.00/$9,999.99/$10,000.00, 24 h vs 24 h + 1 tick, 10 vs 11 in 10 minutes). Scenario
  tests replay each generated batch through the real engine the way the monitor does: each transaction against the
  previously processed ones of its account.
- **Why:** if someone edits a constant in `AmlThresholds`, the generator and the rules move together. Literals in
  the tests are what keep that from going unnoticed.

### One alert per triggering transaction, not cases
- **What:** an alert is (transaction, rule). The 4th in-band deposit in 24 h raises another structuring alert; the
  12th transaction in 10 minutes raises another velocity alert. Each alert lists the related transactions that made
  it fire, oldest first. Status `Open`/`Closed`; nothing in M2 closes alerts.
- **Why:** it's a simple identity the database can enforce (`UNIQUE (transaction_id, rule_id)`), which makes
  idempotence checkable.
- **Simplification:** a real AML system groups alerts into **cases** (one investigation for a burst of 15
  transactions, not 5 alerts), with deduplication across sliding windows and analyst workflow. That's case
  management, a layer above the rules. Not built.

### Late arrivals are evaluated once (simplification)
- **What:** each transaction is evaluated once, when it arrives, against the stored transactions of its account with
  `occurredAt` at or before its own.
- **The gap:** a transaction that arrives *late* (its `occurredAt` is earlier than transactions already processed)
  is judged correctly for itself, but the later transactions are not re-judged with it in their window. Example:
  deposits dated 10:00 and 14:00 are processed; then a deposit dated 12:00 arrives. At 12:00 only 10:00 counts
  (2 deposits, no alert), and 14:00 was judged when only 10:00 existed. Three in-band deposits within 24 h,
  no structuring alert.
- **Why accepted here:** messages for one account arrive in production order (one partition), and the generator
  produces each scenario in event-time order. Late arrival means a source system sent old transactions late, e.g. a
  branch uploading an offline batch.
- **Production:** on a late arrival, re-evaluate the account's transactions after it within the widest window
  (the inbox would need to allow re-evaluation without duplicate alerts, which the UNIQUE index already gives), or
  run a periodic sweep over recent history. Stream processors handle this with explicit grace periods.

### Single currency (simplification)
- **What:** thresholds are plain numbers, compared with the amount whatever its currency. The generator sends only
  CAD.
- **Production:** convert to the reporting currency at the transaction's rate first (FINTRAC thresholds are in CAD),
  and refuse currencies with no rate. A $10,000 USD deposit is not the same event as a $10,000 CAD one.

---

## Monitor: consuming

### Commit strategy: store after the write, auto-commit every 5 s
- **What:** `EnableAutoOffsetStore=false`, `EnableAutoCommit=true`, `AutoCommitIntervalMs=5000` (explicit, though it's
  the default). After a message is **settled** (committed to PostgreSQL, recognised as a redelivery, or acknowledged
  by the DLQ) the loop calls `StoreOffset(message)`, which records offset + 1. librdkafka's background thread
  commits whatever is stored every 5 s. On top of that, a synchronous `Commit()` runs in the partitions-revoked
  handler and before `Close()`, and logs the committed offsets ("Nothing new to commit" when auto-commit got there
  first).
- **Why:** we decide **what** may be committed (only settled messages); librdkafka decides **when**.
  - Rejected, the default auto-store: the offset is stored when `Consume()` returns the message, *before* the DB
    write. A crash in between commits past a message that was never written: **lost**, silently (at-most-once).
  - Rejected, `Commit()` after every message: a broker round trip per message, the throughput ceiling, for nothing,
    because the inbox absorbs redeliveries anyway.
- **Cost:** a hard kill redelivers up to ~5 s of messages. Verified twice: an unplanned reboot left 6 messages written
  but not committed, and a `Stop-Process -Force` left 16. On restart the monitor skipped exactly those
  ("Already processed: redelivered message skipped"), and the report found 0 duplicates.
- **The guarantee, said plainly:** at-least-once delivery + idempotent processing = each transaction's effects
  (its row and its alerts) happen exactly once. That's not Kafka "exactly-once": Kafka transactions can't include
  a PostgreSQL commit.

### Consumer groups and rebalancing vs competing consumers
- **RabbitMQ:** competing consumers never rebalance. The broker hands each message to whichever consumer is free.
  That's simple and load-balances perfectly, but two deposits of one account can be processed at the same time by
  two consumers. A structuring count would race, and per-account order is gone.
- **Kafka:** the partition is the unit of ownership. When a member joins or leaves, the group reassigns
  partitions: a **rebalance**. While a partition moves, nobody consumes it. In exchange, one member sees every
  message of an account, in order.
- With 3 partitions, a 4th monitor would get nothing and wait as a standby. More partitions would allow more
  monitors, but the partition count is fixed early ([why](#transactions-3-partitions-3-day-retention-6-hour-segments)).

### Rebalancing, three ways, in plain words
Each is shown with what the 2-monitor demo logs (monitor A running, monitor B starts, then B stops with Ctrl+C).

1. **Eager** (classic protocol with the `range` or `roundrobin` assignor, the old default). Every member gives up
   **every** partition, the group leader (one of the clients) computes a new assignment, and everyone picks up
   theirs. Stop-the-world: all partitions pause, even ones that end up back with the same owner. *The monitor doesn't
   offer this mode.* In the demo you would see A revoke all of `[0,1,2]` and then get two of them back.
2. **Classic cooperative-sticky** (`--Monitor:GroupProtocol Classic`). Still a client-side leader, but only the
   partitions that must move are revoked, so it takes **two rounds**: round 1 takes them from their old owner,
   round 2 gives them to the new one. The others never stop.
   Verified: B started at 20:53:16.9. Round 1 at 20:53:18.09: A logged `Revoked -[0], keeps [1,2]` and B
   `Assigned +[], now owns []`. Round 2 at 20:53:21.14: B logged `Assigned +[0], now owns [0]`. Partition 0 had no
   owner for 3 s; 1 and 2 kept going. When B stopped (`Left the group` at 20:53:37.33), A logged
   `Assigned +[0], now owns [0,1,2]` 2 s later: a leaving member needs only one round.
3. **KIP-848, the new consumer protocol** (the default, `GroupProtocol=Consumer`; GA in Kafka 4.0 and librdkafka 2.12).
   The **broker** computes the assignment and tells each member, in its heartbeat responses, what to drop and what
   to take. There's no group-wide join/sync barrier: members converge one at a time.
   Verified: B started at 20:38:08.9. A logged `Revoked -[2], keeps [0,1]` at 20:38:12.06 and B logged
   `Assigned +[2], now owns [2]` at 20:38:14.22, about one heartbeat interval (5 s) after joining. On Ctrl+C, B
   logged `Revoked -[2], keeps []` and `Left the group` at 20:40:05.93, and A logged
   `Assigned +[2], now owns [0,1,2]` at 20:40:07.30.
- **RabbitMQ contrast:** none of this exists there, because nothing is owned. That's the price of per-account
  order.
- **Why KIP-848 by default:** fewer moving parts in the client, no stop-the-world, and it's where Kafka is heading.
  With it the session timeout, heartbeat interval and assignor are **broker** settings
  (`group.consumer.session.timeout.ms` 45 s, `group.consumer.heartbeat.interval.ms` 5 s), and librdkafka rejects
  them on the client. So the validator refuses `SessionTimeout` unless the protocol is Classic.
- **Why keep Classic:** many clusters and most existing Java consumers still run it, and it's the version most
  interview questions are about. `CooperativeSticky` is chosen over eager because eager stops everything for
  every change.
- Both handlers log at Information: `Assigned +[added], now owns [all]` and `Revoked -[removed], keeps [rest]`.
  Both protocols are incremental, so "added" is only what's new.

### Revoked vs lost: only revoked commits
- **Revoked** is a clean handover: while the handler runs, we still own the partitions, so we commit what we
  processed, and the next owner doesn't redo it.
- **Lost** means our membership is already gone: the session expired, or we were fenced (the process was frozen in
  a debugger, a long GC pause, or `max.poll.interval.ms` passed). The group has already given the partitions to
  someone else. A commit would be rejected, and our stored position is stale anyway. So the lost handler logs a
  warning, drops a held outage message if it was on one of those partitions, and **commits nothing**. The new owner
  restarts at the last committed offset, and the inbox absorbs the overlap.
- While shutting down, `Close()` triggers a revoke right after the shutdown commit, so the revoke handler skips its
  own commit. The demo logs show it: `Nothing new to commit on shutdown`, then `Revoked -[2], keeps []` and no
  second commit.
- **Not exercised live:** losing partitions needs a process that is alive but stops polling past the timeout. A
  hard kill doesn't do it (the process is gone, so no handler runs).

### Static membership (optional, off by default)
- **What:** `Monitor:GroupInstanceId`. A member with a fixed instance id that restarts within the session timeout
  gets its partitions back without a rebalance. Typical use: a Kubernetes StatefulSet with the pod name as the id,
  so a rolling restart doesn't shuffle partitions.
- **Why off:** two running monitors with the same id would fence each other: Kafka refuses one of them, and a
  fenced instance is a fatal error (exit code 3). Opt-in, one id per instance.
- Tested only at the configuration level (the setting reaches `group.instance.id`). Not exercised live.

### `auto.offset.reset = earliest`
- **What:** applies only when the group has **no committed offset** for a partition: a brand-new group, or offsets
  that expired (`offsets.retention.minutes`, 7 days by default, counted from when the group became empty).
- **Why earliest:** a new monitor deployment reads the retained 3 days. For AML, skipping history it has never seen
  is the worse failure; re-reading costs only time, because the inbox absorbs it. `latest` would silently skip
  everything produced before the first start.
- **Watch for:** a monitor that's down for more than 7 days loses its offsets and replays 3 days on return.
  Harmless here, but slow.

### `max.poll.interval.ms` = 5 minutes
- **What:** explicit (it's the default). If the app doesn't call `Consume()` for that long, librdkafka decides the
  member is stuck, leaves the group, and its partitions move. RabbitMQ's nearest equivalent is `consumer_timeout`.
- **Why it's safe here:** one message takes milliseconds. The slowest case is a database attempt with Polly's
  retries, about 10 s with the database stopped (see below), times 3 attempts. An outage never blocks: the loop
  pauses and keeps polling at least every second. The shutdown grace period is 10 s.
- With the Classic protocol, the validator also keeps `SessionTimeout` between 6 s (the broker's minimum) and 5
  minutes, because librdkafka refuses a session timeout above `max.poll.interval.ms`.

### Consume raw bytes; deserialize in the handler
- **What:** `ConsumerBuilder<byte[], byte[]>`. `MessageParser` turns key and value bytes into a `Transaction` or a
  rejection with a reason.
- **Why:** with a typed deserializer, a bad message throws `ConsumeException` out of `Consume()`. The offset doesn't
  move, and the next `Consume()` returns the same message: a poison loop, unless you catch it and seek past it,
  which loses the bytes. As raw bytes, a bad message is data to route, and the DLQ gets the exact original.
  MassTransit does this routing for you (a message it can't deserialize goes to the `_error` queue); with Kafka
  it's the consumer's code.

### Peek at `schemaVersion` before deserializing
- **What:** `TransactionEventJson.TryReadSchemaVersion` reads only the top-level `schemaVersion` with a
  `Utf8JsonReader`. If it's not 1, the message is `UnsupportedSchemaVersion` without a full deserialization.
- **Why:** a future v2 may rename fields. Deserialized as v1, it would fail with "missing required property" and be
  classified as `DeserializationFailed`, which says "the producer sends garbage". `UnsupportedSchemaVersion` says
  "deploy a monitor that reads v2, then replay these from the DLQ": a different fix and a different team.

### Dedicated consume thread
- **What:** `ExecuteAsync` starts a named thread, `aml-monitor-consumer`, and returns a task that completes when the
  thread ends. Async database calls are awaited with `GetAwaiter().GetResult()` on that thread.
- **Why:** `Consume()` blocks (up to 1 s here). A `BackgroundService` runs `ExecuteAsync` synchronously until its
  first `await`, so a blocking loop there would hold up host startup. Blocking on async code is safe on this thread:
  the generic host has no SynchronizationContext, and the thread is ours, not one taken from the thread pool.
- Rebalance handlers run inside `Consume()`, on the same thread, so the outage state needs no locks.
- **Simplification:** one thread processes all assigned partitions in turn. Per-partition workers would be the
  next step for throughput, keeping order within each partition. Not needed at 5 msg/s.

### Pause instead of block during an outage
- **The problem:** when PostgreSQL is down, every message fails the same way. The choices:
  - Block in a retry loop: the loop stops calling `Consume()`. Past `max.poll.interval.ms` the member is thrown out,
    its partitions move to a member with the same broken database, and the group churns.
  - Dead-letter the failures: wrong. A broken environment is not a bad message, and the DLQ would fill with good
    transactions.
  - **Pause** (chosen): `Pause()` every assigned partition, keep the failed message in hand, and keep calling
    `Consume()` (at most 1 s). Paused partitions return nothing, but the member stays in the group, and
    rebalance callbacks still run. The held message is retried on an exponential backoff with ±20% jitter
    (1 s, doubling, capped at 30 s). On success its offset is stored, every partition resumes, and the log says
    how long it was paused.
- **Stray messages:** a message fetched before the pause, or from a partition assigned during the outage, can still
  come out of `Consume()`. The loop seeks its partition back to that offset and pauses it, so nothing is skipped and
  order is kept. Partitions assigned during an outage are paused as soon as they arrive.
- **If the held message's partition moves away** (revoked or lost during the outage), the message is dropped from
  hand and everything else resumes; the new owner will process it from the committed offset.
- Nothing is committed or dead-lettered during an outage. The lag grows, visibly, in Kafka UI and in the report.
- MassTransit's nearest equivalent is the **kill switch**, which stops a receive endpoint and restarts it later.
- **Verified:** `docker compose stop postgres` → `OUTAGE: NpgsqlException: Failed to connect to 127.0.0.1:5435 …
  Paused [0,1,2] and holding p0@4`; after `docker compose start postgres` → `Outage over: p0@4 processed after
  00:00:37.99. Resumed [0,1,2]`, then the backlog was processed.
- **Partitions that move during an outage** are covered by an integration test (added after review: sub-agent C
  found these paths built but never run). Two monitors share the partitions, PostgreSQL freezes, one monitor leaves
  while the other is paused. In one run the survivor logged `Assigned +[0,1], now owns [0,1,2]`, then `p0 rewound to
  offset 13` (a message from the new partition came out of the same `Consume()` call that ran the assignment
  callback, before the loop could pause it) and `Newly assigned [1] paused until the outage ends`; nothing was
  processed, dead-lettered or committed until the database returned, then everything was processed once and the
  report passed. Which of the two pause paths a moved partition takes is a race with the fetch, so the test accepts
  either.
- **Not exercised:** the held message's own partition being revoked or lost during the outage (`HeldMessageDropped`),
  and lost partitions in general. The test can't choose which partitions move. The logic was reviewed, not run.
- **Each outage retry runs the whole Polly pipeline** (4 tries). On Windows, connecting to a closed localhost port
  takes about 2 s (TCP retries the SYN before giving up), so with the database stopped one retry cycle is about
  10 s, more than the backoff numbers alone suggest.

### Graceful shutdown
- **What:** on Ctrl+C or SIGTERM the current message finishes, its offset is stored, `Commit()` runs and logs the
  committed offsets, and `Close()` leaves the group so the partitions move immediately. If the current message's
  database work hasn't finished 10 s after the stop signal, it's cancelled and the message is not settled (it will be
  redelivered). The host's shutdown timeout is 30 s.
- **Verified:** `Application is shutting down…` → `Shutting down: the current message is finished, committing
  offsets and leaving the group` → `Nothing new to commit on shutdown` → `Revoked -[2], keeps []` →
  `Left the group. Processed 24, redelivered 0, alerts 1, dead-lettered 0`, in under a second.

### Session timeout after a hard kill (~45 s)
- **What happens:** a killed process can't leave the group. The broker only notices when heartbeats stop for the
  session timeout (45 s by default, for both protocols). Until then the dead member still owns its partitions and
  nobody consumes them.
- **Verified:** monitor killed with `Stop-Process -Force` at 20:51:25.6, restarted at 20:51:34.5. The new monitor
  sat with no partitions until `Assigned +[0,1,2]` at 20:52:09.8, 44 s after the kill, then skipped 16
  redelivered messages and worked through the backlog.
- A graceful stop (Ctrl+C) leaves the group at once, which is why it hands over in about a second. Static
  membership doesn't shorten the timeout, but a restarted member with the same instance id takes its partitions
  straight back.

### Logging
- **Per-message scope:** `Partition`, `Offset`, `AccountId`, `TransactionId` are structured properties on every log
  event while a message is handled; since M3 the `TraceId` and `SpanId` come from the processing `Activity`, which
  continues the producer's trace. The console template renders them as a suffix, e.g.
  `[p1@27 ****DB2D tx 01a239fb-… trace a4d6dfb0…]`, via `{MessageContext:l}` (account ids masked since M3). A message
  that doesn't parse shows what's known (position and key).
- Every 10 s: `Processed, redelivered, alerts, dead-lettered, paused`. In Development, `TxnWatch` logs at Debug, so
  each message also gets a `Processed: N alerts` line (event `TransactionProcessed`, 3300, logged before the
  message's `AlertRaised` lines since M3).
- **EF Core's command, connection, query and update logs and Polly's telemetry are set to Fatal.** During an outage
  they printed an Error with a full stack trace for every failed attempt. The monitor's own lines (`Database
  retry`, `OUTAGE`) say the same in one line each. To see EF's SQL while debugging, lower
  `Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command` to `Information`.
- Npgsql's error **DETAIL is redacted** by default ("Include Error Detail" is off), and it stays off: the detail
  can contain column values, i.e. customer data, which would end up in logs and DLQ headers.
- **One event, one line:** Npgsql puts that DETAIL after a blank line inside `PostgresException.Message`, which split
  the overflow demo's `Processing failed` and `Dead-lettered` lines over three console lines. Log text now joins
  lines with a space (`ExceptionText.OneLine`); the DLQ's `x-dlq-error-message` header keeps the message as it was.
  Found in the live demo run; matters for any line-based log shipper, which would split the event (M3 sends JSON
  over HEC, where an event can't be split, but a forwarder reading a file could).

---

## Monitor: processing and failures

### Idempotent writes: the transaction row is the inbox
- **What:** one PostgreSQL transaction per message:
  1. `INSERT INTO transactions … ON CONFLICT (transaction_id) DO NOTHING`, through `Database.ExecuteSqlAsync` with an
     interpolated string (EF turns every `{value}` into a parameter; nothing is concatenated).
  2. **1 row inserted** → first delivery: load the account's history for the engine's look-back
     (`[occurredAt − 24 h, occurredAt]`, other transaction ids only, no tracking), evaluate, add the alerts with
     normal EF `AddRange` + `SaveChanges`, `COMMIT`.
  3. **0 rows** → this transaction was committed before, together with its alerts. Compare the stored business
     fields with the message: equal → `AlreadyProcessed` (counted as "redelivered", offset stored); different → the
     TransactionId was reused with different content → DLQ as `ValidationFailed`, and the stored row is kept.
- **Why the transaction table and not a separate inbox table** (MassTransit keys its inbox by MessageId): the
  TransactionId is the business identity and already the primary key. One row per message instead of two.
- **Two monitors on the same message** (a zombie still finishing after its partition moved): the second `INSERT`
  waits on the primary key until the first transaction commits, then sees the conflict. The database serializes
  them; no distributed lock.
- `UNIQUE (transaction_id, rule_id)` on alerts is the safety net behind the gate.
- **A lost COMMIT acknowledgement:** if the connection drops after PostgreSQL committed but before the client heard
  it, Polly retries the unit of work, the INSERT finds the row, and the message counts as `AlreadyProcessed`. The
  database is right; only that message's `ALERT` log line and the alert counter are missed. Cosmetic, and the
  report counts from the database, not from the logs.
- **Inbox vs outbox:** an outbox solves the *producing* side (a DB write and a publish that must both happen). The
  monitor's problem is the *consuming* side: the same message arriving twice. That's an inbox.

### Replay is not re-evaluation
- **What:** resetting `aml-monitor`'s offsets to earliest re-reads the topic, but every transaction is already in the
  inbox, so each one is skipped. Alerts are not recomputed.
- **Consequence:** after fixing a rule, a Kafka replay changes nothing. You need a **backfill job** over PostgreSQL
  that re-runs the engine on stored transactions and inserts the missing alerts (the UNIQUE index makes that
  idempotent). Not built.
- **Verified:** group reset to earliest → `Processed 0, redelivered 42`, 0 new rows, alerts unchanged.

### Failure classification
Every failure is one of three things: transient (retry soon), the environment (wait, never DLQ), or the message
(retry a little, then DLQ).

| Failure | Example | Becomes | What happens |
|---|---|---|---|
| Empty body | a tombstone | `DeserializationFailed` | DLQ at once |
| `schemaVersion` ≠ 1 | `broken-schema-version` | `UnsupportedSchemaVersion` | DLQ at once |
| Not JSON, or the wrong shape | `broken-json` | `DeserializationFailed` | DLQ at once |
| Domain refuses it, or key ≠ `accountId`, or no key, or more than 2 decimals | `broken-amount` | `ValidationFailed` | DLQ at once |
| TransactionId reused with different content | — | `ValidationFailed` | DLQ at once; stored row kept |
| Transient database error | connection refused, timeout, SQLSTATE 08xxx, 53xxx, 57Pxx, 40001, 40P01, 55P03 (lock timeout), 57014 (statement timeout), `NpgsqlException.IsTransient` | **Outage** after Polly's 3 retries | pause everything, hold the message, retry on backoff |
| Broken environment | 28xxx (login), 3D000 (no database), 42xxx (missing table or column), 25006 (read-only: connected to a standby), any client-side `NpgsqlException` | **Outage** | the same |
| The database refuses this message's data | 22003 numeric overflow (`broken-overflow`), other 22xxx/23xxx | message failure | 3 attempts, then DLQ `ProcessingFailed` |
| Any other exception | a bug | message failure | 3 attempts, then DLQ `ProcessingFailed` |
| The DLQ write isn't acknowledged | broker down | **Outage** | pause and retry later; never skip a message that isn't safely somewhere |

- **Why environment errors never go to the DLQ:** every message would fail the same way, so dead-lettering would
  move the whole stream to the DLQ in seconds. A missing table is a deployment problem, not a bad message.
- **Why a bug goes to the DLQ after 3 attempts:** one message must not stop a partition (and every account on it).
  The DLQ keeps the original bytes and the exception, which is the evidence needed to fix the bug and replay.
- `FailureClassifier` is one function, used by both the Polly retry (what is transient) and the outage decision,
  so the two can't disagree.
- **Server-side timeouts are transient** (added after review): 57014 is what `statement_timeout` raises, and 55P03
  what `lock_timeout` raises. They mean a slow or locked database, the same as a client-side `TimeoutException`,
  which was already transient. As message failures they would have dead-lettered good transactions during a slow
  spell. A cancellation the monitor asks for itself (Ctrl+C after the grace period) arrives as an
  `OperationCanceledException` and is never classified.
- **25006 is the environment:** after a failover, a connection that lands on a standby gets "cannot execute INSERT
  in a read-only transaction" for every message. Not transient (a standby doesn't become the primary in 200 ms), so
  it goes straight to outage mode, which retries on the backoff.
- **Simplification:** the default is "message failure". A SQLSTATE nobody listed that is really about the
  environment would dead-letter up to every message that fails with it, 3 attempts each, until someone adds it. The
  DLQ keeps them for replay, but there's no replay tool yet. A stricter production default is the other way round
  (unknown database error → outage, page someone), at the cost of one truly bad message pausing the whole monitor
  until someone looks.

### Polly retry inside an attempt, not EF's `EnableRetryOnFailure`
- **What:** a `Polly.Extensions` 8.9.1 resilience pipeline, `monitor-database`: 3 retries after the first try,
  exponential from 0.5 s with jitter (about 0.5, 1, 2 s), only for transient errors and never for cancellation.
  Each retry logs `Database retry`. It wraps the whole unit of work, with a fresh `DbContext` per try.
- **Why not `EnableRetryOnFailure`:** with a transaction the code opens itself, EF's retrying strategy throws unless
  the work is wrapped in `strategy.ExecuteAsync`, which is the same wrapping Polly does, but with EF's own idea of
  "transient" and no log line per retry. With Polly, one `FailureClassifier` decides for both the retry and the
  outage.
- **Why not `Microsoft.Extensions.Resilience`:** it adds HTTP-oriented enrichment and pins an older Polly (8.4.2).
  A database pipeline needs neither.

### Attempt counts live in memory (simplification)
- **What:** "3 attempts" is counted by the consume loop for the current delivery.
- **The gap:** a message that crashes the *process* (stack overflow, out of memory, a native crash) loses its count
  at every restart, so it is retried forever and takes the monitor down each time: a poison pill.
- **Production:** persist attempt counts (a table keyed by topic/partition/offset, incremented before processing),
  or move failing messages to a retry topic with its own consumer. Not built.

### The DLQ record
- **What:** the original key, value and headers, byte for byte (original headers first, in order), plus 9 headers:
  `x-dlq-error-type` (the reason), `x-dlq-error-message` (truncated to 1,000 characters), `x-dlq-exception-type`,
  `x-dlq-original-topic`, `x-dlq-original-partition`, `x-dlq-original-offset`, `x-dlq-attempts`, `x-dlq-failed-at`
  (UTC, ISO 8601) and `x-dlq-consumer-group`.
- **Why the original bytes:** a fixed monitor must be able to replay exactly what was sent. A re-serialized copy
  could hide the bug.
- **Record timestamp:** set when the message failed, not copied from the original. The DLQ's 14-day retention then
  counts from the failure, which is when someone starts looking.
- **The DLQ write is awaited:** the offset is stored only after the broker acknowledges it. The DLQ producer uses the
  shared settings (acks=all, idempotence) but `message.timeout.ms` = 30 s, not 5 minutes: a DLQ that can't be
  reached becomes an outage (pause, retry) instead of blocking the consume thread for 5 minutes.
- **The DLQ is at-least-once too:** a crash after the DLQ acknowledged a record but before the offset was committed
  dead-letters the message again on restart. And every group that reads `transactions` dead-letters on its own:
  the 2-monitor Classic demo ran under a second group, `aml-monitor-classic`, and added 6 more records for the same
  6 messages. `x-dlq-consumer-group` says which group wrote each one, and the report counts distinct original
  positions.
- **Simplification:** no DLQ replay tool. Re-publishing a fixed message is manual (Kafka UI can produce). Not built.

### `numeric(18,2)` and the overflow demo
- **What:** amounts are `numeric(18,2)`: up to 9,999,999,999,999,999.99. The wire `decimal` and the Domain allow
  more.
- **Why keep the gap:** it gives the "unexpected exception" path a real trigger. `broken-overflow` passes parsing and
  the Domain, then PostgreSQL rejects it (22003): 3 attempts, then `ProcessingFailed`. Verified: `Processing failed
  (attempt 1 of 3): PostgresException: 22003: numeric field overflow … Retrying`, then `Dead-lettered as
  ProcessingFailed after 3 attempt(s)`.
- **Production:** once the business limit is known, put it in the Domain, so the message fails validation at once
  (`ValidationFailed`) instead of after three database round trips.

### Amounts with more than 2 decimals are rejected, not rounded
- **What:** `MessageParser` refuses an amount with more than 2 decimal places, by value, as `ValidationFailed`
  (DLQ at once). `9999.990` is accepted (it is 9999.99); `9999.995` is not. Added after review (sub-agent C).
- **The bug it fixes:** nothing limited the scale before. The rules would evaluate 9999.995 (no large-cash alert),
  while `numeric(18,2)` silently stored 10000.00, so later history queries saw a different amount from the one the
  rules judged. And a redelivery of that message compared the stored 10000.00 with the incoming 9999.995, called it
  "TransactionId reused with different content", and dead-lettered a message that had been processed correctly.
- **Why reject rather than round:** rounding changes money, and which way (half-even or half away from zero) is a
  business decision, not the monitor's. A payment system that sends fractions of a cent has a bug worth seeing in
  the DLQ. The generator always sends scale 2, so the demos never hit this.
- The check uses the same constants as the column (`PostgresPrecision.AmountScale`, used by the EF model), so the
  two can't drift.
- **Simplification:** 2 decimals is right for CAD, the only currency here. Per-currency minor units (JPY 0,
  BHD 3) belong with currency support.

### Timestamps at microsecond precision
- **What:** before processing, `occurredAt` is truncated to whole microseconds.
- **Why:** .NET timestamps have 100 ns ticks; PostgreSQL's `timestamptz` keeps microseconds. Without the
  truncation, a redelivered message would differ from its stored row in the last digit and be refused as "reused
  with different content", and the in-memory windows could disagree with the stored values by less than a
  microsecond.

---

## Monitor: persistence

### M4: the model moved to `TxnWatch.Persistence` (variation 3a)
- **What:** the DbContext (renamed `TxnWatchDbContext`), the row classes, the snake_case convention,
  `PostgresPrecision`, the connection-string options and validator, the design-time factory and the migrations moved
  from the Monitor into a class library that the Monitor and the API both reference. Each app registers its own
  context lifetime: the Monitor a factory (one context per unit of work), the API `AddDbContext` (one per request,
  no tracking).
- **The Monitor still owns the schema:** only its `DatabaseInitializer` applies migrations. The API never does; its
  ready check reports pending migrations instead.
- **Why:** one table mapped once. Rejected: the API referencing the Monitor (it would pull in Kafka, Polly, hosted
  services and the Monitor's appsettings.json), or an API-owned read model (the same table mapped twice).
- Migration ids didn't change, so existing databases noticed nothing (gate G1: no pending model changes, the same two
  ids, the Monitor started on the dev database and applied nothing).
- New migrations: `dotnet ef migrations add <Name> --project src/TxnWatch.Persistence --startup-project src/TxnWatch.Monitor`.

### M4: migration `AddAlertReview`
- `closed_by` (never written: nothing closed alerts before M4) renamed to `closed_by_name varchar(200)`; new
  `closed_by_oid uuid`, `outcome varchar(32)` (`FalsePositive`/`Escalated`, by name) and `close_reason varchar(1000)`;
  the check constraint `ck_alerts_review_fields`; an index on `(status, created_at)` for the reviewer queue. EF
  generated a drop and an add for the rename; it was hand-edited into `RenameColumn` + `AlterColumn`.
- Gate G12: before it ran, no alert on the dev database was closed or had `closed_at`/`closed_by` set, so the
  constraint could be added. The Monitor applied it in Development ("3 migrations applied").
- See [Closing an alert](#closing-an-alert-who-when-and-exactly-once) for what the columns mean.

### EF Core 10 with Npgsql, one `DbContext` per unit of work
- **What:** `IDbContextFactory<TxnWatchDbContext>` (named `MonitorDbContext` until M4); each processing attempt
  creates and disposes its own context.
- **Why:** a retry must start clean, without entities tracked by the failed try. A context per message is cheap.
- **Tables:**
  - `transactions`: `transaction_id` uuid primary key, `account_id`, `occurred_at` timestamptz, `amount`
    `numeric(18,2)`, `currency`, `type`, `channel`, `counterparty_country`, `demo_scenario` (report only),
    `source_partition`, `source_offset` (traceability back to the Kafka record), `processed_at`. Index
    `(account_id, occurred_at)` for the history query.
  - `alerts`: `id` uuid (v7) primary key, `transaction_id` (foreign key, delete restricted), `account_id`, `rule_id`,
    `reason`, `related_transaction_ids` uuid[], `status` (default `Open`), `created_at`, `trace_id` (M3), and the
    review columns (M4, above). `UNIQUE (transaction_id, rule_id)`; index on `account_id`.
- **snake_case names** come from a small model-building convention, not an extra package; a test checks every
  table, column, key and index name. **Enums are stored as names**, for the same reason as on the wire: an integer
  means nothing to someone reading the table, and reordering a C# enum would silently change what stored rows mean.
- **`IDesignTimeDbContextFactory`**: `dotnet ef` builds the context directly instead of running `Program`, which
  would start a Kafka consumer just to add a migration.
- Migrations `InitialCreate` (M2), `AddTraceIds` (M3), `AddAlertReview` (M4). A test fails if the model has changes
  no migration covers.

### Migrations at startup in Development only; bundles elsewhere
- **What:** `DatabaseInitializer`, a hosted service registered before the consumer (hosted services start in order).
  - **Development:** `MigrateAsync` (creates the database if needed, applies what's pending). It waits while
    PostgreSQL is still starting (transient errors, backoff 1 s → 30 s) and stops with exit code 2 on anything
    else (wrong password, no such database), because retrying can't fix configuration.
  - **Any other environment:** never changes the schema. Pending migrations stop the monitor with "apply the
    migration bundle (`dotnet ef migrations bundle`) first".
  - The `report` command never migrates.
- **Why:** in production the app's identity shouldn't have DDL rights, and N replicas shouldn't race to change the
  schema at startup. A pipeline builds a migration bundle (a self-contained executable), someone reviews it, and it
  runs once.
- **Migration lock:** EF Core 9 and later take a database lock around `Migrate`, so two monitors started at the same
  moment don't both apply a migration. Not exercised: the demo starts monitors seconds apart.

### Connection string
- **What:** `ConnectionStrings:TxnWatch`, validated at startup: required and parseable. The error names the bad
  keyword and never echoes the string, which may hold a password. The development value is in
  `appsettings.Development.json`; the base `appsettings.json` has none (a test checks). Any environment can set
  `ConnectionStrings__TxnWatch`.
- `Timeout=5` (connect) and `Command Timeout=15` keep a hung database from holding a message for the default 30 s.
- See [the dev password simplification](#port-5435-on-this-machine-credentials-from-env).

---

## Monitor: report

### `report`: sent from Kafka, stored and detected from PostgreSQL
- **What:** `dotnet run --project src/TxnWatch.Monitor -- report`. One pass, printed, with exit code 0 (all checks
  pass), 4 (a check failed) or 2 (Kafka or PostgreSQL can't be read). It never migrates, never commits and never
  joins `aml-monitor`.
- **Where "sent" comes from:** a throwaway consumer (manual partition assignment, a random group id it never joins,
  no commits) reads `transactions` and `transactions.dlq` from the low to the high watermark. A count of "sent" from
  the database couldn't see a message the monitor skipped, which is exactly the bug the crash test hunts.
- **It prints:** alerts per rule; per scenario: messages sent and stored, trigger batches sent and detected, alerts,
  unexpected alerts; DLQ records per reason and per broken-message demo; lag per partition.
  - Deviation from the plan: it prints **messages stored** per scenario where the plan said "batches processed".
    A batch is many messages on one account, and "stored" is what check 4 reconciles; batches appear as "trigger
    batches detected".
- **A partition the group never committed on shows `none`**, and its lag counts from the low watermark. Fixed after
  review (sub-agent C): the admin API's "no offset" had been read as offset 0, so the printer never said `none`,
  the lag counted from 0 even after retention had deleted the early offsets, and check 4's "the group has no
  committed offsets yet" could never fire (with a never-run monitor it passed vacuously over 0 messages).
- **The five checks:**
  1. No duplicate alerts: (TransactionId, RuleId) pairs with more than one alert = 0. The UNIQUE index guarantees
     it; the query is the evidence.
  2. Every trigger batch detected exactly once, by its own rule.
  3. No alerts on near-miss or normal traffic.
  4. **Committed offsets never ran ahead of the writes:** every message below `aml-monitor`'s committed offset is in
     PostgreSQL (by position or by TransactionId) or in the DLQ. This is the at-least-once invariant itself.
  5. Broken messages are in the DLQ with their expected reason.
- **Order of reading matters:** committed offsets first, then the topics, then the database. Every message below an
  offset committed *before* the database read was written before that read too. Read the other way round, a commit
  landing between the two reads could make a correctly processed message look missing.
- **DLQ duplicates are expected** (see [the DLQ record](#the-dlq-record)): records are counted, and checks use
  distinct original positions.
- With lag > 0 the report says the monitor is still catching up, so a not-yet-processed message isn't mistaken for a
  missing one.
- The math is a pure function (inputs → rows and checks), unit-tested with hand-made inputs, including each failure
  the crash test is designed to catch.
- **Simplification:** it reads whole topics into memory. Fine for thousands of messages, not for millions.

## Splunk for a Seq user

Seq is the log server most .NET teams meet first. Splunk does the same job at bank scale, with different words.

| Splunk | Seq | What it means for TxnWatch |
|---|---|---|
| **HEC** (HTTP Event Collector): an HTTPS endpoint (8088) that takes JSON events, authenticated by a token in an `Authorization: Splunk <token>` header | Seq's ingestion API (`/api/events/raw`) with an API key | Both apps post batches of JSON events to `https://127.0.0.1:8088/services/collector/event` through `Serilog.Sinks.Splunk` |
| **HEC token limited to an index** (`indexes = txnwatch`) | An API key with only the Ingest permission | The token can write to `txnwatch` and nothing else: an event naming `main` is refused (HTTP 400, HEC code 7). It can't search at all |
| **Universal Forwarder**: an agent that tails log files and ships them | Seq Forwarder | Not used: the apps send directly. See [HEC vs forwarder vs collector](#hec-vs-universal-forwarder-vs-the-opentelemetry-collector) |
| **OpenTelemetry Collector** with the `splunk_hec` exporter | Seq's OTLP ingestion | The production path (not built) |
| **Index**: a named store with its own retention and size limit | One store, with retention policies over it | `txnwatch` (14 days, 1 GB). Splunk's own logs go to `_internal`, `_audit` etc. |
| **host / source / sourcetype**: default fields on every event; the sourcetype names the parsing rules | Properties on the event; Seq has no parsing step (it receives structured CLEF) | `source` = the program (`txnwatch-generator`, `txnwatch-monitor`); `sourcetype` = `txnwatch:log`, whose rules say "this is JSON" |
| **Search-time extraction** (`KV_MODE = json`) vs **indexed fields** | Every property is structured and indexed, always | Every JSON key is a field at search time; only `service` and `environment` are stored at index time, for fast `service=…` and `tstats` |
| **SPL**: a pipeline of commands, `search … \| stats … \| sort …` | Seq's filter expressions and SQL-like queries | See the [cheat sheet](#splunk-cheat-sheet) |
| **Saved search / alert**: a search with a name, optionally on a schedule with a trigger condition | Signals and alerts | "follow a trace", the masking check, and the DLQ alert (every minute) |
| **Dashboard** (Dashboard Studio: JSON definition) | Seq dashboards | One overview with a TraceId box |
| **Licensing by daily ingest volume** (GB/day) | Licensing per user/seat | Every byte logged costs money. This shapes the event schema ([why no template](#the-event-schema-hec-envelope-eventname-no-template)) and the log levels ([volume](#log-volume-and-the-licence-debug-vs-information-measured)) |
| **Indexer acknowledgement** (HEC `useACK`): a second call confirms an event was written to disk | Nothing comparable | Off. [Why](#no-hec-indexer-acknowledgement) |

---

## Splunk in Docker

### Image `splunk/splunk:10.6.2`, compose profile `splunk`
- **What:** three services under `profiles: [splunk]`, the kafka-init pattern: `splunk-certs` (one-shot: the dev CA) →
  `splunk` → `splunk-init` (one-shot: the HEC token). All three use the same image (`x-splunk-image` anchor), so
  there's one download. `docker compose --profile splunk up -d` starts them; plain `docker compose up -d` is still
  the fast Kafka + PostgreSQL stack. `COMPOSE_PROFILES=splunk` in a personal `.env` makes Splunk the default on one
  machine.
- **Usage data sharing off:** `default.yml` writes a `telemetry.conf` into `system/local` (which outranks the
  instrumentation app's defaults) with every `send*` and `precheckSend*` setting false and no opt-in pop-up.
  Verified with `btool telemetry list general --debug`: all eight values come from
  `/opt/splunk/etc/system/local/telemetry.conf` and are `False`.
- **Simplification:** one all-in-one instance (indexer, search head and HEC in one container) and only the `admin`
  user. Production: an indexer cluster with HEC behind a load balancer, separate search heads, and roles for people
  (through SSO) and for every token.
- **Why a profile (variation b):** the image is large (2.16 GB compressed, **7.82 GB unpacked**; S: went from
  29.5 to 18.78 GB free after the pull), needs about 1.5 GB of RAM, and takes minutes to start. The integration tests
  and a quick M1/M2 demo don't need it.
- `10.6.2` was the `latest` digest on 2026-11-19. Pinned like every other image.
- **Licence acceptance is the user's act:** `SPLUNK_START_ARGS=--accept-license` and
  `SPLUNK_GENERAL_TERMS=--accept-sgt-current-at-splunk-com` (required from 10.x) are in `.env.example` but **commented
  out**, with links to the terms. Nobody accepts Splunk's terms by copying a file. Unset, the image refuses to start.
- **Deviation (gate G5): `${VAR:-}`, not `${VAR:?}`.** Compose interpolates `${VAR:?message}` for *every* service,
  including those in an inactive profile, so plain `docker compose up -d` failed on a machine without the Splunk
  variables. The Splunk variables use `${VAR:-}` instead, and the scripts check their own (`: "${X:?…}"`), so a
  missing value still fails loudly, in the container that needs it.

### Start-up time: `start_period: 15m`
- **Measured:** the first start on new volumes took **10.5 minutes** to healthy (ansible total 10:14: "Start Splunk
  via CLI" 353 s, "Update /opt/splunk/etc" 105 s, "Hash the password" 56 s). A restart on existing volumes: about
  3 minutes (ansible 2:53, "Start Splunk via CLI" 82 s). After a Windows reboot, about 1 minute; after
  `docker compose stop/start`, about 2 minutes.
- **Why 15m:** the plan's 5 minutes was too short for a first start, and a failed health check before
  `start_period` ends doesn't count. The healthcheck is the image's own `checkstate.sh` (splunkd answers on 8089);
  `start_interval: 5s` reports healthy within 5 s once it's ready. `splunk-init` waits for `service_healthy`.

### Stopping Splunk: `stop_grace_period: 2m`
- **The problem:** compose gives a container 10 s after SIGTERM, then SIGKILLs it. splunkd needs longer to shut
  down: `docker compose stop splunk` ended in **exit 137** (OOMKilled false) every time it was checked (before step
  11, and in trials 1 and 2 of the [slowdown investigation](#logging-must-never-slow-the-monitor-the-run-a-slowdown-investigated)).
- **Why it matters:** a killed splunkd's next start is "dirty" (`Indexer was started dirty` in `splunkd.log`): it
  checks and repairs its hot buckets, and that repair can saturate the disk the whole Docker VM shares. That is what
  slowed the monitor in run A.
- **Fix (commit 9):** `stop_grace_period: 2m` on `splunk` (the container's `StopTimeout` is then 120).
- **Measured clean stop:** SIGTERM reaches the image's entrypoint, which runs `splunk stop`. splunkd waited 5 s
  before it began (`SHUTDOWN_SIGNALED`, then `ShutdownLevel_Begin`), logged `Shutdown complete in 6.191 seconds`
  12.2 s after the signal, and the container exited **14.1 s** after it (exit 143: the entrypoint's own exit after
  the trap, not a kill); `docker compose stop` returned after 15.4 s. The next start was clean: no `started dirty`.
  A second stop, with nothing else running, took 18.1 s (`Shutdown complete in 10.17 seconds`; compose returned
  after 19.5 s), again exit 143 and a clean start. So 10 s always fell short.
- **Don't let compose recreate a running Splunk.** A `docker compose up -d` that recreated `splunk` (after this
  very change to its service) sent SIGTERM and then SIGKILL **1.0 s later** (`docker events`: `kill` signal 15 at
  04:30:26.128, signal 9 at 04:30:27.143, exit 137; Docker Compose v5.1.4), ignoring both the 10 s default and the
  new grace period. That start was dirty and stalled the monitor for 52 s. So: `docker compose stop splunk` first,
  then `up -d` (or `up -d --timeout 120`; not tried).
- Kafka and PostgreSQL stop within the default 10 s, so they keep it.

### Memory: 2 GB limit
- **Measured:** 1.45 GiB at first start; 1.38–1.55 GiB with both apps logging (1.38 GiB on 2026-12-06 with the
  stream running); 1.38–1.68 GiB for the throwaway Free instance. Never OOMKilled (`docker inspect`), so the plan's
  fallback (3 GB) wasn't needed.
- With everything running (Kafka, Kafka UI, PostgreSQL, Splunk) the containers use about 2.37 GiB of the Docker
  VM's 7.47 GiB. The two apps on the host add 131 MB (monitor) and 68 MB (generator) working set.

### Disk: a cap on every index, because `minFreeSpace` can't see S:
- **What:** `indexes.conf` in the app: `txnwatch` keeps 14 days (`frozenTimePeriodInSecs = 1209600`, the same as the
  `transactions.dlq` topic, so every dead letter's logs exist while it can be replayed) and at most 1 GB
  (`maxTotalDataSizeMB = 1024`). `maxHotSpanSecs = 86400`: a bucket spans at most a day, so retention deletes whole
  days, the idea of Kafka's `segment.ms`. Splunk's own `_internal`, `_introspection`, `_metrics` and `_audit`: 7 days
  and 256–512 MB each.
- **Why explicit caps:** Splunk's own safety net, `minFreeSpace` (5 GB), measures the free space of the disk *it*
  sees. In Docker Desktop that's the WSL2 virtual disk, which reports far more space than S: has left. It would
  never trigger before S: filled up.
- **Fixed in commit 9: a cap smaller than one bucket isn't a cap.** The size cap deletes only warm and cold buckets;
  a hot bucket rolls when it reaches `maxDataSize`. Splunk's defaults for its own indexes are 1,000 MB
  (`_internal`), 1,024 MB (`_introspection`) and 750 MB (`auto`, `_metrics` and `_audit`), all bigger than our
  256–512 MB caps, so one hot bucket could have outgrown its index's cap, and splunkd said so at every start: 500
  times `Max bucket size is larger than the index size limit` in `splunkd.log` (seen while reading it for the
  slowdown investigation). Now `maxDataSize` is a quarter of the cap at most: 128 MB for `_internal`, 64 MB for the
  others. `txnwatch` keeps `auto` (750 MB under a 1,024 MB cap) and rolls daily anyway (`maxHotSpanSecs`).
  Verified after a restart: `btool` shows the new values, and the warning no longer appears (0 since that start).
- **Measured:** `txnwatch` 2 MB for 7,591 events; `_internal` 28 MB (319,994 events); `_introspection` 22 MB.
  Splunk logs far more about itself than TxnWatch logs. Volumes: `txnwatch_splunk-etc` 2.03 GB (mostly the image's
  own `/opt/splunk/etc`, copied into the volume at first start) and `txnwatch_splunk-var` 1.46 GB.
- **Docker's virtual disk only grows.** S: lost about 4 GiB during the Free-licence test (11 → 6.8 GiB free) and
  didn't get it back when the throwaway container and volume were removed: `docker_data.vhdx` (27.47 GB) doesn't
  shrink by itself. Compacting it stops every container on the machine, so it's left to the owner (README,
  troubleshooting).

### TLS: a private dev CA, verified (variation d)
- **What:** `splunk-certs` runs `docker/splunk/make-dev-certs.sh` once: a local CA (RSA 2048, "TxnWatch local dev CA
  (not for production)") and one server certificate with SAN `IP:127.0.0.1`, `DNS:localhost`, `DNS:splunk`, valid
  for a year, in the git-ignored `docker/splunk/certs/`. HEC (8088) and splunkd's REST port (8089) both serve it.
  The apps trust that CA and nothing else: `SocketsHttpHandler.SslOptions.CertificateChainPolicy` =
  `X509ChainPolicy { TrustMode = CustomRootTrust, CustomTrustStore = { ca } }`. The hostname is checked; nothing is
  turned off. Without `Splunk:TrustedCaFile` the normal OS trust store applies, which is the production path (the
  bank's PKI). There is no code path that disables certificate validation.
- **Why:** the CA is never added to the Windows store, so a leaked dev CA key can fool only TxnWatch, not the
  browser or anything else on the machine.
  - Rejected (a), Splunk's default certificate: its CA ships in every Splunk install (anyone can mint a "valid"
    one), and its name doesn't match 127.0.0.1.
  - Rejected (b), skipping validation in Development: a "disable validation" switch in a bank repo is a finding
    waiting to happen, and it gets copied into production code.
  - Rejected (c), plain HTTP: the token would travel in clear text, and there'd be no TLS to show.
- **Deviation (gate G4): Splunk's OpenSSL, called directly.** `splunk cmd openssl` fails in the one-shot container
  (it needs `/opt/splunk/etc/splunk-launch.conf`, which only exists after Splunk's first start). The script runs
  `/opt/splunk/bin/openssl` with `LD_LIBRARY_PATH=/opt/splunk/lib` and a minimal `OPENSSL_CONF`.
- **Certificates outside `/opt/splunk`:** mounted read-only at `/opt/txnwatch-certs` (see G2 below for why not under
  `/opt/splunk`).
- **Fixed in commit 9: the CA's private key stays out of Splunk.** The script used to write the CA's key next to the
  certificates, and `splunk` and `splunk-init` mount that whole folder, so code running inside Splunk could have
  issued certificates TxnWatch trusts (agent C's review). Now the key lives in `docker/splunk/ca-key/` (git-ignored),
  which only the one-shot `splunk-certs` mounts. At its next run the script moved the existing key there, so the CA,
  and the apps' trust in it, didn't change. Verified: inside the Splunk container `/opt/txnwatch-certs` holds
  `splunk-server.pem` and `txnwatch-dev-ca.pem` only. Splunk still holds its own server key (inside
  `splunk-server.pem`): it needs that to serve TLS.
- **Verified (G3):** from the host, `curl.exe --cacert`: 8088 → 200, 8089 → 401 (no credentials),
  `ssl_verify_result` 0; without the CA, curl exits 60 (untrusted). Inside the network, `splunk-init` verifies TLS
  to `splunk:8089`. The .NET path is covered by the e2e test. `CaChainPolicyTests` builds an in-memory CA and leaf:
  ours builds, an unrelated CA's leaf doesn't.
- **The hostname check, tested (commit 9, agent C's review):** nothing proved that a custom chain policy keeps
  `SslStream`'s name check. `HecTlsAndMaskingTests` serves a certificate from the trusted CA, issued for another
  host (`DNS:splunk.invalid`), on 127.0.0.1: the chain builds, and the request still fails with
  `AuthenticationException` "RemoteCertificateNameMismatch"; the control, the same CA's certificate for 127.0.0.1,
  gets 200. So `CustomRootTrust` replaces the trust anchor and nothing else.
- **Simplification:** the dev private keys are unencrypted on disk (git-ignored), and nothing checks revocation (the
  dev CA publishes no CRL: `RevocationMode = NoCheck` on the dev-CA path only; the OS-store path keeps the default
  check). The web UI on 8000 is plain HTTP, on loopback only. Expired certificates are kept: `make-dev-certs.sh` prints
  their expiry dates at every run (`docker logs txnwatch-splunk-certs`) but doesn't renew them; the README's
  troubleshooting says how to make new ones.

### The HEC token: least privilege, provisioned by `splunk-init`
- **What:** `docker/splunk/splunk-init.sh` (bash + curl, after Splunk is healthy) talks to `https://splunk:8089`
  with `--cacert`, never `-k`:
  1. Checks that index `txnwatch` exists (otherwise the app didn't load): exit 1.
  2. Creates or replaces token `txnwatch` in app `splunk_httpinput` with the value of `SPLUNK_HEC_TOKEN`,
     `index=txnwatch`, `indexes=txnwatch`, `useACK=0`, enabled. Idempotent: unchanged → nothing; different → delete
     and recreate.
  3. Reads it back and asserts index, allowed indexes and enabled, like `create-topics.sh` checks partition counts.
  4. Fails if any other enabled HEC token exists.
  The admin password and the token reach curl in its config on stdin (`-K -`), never on its command line, so
  neither shows up in `ps`. The token is never printed.
- **Why not the image's `SPLUNK_HEC_TOKEN`:** splunk-ansible creates that token over REST *without* `index` or
  `indexes`, so it could write into any index. A logging token should be able to do exactly one thing.
- **Verified:** `btool` shows the token limited to `txnwatch`; a raw HEC post with `"index":"main"` gets HTTP 400,
  code 7 ("Incorrect index"), and `main` has 0 events (the e2e test checks both).
- `btool` has to run as the `splunk` user (`docker exec -u splunk`): as root it shows only the defaults.
- splunk-ansible also enables a `splunktcp://9997` input (forwarder traffic). It isn't published.

#### Follow-up 2026-12-08: both values rotated after the M4 pre-push sweep
- **Found:** the pre-push sweep before M4 (real identifiers in tracked files and in the branch's commits, values
  read from user-secrets and `az`, never printed; now [`scripts/Test-NoSecrets.ps1`](#test-nosecretsps1-this-machines-real-values-searched-for-before-a-push)) found the HEC token in `.env.example`. It had been there since M3
  commit `1b28e8d` (2026-12-05), with the admin password beside it, as "development values". Both were on the
  public `main` since M3, and every `.env` copied from `.env.example` held them, this machine's too.
- **What it exposed:** a Splunk bound to 127.0.0.1 with generated data. Small, but a published credential is dead
  whatever it guards, and a token that can write into the index the dashboards and alerts read is a log-injection
  door for anything that can reach the port.
- **Rotated, not added beside:** both values were replaced on this machine on 2026-12-08, by a script that printed
  statuses only:
  1. The current password from `.env` logs in (HTTP 200); nothing changes otherwise.
  2. A new password (64 hex digits, Python `secrets`) and a new token (`uuid4`) go into `.env` first (read back),
     so a failure later can't leave a password that exists nowhere.
  3. splunkd REST `POST /services/authentication/users/admin` with `oldpassword` (TLS verified against the dev CA):
     200, then the old password 401 and the new one 200. `SPLUNK_PASSWORD` can't do this: it only seeds the
     password when Splunk's `splunk-etc` volume is created.
  4. `docker compose stop splunk` (clean), then `docker compose --profile splunk up -d splunk-init`: compose
     recreated `splunk-certs`, `splunk` and `splunk-init` with the new `.env`. `splunk-init` found token `txnwatch`
     with another value, **deleted** it and created it with the new one (its step 2), and its check found no other
     enabled token.
  5. `Set-SplunkDevSecrets.ps1` copied the new token into user-secrets.
- **Verified (2026-12-08, 11 checks, all passed):** HEC with the old token → 403 "Invalid token" (code 4); with the
  new token → 200 "Success", and the one test event (`service=txnwatch-rotation-check`) is in `txnwatch`. Login with
  the old password → 401, the new one → 200. The token in user-secrets equals the one in `.env` (SHA-256 compared).
  Splunk has exactly one HEC token, `http://txnwatch`, enabled, holding the new value; none holds the old one. The
  three containers' environments hold the new values and not the old ones. Then `docker compose stop splunk` again.
- **History left as is:** the old values stay in `1b28e8d` and in every later commit's history. Rewriting `main`
  (`git filter-repo`) would change every hash since M3 and need a force push to a published branch, and it would
  unpublish nothing: clones, forks and caches keep their copies, and GitHub serves a commit by its hash after it
  leaves every branch. What matters is that the values no longer open anything. This is the usual order for a leak:
  rotate first; a history rewrite is cosmetic.
- **`.env.example` now has empty values:** you make your own (README, "Start it": two GUIDs from .NET's
  cryptographically random `Guid.NewGuid()`). Empty, not "change-me": a guard refuses an empty value, but any text
  would be accepted and become a password published with the repo. The guards:
  - `splunk-certs` checks both before Splunk starts (password at least 8 characters, Splunk's default minimum; token
    a GUID). It runs first (`service_completed_successfully`), so a bad value stops the chain before Splunk creates
    its volume. Needed because the image only logs a warning for an empty `SPLUNK_PASSWORD` and starts anyway.
  - `splunk-init` checks both again, and `Set-SplunkDevSecrets.ps1` the token; each message points to the README.
  - Not `${SPLUNK_PASSWORD:?…}` in compose: compose interpolates every service in the file, those in inactive
    profiles too (tested with Compose v5.1.4), so it would stop plain `docker compose up -d` (Kafka and PostgreSQL)
    for everyone who doesn't use Splunk.
  - `POSTGRES_PASSWORD` keeps its published development value: PostgreSQL holds generated data, on 127.0.0.1, and
    `appsettings.Development.json` uses the same value (M2). Production has no password at all (managed identity, M5).
    The rule: a value is a published development default or a secret, never both
    ([entry](#postgres_password-stays-a-published-default-the-rule-behind-it)).
- **`Set-SplunkDevSecrets.ps1` failed on Windows PowerShell 5.1 with a UTF-8 console** ("Could not parse the JSON
  file"). 5.1 writes a native command's stdin with `[Console]::InputEncoding`, not `$OutputEncoding`, and when the
  console's code page is 65001 (the shell Claude Code runs in, or Windows' "Use Unicode UTF-8" option) that encoding
  starts with a BOM, which `dotnet user-secrets` reads as part of the JSON. The script now sets a BOM-less input
  encoding for that one pipe and restores the console's afterwards. Not covered by a test: it needs a real console
  with code page 65001, and the test runner starts PowerShell without one.
- **To rotate an existing Splunk** (a `.env` copied before 2026-12-08, or any time):
  1. Put new values into `.env` with the README's snippet ("Start it").
  2. Splunk Web (http://127.0.0.1:8000) → log in with the **old** password → Administrator menu → Account settings →
     the new password from `.env`. The running container still has the old one in its environment, and Splunk
     keeps the password in its volume, so this has to happen before step 3.
  3. `docker compose stop splunk`, then `docker compose --profile splunk up -d`: compose recreates the three
     services with the new `.env`, and `splunk-init` replaces the token.
  4. `./scripts/Set-SplunkDevSecrets.ps1`, then restart a running generator, monitor or API: each one reads the token
     at start, and the old one now gets 403.
  Deleting the Splunk volumes would also reset the password, along with every indexed event since M3.
- **Simplification:** still one `admin` user, and its password in a plain git-ignored file on the developer's
  machine. Production: people through SSO with roles, the HEC token in a vault read with a managed identity (M5),
  and rotation on a schedule, not after a sweep.

### The app is config as code (deviation: mounted read-write, gate G2)
- **What:** `docker/splunk/apps/txnwatch/` is the whole Splunk configuration: `app.conf`, `indexes.conf`,
  `props.conf`, `fields.conf`, `savedsearches.conf`, the dashboard, the navigation, and `metadata/default.meta`
  (`export = system`, so the field rules and saved searches work from Search & Reporting too). Bind-mounted at
  `/opt/splunk/etc/apps/txnwatch`. Deleting the Splunk volumes and starting again recreates everything from the
  repo.
- **Layering:** Splunk merges `default/` (the app author's) with `local/` (what the UI writes), local winning, and
  apps by precedence. `splunk btool <conf> list --debug` shows the merged result and which file each line comes
  from: the first tool to reach for when a setting "doesn't work".
- **Deviation (G2): read-write, not read-only.** splunk-ansible's "Update Splunk directory owner" step chowns
  everything under `/opt/splunk/etc` at every start, and retries for minutes on a read-only mount (`Read-only file
  system`): the container was still unhealthy after 7 minutes. So the app is mounted read-write. What Splunk or the
  UI could write back (`local/`, `metadata/local.meta`) is git-ignored, so a UI edit can't sneak into the repo.
  Agent A checked: Splunk read everything and created no `local/`.

### Licences: trial vs Free, measured
- **What runs here:** the image starts with a 60-day Enterprise **trial** (quota 524,288,000 bytes/day = 500 MB,
  expires 2027-02-04). It doesn't turn into the Free licence by itself; you switch.
- **Measured with a throwaway Free-licence Splunk** (`txnwatch-splunk-free`, `SPLUNK_LICENSE_URI=Free`, its own volume,
  started only while the main Splunk was stopped, then removed with its volumes):
  - **HEC ingests under Free.** Our token, verified TLS: `{"text":"Success","code":0}`, searchable within 3 s, and
    the token was still refused for `main` (400, code 7).
  - **Scheduled searches run; alerts don't fire.** The DLQ search ran every minute (7 runs, all `success`) and even
    applied its 5-minute suppression, but nothing reached Triggered Alerts (`/alerts/fired_alerts` 0,
    `_audit action=alert_fired` 0). Free's feature list has no `Alerting` (the trial's has Alerting,
    ScheduledAlerts and Auth).
  - **No authentication, so no remote REST login.** `splunk-init` (its own container) got HTTP 401 "Remote login
    disabled because you are using a free license"; so did REST from the host. Only connections from inside the
    container to 127.0.0.1 work, with no authentication at all. `allowRemoteLogin = always` would open an
    unauthenticated admin API: not acceptable, even on loopback.
- **So after 2027-02-04:** with Free, log ingestion and the dashboard keep working, but the DLQ alert stops firing,
  the web UI has no login, `splunk-init` fails (it can't log in remotely), and the e2e test can't search. The ways
  forward are a new trial (wipe the `splunk-etc` and `splunk-var` volumes) or a developer licence. No code change
  is planned for Free.
- **Licence warnings:** a day over quota is a warning; under Free, 3 warnings in a rolling 30 days block search.
  Hence the CLAUDE.md rule: never leave the generator stream running with Splunk up ([how much a day of it
  is](#log-volume-and-the-licence-debug-vs-information-measured)).

---

## Splunk: index, searches, dashboard, alert

### `index`, `source`, `sourcetype`, `host`, and two indexed fields
- **What:** every event is sent with `index=txnwatch`, `source` = the program (`txnwatch-generator` /
  `txnwatch-monitor`), `sourcetype=txnwatch:log`, `host` = the machine name, and HEC `fields`
  `{service, environment}`.
- **sourcetype = parsing rules:** `props.conf [txnwatch:log]`: `KV_MODE = json` (every JSON key is a field at search
  time), `SHOULD_LINEMERGE = false` (one HEC event is one log event; a stack trace is inside a JSON string), and
  `TRUNCATE = 20000` (Splunk's default 10,000 bytes could cut a long exception, and a cut JSON object doesn't parse).
- **Search-time vs index-time:** search-time extraction means a new log property is searchable at once, with no
  reindexing, and costs nothing at ingest. `service` and `environment` are *indexed* fields (`fields.conf`:
  `INDEXED = true`), so `service=txnwatch-monitor` is an exact index lookup and `tstats` can count by them without
  reading any event. Only fields you filter on all the time deserve that.

### Saved searches
- `TxnWatch - follow a trace`: `index=txnwatch TraceId="$trace_id$" | sort 0 _time | table _time service EventName
  Level Message Partition Offset DeadLetterPartition DeadLetterOffset SpanId`, run as
  `| savedsearch "TxnWatch - follow a trace" trace_id=<id>`. The names use an ASCII hyphen, not an en dash, so they
  can be typed.
- `TxnWatch - masking check`: any raw account id (`ACC-123456`, `DEMO-…`, `INJ-…`) anywhere in `_raw`; expected 0.
- `TxnWatch - DLQ: message dead-lettered`: the alert below.
- **SPL drift test:** every `EventName=…` in the app's files must exist as a `[LoggerMessage]` method in
  `GeneratorLog`/`MonitorLog`. A rename in C# that the searches don't follow fails a unit test, not a dashboard
  months later.

### The DLQ alert: an overlapping window and a throttle
- **What:** `index=txnwatch EventName=DeadLettered | stats count … BY service`, every minute (`* * * * *`) over the
  last **6** minutes, triggers when there's a result, `alert.track = 1` (Activity → Triggered Alerts; no email),
  digest mode (one alert per run, not per result), suppressed for 5 minutes after it fires.
- **Why an overlapping window run every minute:** an event can be indexed a little after it happened (batching, a
  slow indexer). A tumbling 1-minute window (`-1m` every minute) misses an event that's indexed after its minute's
  run. With overlapping minutes, the next runs still see it. The cost is that the same dead letter matches several
  runs, and the 5-minute **throttle** turns that into one alert per burst.
- **Fixed in commit 9: window = throttle + one run.** It was 5 and 5 (agent C's review). The suppression runs from
  the moment the alert fired, so after an alert at minute T the runs up to T+4, and at T+5 too if it starts a
  second earlier than T did, are suppressed; the next window that counts may begin at T+1. A dead letter from the
  minute after T, or one indexed late for the minute before it, then never alerts. With 6 minutes the run at T+5
  or T+6 still covers it. The price: a dead letter from the end of one burst can show up again in the next alert.
  For a DLQ, a repeat beats a miss.
- **Verified:** `demo broken` → 4 DeadLettered events → the alert fired once (Triggered Alerts, over REST). After
  the commit-9 change, a REST `saved/searches/_reload` and the search's settings read back `-6m` and `5m`, with no
  `local/` written; it hasn't been fired again with the new window.
- **Simplification:** no alert action (email, PagerDuty, ticket). Production would route it to the on-call rota.

### Dashboard (Dashboard Studio, variation a)
- **What:** `txnwatch_overview` (the app's default view): a global time range and a TraceId box; three KPI singles
  (processed, alerts, dead-lettered); alerts per rule over time; dead letters by reason; warnings and errors per
  program; redeliveries skipped; outage pauses and resumes; and "follow one transaction", which runs the saved
  search with the TraceId from the box. One XML file wrapping a JSON definition, grid layout.
- **Verified:** all 9 panel queries run without errors over REST, and the outage and redelivery panels were
  populated (an 18 s PostgreSQL stop; 16 redeliveries after a hard kill). **Not checked visually in a browser.**
- 120 `Delivered` and 120 `Processed` events from before the M3 event renames are in the index; the dashboard
  counts the new names only.

---

## Logging: Serilog → Splunk HEC

### HEC vs Universal Forwarder vs the OpenTelemetry Collector
- **What:** the apps post their logs straight to HEC with `Serilog.Sinks.Splunk` 5.2.0.
- **The three ways in:**
  - **HEC from the app** (built): no agent, no log files; the app holds its unsent events in memory. Simplest, and
    it shows every moving part.
  - **Universal Forwarder** (Splunk's agent, like Seq Forwarder): the app writes JSON lines to a file, and the
    forwarder tails it, with its own on-disk queue and acknowledged delivery. Robust, but a file per app, rotation,
    and an agent per host.
  - **Splunk Distribution of the OpenTelemetry Collector** with the `splunk_hec` exporter and a persistent (on-disk)
    queue: the production answer for containers. The app speaks OTLP to a local collector (a sidecar or node agent),
    which survives a Splunk outage on disk and sends logs, traces and metrics. **Not built** (M5/M6 territory).
- **Why HEC here:** the point of M3 is to understand the pieces: batching, what's lost when Splunk is down, the
  token, TLS. A forwarder or collector would hide exactly those.

### The sink: Serilog 4's batching, configured in code
- **What:** `EventCollectorSink` has a public constructor (gate G6: `splunkHost, token, uriPath, ITextFormatter,
  HttpMessageHandler`), so `SplunkLogging.TxnWatchSplunk` builds it and wraps it with
  `WriteTo.Sink(sink, new BatchingOptions { … })`, which gives full control, `RetryTimeLimit` included:

  | Setting (`Splunk:`) | Value | Meaning |
  |---|---|---|
  | `QueueLimit` | 10,000 | events held in memory while Splunk is slow or down |
  | `BatchSizeLimit` | 100 | events per HTTP request |
  | `BufferingTimeLimit` | 2 s | a partial batch goes out after this |
  | `RetryTimeLimit` | 10 min | a failing batch is retried with backoff (5 s doubling to 1 min) until this, then dropped |
  | `RequestTimeout` | 10 s | one HEC request, answer included; then it's a failed batch. At most 100 s (commit 9, [below](#a-hung-hec-cant-hold-the-shutdown-splunkrequesttimeout)) |

  The HTTP handler is a `SocketsHttpHandler` with `ConnectTimeout = 5 s` (a stopped Splunk shouldn't hold a batch
  for the OS's connect timeout) and the CA chain policy above, wrapped in a `RequestTimeoutHandler`. Since commit 9
  the batching sink sits in a sub-logger that masks account ids itself ([why](#account-ids-are-masked-before-any-sink-sees-them)).
- **How Serilog 4 batching works** (read from its source): the sink's `Emit` does a `TryWrite` into a bounded channel
  and returns at once; a background task takes batches out and calls the HEC sink. When the channel is full,
  **the newest event is refused, silently** (oldest-first isn't supported). After 10 dropped batches in a row the
  whole queue is dropped. Every failure goes to `SelfLog`. On `Log.CloseAndFlushAsync()` it sends what's queued,
  once; if that fails, those events are gone.
- HEC answers 400/403/405 (bad request, bad token, wrong endpoint) mean the batch can never succeed, so the sink
  drops it at once (SelfLog). Anything else (connection refused, 503) throws, and the batch is retried.

### What is lost when Splunk is down (measured)
Stream at 5 msg/s with the monitor running, `docker compose stop splunk`, wait, `docker compose start splunk`.

- **Run A, 2-minute outage, defaults (RetryTimeLimit 10 min): nothing lost.** 1,591 of 1,591 TransactionProduced and
  1,591 TransactionProcessed reached Splunk; PostgreSQL has 1,591 rows for the window. Index lag
  (`_indextime − _time`): max 220.5 s, average 72.6 s: the backlog arrived when Splunk came back. Both programs kept
  the rate and their consoles kept going. Splunk was healthy about 2 minutes after `start`.
- **Run B, 3-minute outage, `--Splunk:RetryTimeLimit 00:01:00`: the drop path.**
  - **Monitor: 403 of 1,054 events lost (38 %).** All of them were logged in the *first ~80 s* of the outage
    (20:17:08–20:18:30). Events logged later waited in the queue and arrived after Splunk came back. So batches that
    exhaust `RetryTimeLimit` are dropped, and later batches survive. The loss is the start of an outage, not the end.
  - **Generator: 934 of 1,054 lost (89 %).** It was stopped (Ctrl+C) while Splunk was still down, and **shutdown
    doesn't wait for Splunk**: everything still queued at exit was gone. Only the 120 events from before the outage
    arrived.
  - Shutdown with Splunk down took under 7 s: no hang.
  - SelfLog: at most one `[Splunk logging]` line per minute per program, with "(N similar messages suppressed)".
- **What that means:** measured, a 2-minute outage with the defaults lost nothing (run A). By configuration, nothing
  is dropped while each batch is younger than `RetryTimeLimit` (10 minutes) and fewer than 10,000 events are queued,
  as long as the process keeps running; outages between 2 and 10 minutes weren't measured with the defaults (run B
  shows the same mechanism with a 1-minute limit). A longer outage loses its oldest events; a process that stops or
  crashes during an outage loses its whole queue.
- **Simplification:** the buffer is in memory only. Production puts a persistent queue between the app and Splunk
  (the OpenTelemetry Collector's file-backed queue, or a forwarder reading a local file), so a restart or a long
  outage doesn't lose logs. For an AML system the audit trail of record is the database and Kafka, not the logs,
  which is why logs may be lost but must never slow processing (next entry).

### Logging must never slow the monitor: the run A slowdown, investigated
- **The question:** in run A the monitor fell behind while Splunk restarted, by up to **45 s** (created → stored,
  per row; the per-minute counts first suggested about 25 s), while the generator kept its rate. CPU contention from
  Splunk starting, or the Splunk sink slowing the monitor? The rule is that logging must never slow it.
- **Answer: neither. A disk stall.** The monitor's pace is one PostgreSQL commit per message, so a slow commit is a
  slow monitor. Its commits stalled because the disk the whole Docker VM shares (`docker_data.vhdx` on S:, the same
  NVMe drive as C:) was saturated by Splunk repairing its indexes after an unclean stop.
- **How it was measured:** three controlled trials with the same stream (5 msg/s) and the same 2-minute Splunk
  outage, with probes every second: pgbench at 10 commits/s against a scratch database (inside the PostgreSQL
  container and from the host), the VM's `/proc/stat` and `/proc/diskstats`, Windows CPU and disk counters,
  `docker stats`, and an HEC health probe every 2 s. The monitor's lag comes from PostgreSQL itself
  (`processed_at − occurred_at` per row, in 5-second buckets). Run A and an accidental fourth case (a `docker
  compose up -d` that recreated Splunk) had no probes, but Splunk's own `_introspection` index records disk I/O every
  minute.

  | Case | Sinks | Stop | Next start | Splunk CPU at start | Worst PostgreSQL commit | Monitor lag, max |
  |---|---|---|---|---|---|---|
  | Run A (step 7) | on | killed after 10 s (137) | dirty | not probed | not probed; Splunk's IOStats: disk wait 729 ms, 95 % busy | **45 s** |
  | Trial 1 | **off** | killed (137) | dirty | 1,024 % (host 96 %) | 1.9 s | 1.6 s |
  | Trial 2 | on | killed (137), during a build | dirty | 1,040 % | 31 s, during the stop | **30 s**, during the stop |
  | `up -d` recreate | on | killed after **1 s** | dirty | not probed | not probed; IOStats: 1,008 ms, 90 % busy | **52 s** |
  | Trial 3 | on | clean (`stop_grace_period: 2m`) | clean | 841 % (host 90 %) | 1.9 s, unrelated (Splunk at 11 % CPU) | 1.2 s |

- **Not CPU:** at every start, Splunk peaked at 8–10 cores (841–1,040 %, the host at 90–96 %), and the monitor's
  lag in those same 5-second buckets was **0.0 s**.
- **The lag follows commit latency:** in trial 2, commits inside the PostgreSQL container took up to 31 s (iowait
  64 %), and the monitor's lag peaked at 30.3 s in the same bucket; pgbench from the host saw the same. Splunk was
  shutting down then, not starting, and my build was writing to the same disk, which made that one worse.
- **Dirty starts trigger the big ones:** run A's stall began at 03:14:25.6 UTC, the moment splunkd logged `Indexer
  was started dirty`; the recreate's began at 04:31:10, 0.1 s after the same line. In both minutes Splunk's IOStats
  show the Docker data disk at 0.7–1.0 s average wait and 90–95 % busy. A clean start (trial 3) wrote as much
  (19.9 MB/s) at **6 ms** average wait.
- **Not proven:** why only some dirty starts storm. Four others (03:21, 03:40, 04:03, 04:14) stayed at 4–6 ms. The
  two that stormed came after 2 hours of uptime and after a kill 1 s into the shutdown; the hypothesis is that the
  repair grows with how much of the shutdown the kill cut off.
- **Not the sink:** trial 1, with both sinks off, shows the same pattern. A logging call never waits for HEC: 5,000
  calls take milliseconds with an HEC endpoint that hangs or refuses (`SplunkSinkNeverBlocksTests`). HEC itself never hung
  during a restart: the probe got connection resets (curl exit 35: the container up, splunkd not listening) or
  refusals (exit 7: container stopped), always within 2 s.
- **What changed (commit 9):** a 2-minute [`stop_grace_period`](#stopping-splunk-stop_grace_period-2m), so Splunk
  shuts down cleanly and the next start isn't dirty (trial 3); and a [per-request timeout on the
  sink](#a-hung-hec-cant-hold-the-shutdown-splunkrequesttimeout), because testing it for this found a real hang: an
  HEC endpoint that accepts TLS and never answers held the shutdown flush for more than 60 s.
- **Production:** the database doesn't share a disk with a log indexer (a managed PostgreSQL has its own I/O
  budget). The monitor commits once per message, so its throughput is 1 / commit latency; committing a batch per
  poll would make it far less sensitive (not built). The generator's acks slowed too in run A (up to 2.9 s): Kafka
  sits on the same disk.

### A hung HEC can't hold the shutdown: `Splunk:RequestTimeout`
- **Found while testing the sink for the slowdown:** `SplunkSinkNeverBlocksTests` points the real wiring at an HEC
  endpoint that accepts TCP and never answers TLS, one that completes TLS and never answers HTTP, and a port where
  nothing listens. Logging calls never waited (5,000 calls in milliseconds in every case). But the shutdown flush
  did: `Log.CloseAndFlushAsync()` waits for the batch in flight and then tries the rest once, and each attempt waited
  as long as the HTTP stack let it. Measured: **10.0 s** for the TLS hang (two 5 s connect timeouts, since the
  connect timeout covers the TLS handshake) and **more than 60 s** for the HTTP hang (HttpClient's default timeout
  is 100 s, and the sink's `HttpClient` is created inside `Serilog.Sinks.Splunk`, so TxnWatch can't set it).
  A hung splunkd, or a load balancer whose backend is gone, looks exactly like that.
- **Fix (commit 9):** `RequestTimeoutHandler`, a `DelegatingHandler` between the sink's `HttpClient` and the TLS
  handler: every request, response body included, gets `Splunk:RequestTimeout` (10 s), and the connect timeout is
  capped to it. A request that runs out of time throws `TimeoutException`: an ordinary failed batch, retried with
  backoff, or dropped at shutdown. A cancellation the caller asked for stays a cancellation. The body is read
  inside the deadline because HttpClient would otherwise read it later under its own 100 s.
- **Measured after:** shutdown with either hang takes 2 × `RequestTimeout` (2.0 s with the tests' 1 s), so at most
  about 20 s with the default. That delays only the process exit: `CloseAndFlushAsync` runs in `Program`'s
  `finally`, after the host has stopped, so the monitor has already committed its offsets and left the group. The
  test class went from 285 s to about 10 s.
- **Why 10 s:** HEC answers in milliseconds; 10 s leaves room for a slow indexer without making a timed-out batch
  that Splunk did index likely (it would be sent again: a duplicate, since there's no HEC ack).
- **At most 100 s (agent C's review):** `Check` turns the sink off, with a reason, above 100 s. Beyond that the
  sink's own `HttpClient` times out first, so a longer value would only look configured; and a huge one (about 50
  days and more) makes `CancelAfter` throw on every request, which would have silently failed every batch although
  the startup line said "on".
- **The handler's failure paths (agent C's review):** the response is disposed on every failure, not only on a
  timeout (a connection that breaks while the body is read surfaces as `HttpRequestException`, and the response is
  disposed); the `TimeoutException` keeps the cancellation as its inner exception; and its message names scheme,
  host and port, never user info. Each has a test.

### No HEC indexer acknowledgement
- **What:** the token has `useACK=0`. With acknowledgement on, every HEC post returns an ack id, and the client must
  poll `/services/collector/ack` until Splunk confirms the events were written to disk, then resend what wasn't.
- **Why not:** `Serilog.Sinks.Splunk` doesn't implement the ack protocol. Without it, "HTTP 200" means "received by
  the HEC endpoint", and an indexer crash right after could still lose those events. Accepted here; a forwarder or
  the OTel collector's exporter handles acks for you.

### `Splunk` settings: decided once, never throw
- **What:** `SplunkSinkSettings.FromConfiguration` reads the `Splunk` section at startup and either turns the sink
  on (one line: `Splunk logging on: https://127.0.0.1:8088, index txnwatch, TLS trusting the dev CA only`, EventId
  9000) or off with the reason (`Splunk logging off: …`, 9001; Information when there's simply no Url, Warning when
  something is configured but wrong). Reasons: no Url, a Url that isn't absolute or isn't https (the token travels in
  a header), no token, an empty index or sourcetype, non-positive limits, a `RequestTimeout` above 100 s, a CA file that's missing or not a
  certificate or can't be read, a relative CA path without an absolute content root, or a section that doesn't bind.
- **Why:** logging must never be the reason an AML monitor doesn't start. A missing token on a new machine means
  console logs and one warning, not a crash.
- **The "on" line shows scheme, host, port and path only (commit 9):** it used to print the configured string as
  is, so a `https://user:password@host` Url would have put a password on the console and into Splunk.
- The base `appsettings.json` has no Url, so Splunk is off by default; `appsettings.Development.json` sets
  `https://127.0.0.1:8088` and `TrustedCaFile` `../../docker/splunk/certs/txnwatch-dev-ca.pem`, resolved from the
  content root. A unit test checks that no appsettings file contains `Splunk:Token`.
- **Fixed in commit 9:** `Check` resolved the CA path with `Path.GetFullPath(file, contentRoot)`, which **throws**
  when the content root isn't fully qualified, even for an absolute CA path, and so do paths with a character no path
  may hold. The hosts always pass an absolute content root, so it never happened at run time, but it broke the
  "never throws" promise. Now an absolute CA path is used as it is, a relative one is resolved only against an
  absolute content root, and anything else is an "off" reason; an unreadable CA file (I/O or access denied) is one
  too. Tests cover each case.

### The dev token lives in user-secrets
- **What:** both apps share `<UserSecretsId>txnwatch-dev</UserSecretsId>`, and
  `scripts/Set-SplunkDevSecrets.ps1` copies `SPLUNK_HEC_TOKEN` from `.env` into it (as JSON on stdin, so the token
  isn't on a command line; the script never prints it). In Development, `Host.CreateApplicationBuilder` reads user
  secrets as configuration. Anywhere else, the environment variable `Splunk__Token`.
- **Where the file is:** `%APPDATA%\Microsoft\UserSecrets\txnwatch-dev\secrets.json`, in the Windows profile on C:,
  a few bytes, outside the repo. User-secrets is plain text, not encryption: it only keeps secrets out of the source
  tree.
- **Production:** Azure Key Vault, read with the app's managed identity (M5, plan): no token on disk or in config.

### Rate-limited SelfLog
- **What:** Serilog's `SelfLog` (where a sink reports its own failures) is off by default, so a broken Splunk
  connection would be silent. `RateLimitedSelfLog` turns it on with one line on stderr, prefixed `[Splunk logging]`,
  first line of the message only, account ids masked, **at most once per 60 s**; the next line says how many were
  suppressed. Unit-tested with a fake clock.
- **Why:** turned on as-is, it prints a full stack trace every few seconds for as long as Splunk is down, which
  buries the app's own console output. Verified in run B: at most one line a minute per program.

### The event schema: HEC envelope, EventName, no template
- **What:** `HecEventFormatter` is an explicit contract, pinned by a golden-file test like the Kafka message:
  ```
  {"time":1796516941.123,"host":"…","source":"txnwatch-monitor","sourcetype":"txnwatch:log","index":"txnwatch",
   "fields":{"service":"txnwatch-monitor","environment":"Development"},
   "event":{"Level":"Information","EventId":3301,"EventName":"AlertRaised","Message":"…","TraceId":"…",
            "SpanId":"…","SourceContext":"…","Exception":"…", …every other property…}}
  ```
- **EventName** is MEL's `EventId.Name`, which `[LoggerMessage]` sets to the method name. It identifies the event
  type, so searches say `EventName=AlertRaised`, not a text match on the message.
- **Not sent:** the message *template* (EventName already identifies the event, and every byte counts against a
  licence paid by volume) and `MessageContext` (the console's suffix; the same facts are separate properties).
- `Message` is rendered with `{Message:l}`, not `:lj`: `:j` renders non-string values as JSON, so a Guid showed up
  in quotes inside the text. Found in the commit-4 live run.
- **EventIds are the stable contract; names changed in M3** so a journey reads well in Splunk: `Delivered` →
  `TransactionProduced` (2000), `Processed` → `TransactionProcessed` (3300), `OutageStarted` → `OutagePaused` (3500),
  `OutageEnded` → `OutageResumed` (3502). `TransactionProcessed` is now logged *before* the `AlertRaised` lines, so a
  journey ends with the alert. A unit test checks EventIds are unique per class and the names the app's searches use
  exist.
- The generator's `TransactionProduced` message text still says "Delivered {TransactionId} for …": that is what
  happened (the broker acknowledged it), and the searches use EventName, never the text.

### Account ids are masked before any sink sees them
- **What:** `AccountIdMaskingEnricher`, added to the root logger, so it runs before every sink (console and Splunk):
  1. A property named `AccountId`, in any casing (commit 9: `{accountId}` too), at any depth (structures, sequences,
     dictionaries) → `****` + the last 4.
  2. A safety net: any account-id-shaped substring (`ACC-\d{6,}`, `DEMO-` or `INJ-` + 10 hex) in any string
     property → masked. That catches the parser's `Key 'X' differs from accountId 'Y'` inside `{Error}`, and the
     monitor's console suffix.
  The HEC formatter masks the rendered message and the exception text once more.
- **Proven:** through the real MEL → Serilog pipeline, including `BeginScope` (gate G8), with a control test showing
  the raw id would leak without the enricher. A drift test generates ids with the generator's own code and checks
  the pattern matches them. In Splunk, the masking check returns 0, and the positive control finds 320 masked
  values across 127 accounts.
- **The Splunk sink doesn't depend on the caller (commit 9, agent C's review):** the formatter masks only the
  message and the exception, so a host that forgot the root enricher would have sent raw ids in the properties.
  `TxnWatchSplunk` now puts the HEC sink in a sub-logger with its own enricher:
  `WriteTo.Logger(lc => lc.MinimumLevel.Verbose().Enrich.With<AccountIdMaskingEnricher>().WriteTo.Sink(…))`.
  Serilog gives a sub-logger a copy of each event, so the console still needs (and both Programs keep) the root
  enricher, and masking twice changes nothing. `Verbose` because a sub-logger's own minimum level defaults to
  Information; the root logger's level has already decided. `HecTlsAndMaskingTests` proves it on the wire: no root
  enricher, a local HTTPS endpoint, and no raw id in what arrives, the Debug event included.
- **Kept real:** the Kafka key, the DLQ record and the database: they are the system of record. The demo's printed
  table (a dev tool's output, not a log) shows full ids so you can search Kafka UI with them.
- **Masking vs tokenization:** last-4 isn't unique (`ACC-000042` and `ACC-100042` both become `****0042`), so you
  can't reliably join log lines by masked account. Production would log a **keyed hash** (HMAC with a secret from a
  vault: stable per account, not reversible without the key) or a token from a tokenization service, and keep
  last-4 for humans.
- **Simplification:** console exception text isn't masked (our code puts no ids into exceptions; Splunk's copy is
  masked). The pattern knows only the formats the generator issues (`ACC-`, `DEMO-`, `INJ-`): real account numbers
  need their own pattern, and an id in another format inside free text that isn't named `AccountId` isn't caught.

### Log volume and the licence: Debug vs Information (measured)
- **Measured** over 4 minutes of the stream at 5 msg/s (1,200 messages), as `len(_raw)` by index time, and checked
  against Splunk's own `license_usage.log` for the same minutes (978,259 vs 994,059 bytes, within 2 %):

  | Level setting | What's sent | Bytes | Per day at 5 msg/s | Of 500 MB/day |
  |---|---|---|---|---|
  | **Debug** for `TxnWatch` (Development) | 2 events per message: `TransactionProduced` (436 B) + `TransactionProcessed` (354 B), plus the Information lines | 791 B per message | **~352 MB** | 67 % |
  | **Information** and above (production config) | stats every 10 s per program, alerts, dead letters, outages, rebalances | ~7 KB a minute | **~10 MB** | 2 % |

- **So:** a full day of the Development stream fits under the trial's quota but uses two-thirds of it, and at
  `--Generator:MessagesPerSecond 20` it would pass 500 MB in about 8 hours (~1.4 GB/day).
- **Why keep the per-transaction events at Debug (decided in the plan):** locally, the full journey of every
  transaction is in Splunk. In production only Information and above is sent: alerts and dead letters still carry
  their TraceId (`AlertRaised`, `DeadLettered`), so the transactions that matter can still be followed; a normal
  transaction's journey can't. At a bank's volume, per-transaction logs belong in a cheaper store, or sampled.
- The quota is 524,288,000 bytes a day, counted at index time on Splunk's clock (UTC, so the day resets at 17:00
  MST). The per-event bytes are also why the schema sends no template and no `MessageContext` (below).
- **Measured usage:** 2.3 MB on the first day of the build; **10.3 MB on 2026-12-06 (UTC)**, the day of the outage
  runs and the slowdown trials, all in `txnwatch`. No licence warnings (`/services/licenser/messages` empty).

---

## Tracing: one TraceId end to end

### A real `Activity` per transaction, propagated as W3C `traceparent`
- **What:** the generator starts an activity `publish transactions` (kind Producer) per transaction; its context goes
  into the Kafka headers as `traceparent` through `DistributedContextPropagator.Current` (the BCL's W3C propagator,
  the one HttpClient and ASP.NET Core use). The monitor extracts it (`TraceContext.TryExtract`: last `traceparent` +
  `tracestate`, `ActivityContext.TryParse(…, isRemote: true)`) and starts `process transactions` (kind Consumer)
  with it as the parent. So the monitor's `Activity.Current.TraceId` is the generator's, and its parent span is the
  producer's span.
- **Where the TraceId ends up:** every log line in both apps (Serilog takes `TraceId`/`SpanId` from
  `Activity.Current`), the demo's printout, the DLQ record (it keeps the original headers byte for byte), and the
  database (`transactions.trace_id`, `alerts.trace_id`).
- **MassTransit comparison:** MassTransit propagates the trace context through its own headers for you, and its
  OpenTelemetry instrumentation creates the send/receive spans. With raw Confluent.Kafka nothing does: the producer
  writes the header, the consumer reads it and creates its own span. (`Confluent.Kafka` has no built-in
  instrumentation; OpenTelemetry has a contrib package, not used here.)
- Tags follow the OpenTelemetry messaging conventions: system, destination, partition, offset, and the consumer
  group. **Never the key**: it's an account id.

### Nobody listening = no Activity
- **What:** `ActivitySource.StartActivity` returns **null** when no listener wants that source: no Activity, no
  TraceId, nothing to inject. The OpenTelemetry SDK is such a listener; this repo has no span exporter yet, so
  `TxnWatchTracing.EnsureListening()` registers one `ActivityListener` with `AllDataAndRecorded`, which also keeps the
  W3C sampled flag (`-01`) on the header. Called from the shared registrations (`AddGeneratorCore`, `AddMonitor`),
  so the integration tests get the same behaviour.
- **Simplification:** spans exist in memory and give logs their TraceId, but they are not exported anywhere (no
  APM/Splunk Observability, no Jaeger). Adding the OpenTelemetry SDK with an OTLP exporter would export them with no
  change to the instrumentation.

### The producer span ends in the delivery callback
- **What:** `EnqueueAsync` starts the activity, injects it, and calls `Produce` with a delivery handler that captures
  it. The handler runs later on librdkafka's poll thread, where `Activity.Current` is empty: it makes the activity
  current, logs `TransactionProduced` (partition, offset), and stops it. So the span is produce → broker ack, what
  OpenTelemetry calls a producer span.
- **Why `Activity.Current = null` first:** `Activity.Current` is an `AsyncLocal`. An async method's changes don't flow
  back to its caller, which is why the stream loop can't leak one transaction's activity into the next; but within
  the method, `StartActivity` would make the new activity a *child* of whatever is current. Clearing it forces a new
  root per transaction (it has no upstream caller).
- The demo awaits each produce (`ProduceAndConfirmAsync`) and prints a TraceId column, marking the transaction that
  completes a trigger scenario `<- alert`.

### One span per attempt in the monitor
- Every attempt (a retry, an outage retry) gets its own `process` span under the same trace. Verified:
  `broken-overflow` shows 3 SpanIds in one trace (3 attempts, then the DLQ).
- No `traceparent`, or a garbled one → a new root trace, a Debug `TraceContextMissing` (3305), and that TraceId is
  still logged and stored.
- **One source:** `MessageLogScope` no longer carries a `TraceId` property. Serilog's TraceId comes from the
  activity; the console suffix reads `Activity.Current` too. M2's `TraceParent.TryGetTraceId` is deleted.

### `trace_id` columns (migration `AddTraceIds`)
- **What:** nullable `trace_id varchar(32)` on `transactions` and `alerts`, filled from the processing activity
  (`MessageSource` → the INSERT, `AlertRow.From(alert, now, traceId)`).
- **Not part of the redelivery comparison:** a re-publish of the same transaction may carry a new trace, so the
  first one is kept.
- **No index:** the lookup goes alert → trace_id → Splunk. Finding the alert for a trace is Splunk's job.
- Old rows stay null. Verified: 3,862 rows with a trace_id, all distinct (one trace per message), 1,601 older rows
  null; each alert's trace_id is the trigger message's `traceparent` TraceId (integration test).

---

## Splunk cheat sheet

Every query starts from `index=txnwatch`. SPL is a pipeline: each `|` passes the results of the command before it
to the next, like LINQ. Run them in Search & Reporting or the TxnWatch app's Search, with a time range.

1. **Follow a trace.** `index=txnwatch TraceId="<id>" | sort 0 _time | table _time service EventName Level Message`
   Finds every event with that TraceId; `sort 0 _time` sorts by time (`0` = no 10,000-row limit); `table` keeps
   those columns. Saved as `| savedsearch "TxnWatch - follow a trace" trace_id=<id>`.
2. **Who logs how much.** `index=txnwatch | stats count by service` `stats` groups and counts, like `GroupBy` +
   `Count()`.
3. **The same, from the index alone.** `| tstats count where index=txnwatch by service` `tstats` reads indexed fields
   only (here `service`), without opening any event, so it's fast over months of data. It can't see search-time
   fields like EventName.
4. **Alerts per rule.** `index=txnwatch EventName=AlertRaised | stats count by RuleId | sort - count` `sort - count`
   sorts descending.
5. **Alerts over time.** `index=txnwatch EventName=AlertRaised | timechart span=1h count by RuleId` `timechart`
   buckets by time and makes one column per rule: the chart on the dashboard.
6. **Dead letters by reason.** `index=txnwatch EventName=DeadLettered | stats count values(TraceId) as traces by
   ErrorType` `values()` lists the distinct TraceIds per reason, ready to paste into query 1.
7. **Errors by program.** `index=txnwatch Level IN (Warning, Error, Fatal) | stats count by service, Level` `IN` is
   a shorthand for several `OR`s.
8. **Redeliveries and outages.** `index=txnwatch EventName IN (AlreadyProcessed, OutagePaused, OutageResumed) |
   timechart span=1m count by EventName` When were messages redelivered, and when did the monitor pause?
9. **The masking check.** `index=txnwatch | regex _raw="(ACC-\d{6}|DEMO-[0-9A-F]{10}|INJ-[0-9A-F]{10})" | stats
   count` `regex` keeps only events whose raw text matches; the right answer is 0. `_raw` is the event exactly as
   indexed.
10. **Volume and licence.** `index=txnwatch | eval bytes=len(_raw) | stats count avg(bytes) sum(bytes) by service,
    EventName` and `index=_internal source=*license_usage.log type=Usage | stats sum(b) as bytes by idx`
    `eval` computes a field per event; `len(_raw)` is roughly what the licence counts. The second reads Splunk's own
    licence log (`idx` = index, `b` = bytes).
- **Bonus, produce → process latency per transaction.** `index=txnwatch EventName IN (TransactionProduced,
  TransactionProcessed) | stats range(_time) as seconds count by TraceId | where count=2 | stats avg(seconds)
  max(seconds) perc95(seconds)` `range()` is max − min of `_time` within each trace.

All eleven were run against this index on 2026-12-06 and return what's described. The bonus over everything so far:
average 1.9 s, 95th percentile 16 s, maximum 52.2 s: the stalls from the [slowdown
investigation](#logging-must-never-slow-the-monitor-the-run-a-slowdown-investigated); the steady state is about 20 ms.

---

## Entra ID for a JWT + RBAC developer

Each entry maps one Entra idea onto a setup with your own login endpoint, your own token service signing JWTs with a
key from configuration, and a Users/Roles/UserRoles schema. The step numbers are
[`docs/entra/setup-by-hand.md`](docs/entra/setup-by-hand.md)'s.

### Tenant (directory)
- **What:** one Entra directory: its users, its app registrations, its sign-in policies. Ours is the default directory
  of a personal Azure account (Entra ID Free, one admin). Its id (`tid`) is in every token.
- **Your JWT world:** your user database plus your token service, as one unit. A token from another tenant is a token
  from somebody else's token service: the API refuses it (wrong `iss`).
- **Single tenant** (`AzureADMyOrg`) on both apps: only this directory's users can sign in.

### App registration vs enterprise application (service principal)
- **App registration:** the definition, global for the app: its client id, the scope it exposes, its app roles, its
  redirect URIs, which token version it wants. Like your API's configuration file.
- **Enterprise application = service principal:** the app's instance in one tenant. It holds who may use it there:
  **Assignment required**, the users assigned to each role, the consent grants. Like your Roles and UserRoles tables.
- For a single-tenant app they come in pairs, which is why the guide visits both (steps 2–6, then step 7). The script
  creates the service principal with `az ad sp create --id <appId>` right after the app.

### Scope (delegated permission) vs app role
- **Scope** `Alerts.Access` (`scp` claim): what the **client** may do on the user's behalf. "The docs page may call
  TxnWatch as this user." Every endpoint needs it (the fallback policy).
- **App role** `Alerts.Reader` / `Alerts.Reviewer` (`roles` claim): what the **user** may do. Assigned per user on the
  enterprise app (step 7).
- **Your JWT world:** you only had roles, because your client was your own front end and you trusted it completely.
  The scope is the extra question "which app is asking?", which matters as soon as more than one client exists.
- The API checks both: scope **and** role. A token with the role but no scope (an app-only token) gets 403, and so
  does a token with the scope but no role.

### Delegated vs app-only tokens
- **Delegated** (built): a user signs in through a client; the token carries the user (`oid`, `name`), the client's
  scopes (`scp`) and the user's roles (`roles`). Closing an alert records that person.
- **App-only** (client credentials, not built): a service authenticates as itself with a secret or certificate; no
  user, no `scp`, only `roles` assigned to the *application*. That's the service-to-service answer (a case-management
  system closing alerts in bulk). Here it fails the scope requirement on purpose: 403.

### Authorization code + PKCE, and why no client secret
- **What:** the docs page (Scalar) redirects to Entra, the user signs in (password and MFA, on Microsoft's page, never
  ours), Entra redirects back with a one-time **code**, and the page exchanges the code for tokens.
- **PKCE (S256):** before redirecting, the page makes a random `code_verifier` and sends only its SHA-256 hash
  (`code_challenge`). At the exchange it sends the verifier itself. A code stolen on the way back is useless without
  it. Gate G2a read `code_challenge_method=S256` and the `redirect_uri` from Scalar's real authorize request.
- **No secret:** anything a web page holds, its user can read. A "public client" proves the flow with PKCE instead. The
  docs app has no secret and no certificate, and `-Check` FAILs if one appears.
- **SPA platform:** the redirect URI is registered under **Single-page application**, because the code is redeemed by
  browser JavaScript across origins (to login.microsoftonline.com). On the Web platform Entra refuses that
  (AADSTS9002326).
- **Your JWT world:** your login form posted a password to your own API and got a JWT back. Here the API never sees a
  password, and the page that gets the token never sees one either.

### v2 tokens and what the API validates
- **v2** because the API's manifest says `requestedAccessTokenVersion: 2` (step 5). That decides the token's shape:
  `iss = https://login.microsoftonline.com/{tid}/v2.0` and `aud` = the API's client id GUID (v1: `sts.windows.net` and
  `api://…`).
- **What JwtBearer checks** (`Security/EntraAuthentication.cs`, every rule written out):
  - **Signature:** RS256 only, with Entra's public keys. They come from the OpenID metadata
    (`{authority}/.well-known/openid-configuration` → `jwks_uri`), fetched over HTTPS and refreshed automatically when
    Entra rolls its keys. This is the one real change from your setup: no shared secret in configuration, nothing to
    rotate by hand, and nobody holding the API's config can mint tokens.
  - **`iss`** = this tenant's v2 issuer; **`aud`** = the API's client id; **`exp`/`nbf`** with 2 minutes of clock skew
    (the library's default is 5).
  - Then the policies: **`scp`** contains `Alerts.Access`; **`roles`** contains the endpoint's role.
- **G3 (2026-12-07, the user's real reader token, decoded locally):** `aud` = the API's client id, `iss` the tenant's
  v2 issuer, `scp` = `Alerts.Access`, `roles` = `[Alerts.Reader]`, `oid`, `tid`, `ver` = `2.0`, and `name` present
  (the docs client asks for `profile`). So closes record a name as well as the oid.

### "Assignment required"
- **What:** a switch on the enterprise app (step 7). With it on, Entra refuses sign-in to that app (AADSTS50105) for
  users with no assignment. **It doesn't apply to Global Administrators**
  ([Microsoft's AADSTS50105 article](https://learn.microsoft.com/en-us/troubleshoot/entra/entra-id/app-integration/error-code-aadsts50105-user-not-assigned-role)).
- **Your JWT world:** your login endpoint refusing a user who has no row in UserRoles, before issuing anything.
- **G4 result (2026-12-07), two tests:**

  | Who signed in through the docs page | Assignment on TxnWatch API | What happened |
  |---|---|---|
  | The tenant's Global Administrator | none | Signed in; an access token for the API **without `roles`**; the API answered `GET /alerts` with **403 problem+json** |
  | `txnwatch-reader`, its assignment removed for the test | none | **Refused at sign-in: AADSTS50105**, naming `TxnWatch API`: "not a direct member of a group with access, nor had access directly assigned" |

  So the setting on the *API's* enterprise app is enforced when a user signs in through *another* client (the docs
  app): the token service checks every resource it is asked for a token to, not just the app the user signs in to.
  The first test only showed the admin exemption. The plan expected AADSTS50105 for any unassigned user; it holds
  for every user except Global Administrators. The reader was assigned again afterwards and `-Check` gave exit 0
  (25 OK, 0 warnings).
- **The API is the backstop all the same:** it never trusts that Entra filtered users. The admin's token, issued
  despite the setting, got a 403: a token without a TxnWatch role is refused on every `/alerts` endpoint, whatever
  the client and whatever the sign-in rules. Defence in depth: the sign-in rule keeps tokens away from people who
  shouldn't have them; the API's role check holds when it doesn't (an exempt admin, a later misconfiguration).
- **Not set on the docs app (decided 2026-12-07):** "Assignment required" on `TxnWatch API Docs` would refuse
  unassigned users at the docs page's sign-in instead of the API's. It adds nothing: non-admins are already refused
  (the API's setting, above), Global Administrators would be exempt there too, and the docs page holds no data of
  its own. It would cost a second list of assignments to keep in step with the first, and one more item for
  `-Check`. *In production:* a client app that shows data itself (a web front end, not a docs page) is worth
  assigning, so unassigned users don't even see its pages.

### Consent: admin consent, scope type "Admins only", pre-authorization
- **Consent** is the record that a client may ask for a permission: "the docs app may request `Alerts.Access`,
  `openid`, `profile`". Without it, sign-in stops at AADSTS65001.
- **Admin consent** (step 9, an `oauth2PermissionGrant` with `consentType: AllPrincipals`): given once for every user,
  so no user ever sees a consent screen.
- **Scope type "Admins only"** (`type: Admin`): users can't consent to `Alerts.Access` themselves, even if the tenant
  lets users consent to apps. Only an admin decides which clients may call the API.
- **Alternative, not used: pre-authorization** ("Authorized client applications" under Expose an API): the API lists
  the client ids it trusts, and those clients need no consent at all. That puts the decision with the API's owner,
  and fits when the API and its clients belong to one team. Admin consent (the plan's choice) keeps it with the
  tenant admin, and the grant shows on the client as "Granted for <tenant>", where `-Check` can verify it.
- **Your JWT world:** a table "client X may use API Y with scope Z". You had none, because you had one client.

### MFA and security defaults
- The directory has **security defaults** on (Microsoft's free baseline). Every user registers Microsoft Authenticator
  at first sign-in, with no skip and, since 2024-07-29, no 14-day grace period. Admins get MFA prompts too.
- That's why the tests can't sign into real Entra automatically: an MFA prompt needs a person. Real-Entra checks are
  the script's `-Check`, the manual sign-in, and the optional real-token test.
- Directory-wide settings are never changed by the script or the guide (the brief's rule): no exclusions, no
  Conditional Access.

### Groups need P1
- Assigning a **group** to an app role needs Entra ID P1 or P2. On Free, only users can be assigned, so the two test
  users are assigned one by one.
- **Simplification:** at a bank, roles are assigned to groups that an identity-governance process manages (joiners,
  movers, leavers). The portal's exact wording on Free wasn't recorded.

### Entra ID (workforce) vs Entra External ID (customers)
- **Workforce** (used here): a company's employees and their apps. Reviewers at a bank are employees.
- **External ID:** the customer-identity product (sign-up pages, social logins, millions of users). A banking app's
  customers would live there, in a separate tenant, never in the workforce directory.

### Token lifetime, revocation, CAE
- Entra's access tokens live 60–90 minutes. The API checks them offline (signature and `exp`), so disabling a user
  doesn't revoke a token already issued: it keeps working until it expires.
- **Continuous Access Evaluation (CAE)** narrows that window: a CAE-aware resource rejects a token after a critical
  event (account disabled, password reset) with a claims challenge, and the client fetches a fresh one. Microsoft's
  own APIs do it; ours would have to emit and handle those challenges. **Not built**. Production answer: CAE, or short lifetimes plus a revocation check for high-risk
  operations.
- **Your JWT world:** the same trade-off as your own JWTs: stateless validation, revocation only by expiry or a
  deny-list.

### `MapInboundClaims = false` and claim names
- By default ASP.NET Core renames incoming claims to long WS-* URIs (`oid` →
  `http://schemas.microsoft.com/identity/claims/objectidentifier`, `roles` → `http://schemas.microsoft.com/ws/2008/06/identity/claims/role`).
  Turned off, so the code reads `scp`, `roles` and `oid` as they appear in the token and in the docs.
- `RoleClaimType = "roles"` (so `RequireRole` reads the right claim) and **`NameClaimType = "oid"`**: anything that
  logs `User.Identity.Name` logs an id, never a person's name.

## Entra setup: manifest, guide, script

### One manifest, three readers
- **What:** `scripts/entra/txnwatch-entra.json` holds every name and value: app names, the scope and its type, the
  roles, `requestedAccessTokenVersion`, the redirect path, the API port, the test users' name prefixes, the
  user-secrets keys. No tenant or client ids.
- **Who reads it:** `Setup-Entra.ps1` loads it; the guide quotes it; `Security/Entra.cs` must equal it. Drift tests
  check all three: every value appears verbatim in the guide, the API's constants and launch port match, and the
  script hard-codes none of the names.

### The portal guide first, the script second
- The guide is for learning: each step says what to click, the value, what it does, and "In your JWT world", and each
  section ends with "Check your work". The user followed steps 0–9 by hand.
- The script (Azure CLI) re-creates the same setup on a fresh tenant, and its **`-Check`** proves an existing setup,
  however it was made, matches the manifest: one line per check (`OK`, `MISSING`, `DIFFERS`, `EXTRA`, `FAIL`), exit 0
  (matches), 1 (drift), 2 (not signed in, wrong tenant, no az). A secret or certificate on the docs app, implicit
  grant on, or Assignment required off are FAILs, not warnings.
- **Safety:** it touches only `TxnWatch*` apps and `txnwatch-*` users; never runs `az login`, never creates users or
  touches passwords, never deletes an app, never changes directory settings. Changing a scope or role that is in use,
  or removing anything extra, needs `-Force`.

### The first real `-Check` was wrong on Windows PowerShell 5.1 (fixed, regression-tested)
- **What happened (G2, 2026-12-07):** on the user's correct setup, `-Check` reported a missing identifier URI, scope
  and roles, extras named `''`, redirect URIs and credentials that didn't exist, and "Microsoft Graph has no
  delegated permission 'openid'". Read-only `az` output proved the setup right.
- **Cause:** PowerShell unrolls a function's array output. The script returned lists with a leading comma and wrapped
  them again at the call site: on 5.1 that nested them, so an empty list counted as one (blank) item and a one-item
  list didn't contain its own item.
- **Fix:** list readers emit items one by one and every caller wraps them in `@(…)`; no comma-returns anywhere. Every
  value is read through a checked reader (`Read-Id`, `Read-Text`, `Read-Items`…): a missing field or a wrong type is
  "unreadable", reported as FAIL, and **the rest of the run becomes read-only, `-Force` or not**. A paged Graph
  answer (`@odata.nextLink`) counts as unreadable, so a half-read list can never make real items look like extras to
  remove. Arguments containing characters cmd.exe would reinterpret (`az` is `az.cmd` on Windows) are refused.
- **Regression tests** (`SetupEntraScriptTests`, 13 per PowerShell host): the real script runs against a fake `az`
  (a PowerShell function answering from recorded Graph JSON with fake GUIDs; the real `az` is taken off PATH and
  `AZURE_CONFIG_DIR` points at an empty folder, so nothing can reach a tenant). Correct setups check clean in every
  mode; drift is reported and `-Force` fixes it with exact JSON bodies; an unreadable answer stops all writes after
  it. The old script fails 12 of the 13. After the fix the user's `-Check` returned exit 0, 25 lines OK, 0 warnings.
- **Simplification:** pwsh isn't installed on this machine, so locally they run on 5.1 only; CI (ubuntu) runs them on
  pwsh.

### Tokens are decoded locally: `scripts/Show-TokenClaims.ps1`
- **What:** reads an access token from the clipboard (or `-Path`), prints the header and every claim, then what the
  API will decide (version, issuer, audience compared with `Entra:ApiClientId` from user-secrets, scope, roles, oid,
  expiry, name). It accepts the bare token, `Bearer …`, or the whole token response copied from DevTools (it reads
  only `access_token`).
- **Why:** jwt.ms, the decoder the brief named, was no longer running at G2. A token is a bearer credential for an
  hour: decoding on the machine means it isn't pasted into anyone's web page, and reading the clipboard keeps it out
  of the command line and PowerShell's history.
- **Never printed:** the token, its signature, the other values in the secrets file, or the clipboard's content when
  it isn't a token (a password copied by mistake). `-ClearClipboard` overwrites the clipboard; Windows clipboard
  history (Win+V) keeps its own copy. The signature isn't checked: only the API can check it. Tested like the setup
  script, on fake tokens.

### The docs page: Scalar with PKCE, its redirect URI pinned
- **Scalar.AspNetCore 3.4.3** (MIT) on the OpenAPI document (`Microsoft.AspNetCore.OpenApi` 10.0.15, Microsoft.OpenApi
  2.x types; gate G5). PKCE S256 worked with Entra at G2, so the Swagger UI fallback wasn't needed.
- **The redirect URI is pinned** to `{scheme}://{host}/scalar/v1`. Scalar's default is the page's own URL, so opening
  `/scalar/` instead of `/scalar/v1` would send a URI Entra doesn't know (AADSTS50011).
- **Nothing leaves the machine but the sign-in:** Scalar's telemetry and its AI chat (which reads the API description)
  are off, and the toolbar that advertises Scalar's paid hosting is hidden.
- Browsers ask for `/favicon.ico`; in Development it answers 204 anonymously, so page loads don't log 401s.

## API

### How one request flows through the API
The middleware runs outermost first (`Program.cs`); each step either passes the request on or answers it.

1. **Request logging.** One line per request with the status the client got, the elapsed time and the caller's oid.
   Outermost, so it logs after step 2 has turned an exception into a response ([why](#request-logging-sits-outside-the-exception-handler)).
2. **Exception handler.** Wraps everything after it. A `ValidationException` (from step 8) or a binding failure (step
   7) becomes a **400** Problem Details naming the field; any other exception a bare **500** (no exception text
   outside Development), logged once at Error with its stack trace. *Your JWT world:* your global exception filter.
3. **Status code pages.** A 401, 403, 404 or 405 that has no body gets a Problem Details body.
4. **Routing.** Picks the endpoint, so the next steps know its policy (or that it's anonymous).
5. **Authentication.** Reads `Authorization: Bearer …`, validates the token (signature, `iss`, `aud`, `exp`) and
   builds the user. A bad or missing token doesn't stop anything here: the request just stays anonymous. *Your JWT
   world:* the same `UseAuthentication`, with Entra's keys instead of your secret.
6. **Authorization.** Checks the endpoint's policy, or the fallback policy. Anonymous on a protected endpoint → **401**
   (a challenge: JwtBearer adds `WWW-Authenticate: Bearer`). Signed in but without the scope or role → **403** (a
   forbid). It runs before the body is read, so a reader gets 403 whatever the body says. *Your JWT world:* your
   `[Authorize(Roles = …)]`, plus the scope check you never needed.
7. **The endpoint.** Binds route, query and body. Something that doesn't parse (`pageSize=abc`, `status=Foo`,
   malformed JSON, a `closedBy` in the body) → **400** through step 2. It builds the query or command; the reviewer
   comes from the token. (A path whose id isn't a GUID matches no route at all: 404.)
8. **The validation decorator.** Runs the message's FluentValidation validators; a failure → **400** through step 2.
9. **The handler.** Returns a value: the result → **200**, `NotFound` → **404**, `AlreadyClosed` → **409**. The
   endpoint maps it to a typed result.

The health endpoints and the Development docs page are `AllowAnonymous`, so step 6 lets them through.

### Handlers: commands, queries and a decorator, without MediatR (variation 1b)
- **What:** `IQueryHandler<TQuery, TResult>` and `ICommandHandler<TCommand, TResult>`, one method each. Three handlers
  (`ListAlerts`, `GetAlert`, `CloseAlert`), each registered by hand in `AddAlertHandlers()` as a factory that wraps it
  in `ValidatingQueryHandler`/`ValidatingCommandHandler`. The endpoint asks DI for the closed generic interface and
  gets the decorator; the decorator validates, then calls the real handler.
- **Why not MediatR (gate G8, read 2026-12-07 from Lucky Penny's FAQ, mediatr.io and MediatR's LICENSE.md):**
  - From **13.0.0** MediatR is dual-licensed: the Reciprocal Public License 1.5 (copyleft) or Lucky Penny's commercial
    licence. Earlier versions keep their open-source licences. Latest on NuGet: 15.0.0 (2026-11-12).
  - The free **Community** licence is for companies and individuals under **US$5,000,000** annual gross revenue
    (non-profits: budget), outside capital under US$10M, governments excluded. Paid tiers are by developer count
    (Standard 1–10, Professional 11–50, Enterprise); the smallest showed CA$649 a year.
  - Development, CI and staging need no licence; production needs a key. A missing key logs warnings; the library
    doesn't stop working.
  - **So a bank needs a paid licence** (or RPL-1.5's obligations), and its open-source review has to approve it. Our
    need is one pipeline step (validation). That's 50 lines, with no licence question.
- **Why not concrete handlers (a):** commands and queries would be only a naming convention, with nowhere to put a
  shared step. **Why not a source-generated mediator (c):** another dependency, and `Send()` hides which handler runs.
  Here "go to definition" on the interface type lands on the registration.
- **Invalid input throws, expected outcomes are values:** a 400 is the caller's bug, so the decorator throws and the
  exception handler answers. "Not found" and "already closed" are normal answers to a valid request, so the close
  handler returns them as cases of `CloseAlertResult` and the endpoint maps them (404, 409) with a `switch`.
- **A forgotten registration fails a test,** not a reviewer's first request: endpoint parameters use `[FromServices]`
  (otherwise minimal APIs would bind a missing service as a JSON body), and an integration test resolves every
  handler the endpoints use and checks it's the decorator.

### Plain `AddJwtBearer`, not Microsoft.Identity.Web (variation 2b)
| Need | Plain JwtBearer (built) | Microsoft.Identity.Web |
|---|---|---|
| Validate tokens from one tenant | every rule written out in `TokenValidationParameters` | from an `AzureAd` config section |
| Accept tokens from many tenants | write an issuer validator | built in |
| Call another API as the user (on-behalf-of) | request and cache tokens by hand (MSAL) | built in |
| Token cache | none needed (we call nothing) | in-memory or distributed |
| Client certificates, managed identity | by hand | configuration |
| Scope checks | our `ScopeRequirement` (20 lines) | `[RequiredScope]` |
- **Why plain:** it's the user's own JWT setup with one change (keys from OpenID metadata), so every validation rule
  is visible and explainable. M4 calls no downstream API, which is Microsoft.Identity.Web's main reason to exist.
- **When to switch:** the first on-behalf-of call, a multi-tenant API, or certificate/managed-identity credentials.
  Most Azure bank teams use Microsoft.Identity.Web; knowing what it does underneath is the point here.

### Fallback policy, and other secure defaults
- **Fallback = default = authenticated + `Alerts.Access` scope.** Every endpoint that names no policy gets it, so a new
  endpoint can't be public by accident. Anonymous endpoints are an explicit list: the health probes, and in
  Development the docs page, the OpenAPI document and the favicon. An integration test calls every endpoint without
  a token and expects 401 outside that list.
- **`IncludeErrorDetails` only in Development:** `WWW-Authenticate: Bearer error="invalid_token", error_description="The
  signature is invalid"` helps while learning, and tells an attacker which check failed anywhere else.
- **`dotnet user-jwts` keys are ignored:** that tool writes signing keys under `Authentication:Schemes:Bearer`, which
  `AddJwtBearer` binds by default. The API replaces `TokenValidationParameters` with a fresh instance, so no key from
  configuration is ever trusted; a Production-environment test with such a key configured proves it.
- **Failed tokens are logged by exception type only** (`TokenRejected`, event 4003): never the token, never the message.

### Closing an alert: who, when, and exactly once
- **Who and when never come from the body.** `CloseAlertRequest` has `outcome` and `reason` only, and refuses unknown
  members, so `{"closedBy": …}` is a 400 naming `closedBy` rather than silently ignored. The reviewer is the token's
  `oid` (the audit key: stable, unique, never reused) and `name` (a readable snapshot, cut to the column's 200
  characters). A token without a usable `oid` gets 403: there would be nothing to record. The time is the injected
  `TimeProvider`, truncated to microseconds, so the 200 response equals what a later GET returns.
- **Concurrency: a conditional update** (`UPDATE alerts SET … WHERE id = @id AND status = 'Open'`). PostgreSQL locks
  the row for the first UPDATE; a second one waits, then re-checks `status = 'Open'` against the committed row (READ
  COMMITTED) and matches 0 rows. 1 row = we closed it; 0 rows = someone else did: re-read who, when and what → 409.
  The guard is the business rule itself ("only an open alert can be closed"), so it needs no extra column, and it
  works the same on SQLite (one writer at a time). Tested with 20 pairs of simultaneous closes.
- **Compared:** a **row version** (`xmin` in PostgreSQL, a `rowversion` column elsewhere) answers "has anything changed
  since I read it?", which is what editing needs (lost updates), and is provider-specific. **ETag/If-Match** carries
  that version through HTTP so a client edits what it saw. Closing is a one-way state change: "is it still open?" is
  the only question, and the conditional UPDATE asks exactly that.
- **Deviation from the plan's "one round trip":** the handler reads the alert first (status and TraceId), then runs the
  conditional update. The read answers 404 and 409 without writing and gives the log line its TraceId; it decides
  nothing, the UPDATE does. Two round trips on the happy path.
- **Audit fields and the check constraint:** `closed_at`, `closed_by_oid`, `closed_by_name`, `outcome`, `close_reason`.
  `ck_alerts_review_fields` makes PostgreSQL refuse a half-closed alert whatever code writes it: open means all five
  null; closed means when, oid, outcome and reason set (the name may be null if a client didn't ask for `profile`).
- **Validation:** outcome required (FalsePositive or Escalated); reason required, 10–1000 characters once trimmed (long
  enough for an auditor to read something; stored trimmed). The reason's text is stored, never logged: it can hold
  customer details. The log has its length.
- **Simplification:** the review lives in the alert's own columns: one review per alert, no history. An append-only
  review table (who looked, who reopened, when) is the production answer. Reopening isn't built.

### Errors are Problem Details (RFC 9457)
- Every error is `application/problem+json` with `status`, `title`, `instance` (method and path) and `traceId` (the
  32-hex W3C TraceId that the request's log lines carry in Splunk): a user quotes one value, support finds the request.
- **400** is always `ValidationProblemDetails` with `errors` keyed by the field name the client wrote (`reason`,
  `pageSize`, `closedBy`), whether binding or a validator found it (gate G7). **409** adds `closedBy` (oid, name),
  `closedAt` and `outcome`.
- 500s carry no exception details outside Development.

### Health: live vs ready
- **`/health/live`** runs no check: "the process serves HTTP". A failing liveness probe restarts the pod, so it must
  not depend on PostgreSQL, or a database outage would restart every API pod for nothing.
- **`/health/ready`** checks the database **and the schema**: it can connect, and no migration is pending. The API
  never migrates (the Monitor owns the schema), so it must refuse traffic while the schema is behind. At startup it
  logs the latest applied migration, or a warning naming what's pending.
- Both anonymous (a probe has no token), both answer only `Healthy`/`Unhealthy` with 200/503: no exception text, no
  host names.

### Paging, the database user, CORS
- **Simplification: offset paging** (`page`, `pageSize` ≤ `Alerts:MaxPageSize`, page ≤ 10,000). A live queue shifts
  pages as alerts arrive (page 2 can repeat page 1's last row). Keyset paging with an opaque cursor
  (`WHERE (created_at, id) < (@c, @i)`) is the production answer, deferred because the row-value comparison is
  provider-specific.
- **Simplification: the API connects as the Monitor's database user**, which has DDL rights. Production: a role with
  SELECT on `alerts` and `transactions` and column-level UPDATE on the six review columns only, through a managed
  identity (M5).
- **No CORS, no CSRF tokens:** the docs page is same-origin, and a browser never attaches a bearer token by itself
  (unlike a cookie), so there's nothing for a cross-site request to ride on.

### Logging: ids, never people or tokens
- **Events 4000–4099** (`ApiLog`): `AlertClosed` 4001 (alert id, outcome, reviewer oid, the alert's own TraceId as
  `AlertTraceId`, the reason's length), `AlertAlreadyClosed` 4002, `TokenRejected` 4003 (exception type only),
  `TokenWithoutObjectId` 4004, the schema events 4005–4007. `AlertTraceId` means the saved search "follow a trace"
  shows a transaction's journey *and* its review.
- **Request log:** method, path (no query string), status, elapsed, `UserOid`. No headers, no bodies. Health probes at
  Verbose (filtered out), so M6's probes don't eat the Splunk licence.
- **Defence in depth:** the central masking (the same function the HEC formatter uses) now also replaces JWT-shaped
  strings with `[jwt redacted]` and email-shaped strings with `[email redacted]`, for all three apps. Names can't be
  pattern-matched, so they're kept out by design (`NameClaimType = oid`) and by a log-capture test.
- **Simplification:** the close isn't linked to the alert's trace with an OpenTelemetry span link (no exporter yet);
  `AlertTraceId` is the visible link.

### Request logging sits outside the exception handler
- **What:** `UseSerilogRequestLogging` is the outermost middleware, before `UseExceptionHandler`.
- **Why:** Serilog's request logger logs what passes through it. Inside the exception handler (where commit 4 had
  it), a binding or validation exception passed it on the way out, so it logged "responded **500**" at **Error**,
  with the exception, whose message quotes the bad input (`Failed to bind parameter "Page" from "1.5"`), while the
  client got a 400. Outermost, it logs the response the client got: 400 at Information, no exception. A real 500 is
  still logged once at Error with its stack trace, by ASP.NET Core's exception handler middleware (only exceptions
  that no `IExceptionHandler` handled), and its request line is a 500 at Error.
- **Found by** sub-agent B while writing commit 6's tests. Regression test:
  `ApiLoggingTests.AClientMistake_IsLoggedAsThe400ItWas_AtInformation_WithoutTheException_OrTheInput` (it fails on
  the old order). The rest of the order is unchanged.
- *Your MVC world:* the same reason you'd put a request-timing filter outside the exception filter, not inside it.

### What the API tests found (sub-agent B, commit 6)
- **Two bugs, fixed:** the request-logging order (above), and `SplunkSearchLink`'s trace-id check, which ended in
  `$`. `$` also matches before a trailing newline, so "32 hex digits + `\n`" reached the Splunk search string; it
  ends in `\z` now.
- **Unmatched URLs are 401 anonymous, 404 with a token.** The fallback policy also covers a request that matched no
  endpoint, so an anonymous caller can't probe which paths exist. **Deviation from the plan:** it expected
  `/openapi/v1.json` outside Development to be 404; it is 401 anonymously and 404 for a signed-in reader, never 200.
  Kept: hiding the path is the better answer.
- **`status=1` binds to `Closed`.** Minimal APIs parse an enum in the query with `Enum.TryParse`, which accepts
  numbers; an undefined one (`status=7`) is a 400 from the validator's `IsInEnum`, and `status=closed` (lower case) is
  a 400. The JSON body accepts names only. **Simplification:** inconsistent but harmless; a strict binder (or a
  string parameter) would close it. No test pins the numeric form.
- **A truncated JSON body names the last member read:** `{"outcome":"FalsePositive","reason":` is a 400 on `reason`,
  not on `body`. The test asks only for a single-field 400.
- **Test-host workarounds, each with a reason:**
  - `WebApplicationFactory<AlertsOptions>`, not `<Program>`: the Monitor and the Generator also expose an internal
    `Program` to the test project, so `Program` is ambiguous (CS0433). The type argument only names the assembly.
  - Gate G9 needed no fix: each host reads its own `appsettings.json` from its own content root (`HostSetupTests`).
  - **Gate G10:** `Program` reads the Splunk settings before the factory's configuration is merged, so a Development
    test host on this machine (user-secrets hold the HEC token) turned the Splunk sink on. `ApiFactory` sets
    `Splunk__Url` and `Splunk__Token` to a space (an empty value deletes a variable on Windows) for the test process.
    The Splunk end-to-end tests are unaffected (they read `SPLUNK_*` from the environment or `.env`), and the
    Monitor's test hosts never wire the sink. **Simplification:** a process-wide variable in a test assembly; the
    cleaner fix is a sink built from the host's final configuration.
  - PostgreSQL ran out of connections (53300) with about 15 test classes at once: the API tests' connection strings
    use a small pool (`MaxPoolSize` 6, short idle lifetime), cleared when a class finishes. Each class has one
    database and one host (per-test hosts timed out under load); each test truncates the tables.
- **Not testable as written:** "the fallback policy on an endpoint without a policy". Every real endpoint has one, or
  `AllowAnonymous`. It is shown instead by the built host's policy provider, the unit matrix, the 401 on unmatched
  URLs, and a test that the anonymous endpoints equal an explicit allowlist. Placeholder Entra ids at startup surface
  in the factory as an `ObjectDisposedException`, so that test asserts only that the host doesn't start; the message
  ("run Setup-Entra.ps1 -Check -WriteUserSecrets") is unit-tested.

### Hosting details
- **Port 7243, HTTPS only, loopback** (`launchSettings.json`: Kestrel's `localhost` is 127.0.0.1 and ::1). No HTTP
  listener, so no redirect or HSTS locally; the dev certificate is trusted by the user. M5's ingress terminates TLS.
- **Serilog with `preserveStaticLogger: true`** (gate G6): each host builds its own logger and leaves the static
  bootstrap logger alone. Several test hosts in one process would otherwise race to freeze the one static logger.
- **Configuration:** tenant and client ids in user-secrets in Development (`Entra:TenantId`, `Entra:ApiClientId`,
  `Entra:DocsClientId`, same `txnwatch-dev` store as M3), `Entra__…` environment variables elsewhere; placeholders in
  appsettings.json fail startup with the fix in the message. No connection string in the base appsettings.
- Not containerised: it runs with `dotnet run`, like the monitor (M5).

### The M5 SQLite plan: every PostgreSQL-only feature
| Feature | SQLite plan |
|---|---|
| `uuid[]` (`related_transaction_ids`) | EF's primitive collection, stored as JSON text (automatic) |
| Comparing and ordering `DateTimeOffset` | the SQLite-only UTC-ticks converter, added now (below) |
| `numeric(18,2)` | TEXT in SQLite: the API never orders or sums by amount |
| Migrations | provider-specific: M5 adds a SQLite migrations assembly (or a demo-only `EnsureCreated`); the ready check's pending-migrations test follows the provider |
| The conditional UPDATE | works (one writer at a time) |
| The check constraint | portable SQL, tested on SQLite |
| `char(n)` | ignored |
| String equality | case-sensitive in both |
- **The converter is a deviation from the plan,** which named EF's `DateTimeOffsetToBinaryConverter`. Measured: it keeps
  0.1 ms (`.1234567` came back `.1234000`) and orders by local clock time, so a microsecond `closed_at` wouldn't
  round-trip. On SQLite only, `DateTimeOffset` is stored as UTC ticks (INTEGER): exact and ordered by instant. The
  Npgsql model is unchanged (the no-pending-changes test).
- The handler unit tests already run on SQLite in memory, so every query the API makes is proven to translate there.

## Keeping secrets out of the repo

### Test-NoSecrets.ps1: this machine's real values, searched for before a push
- **What:** `scripts/Test-NoSecrets.ps1` reads the real values into memory and searches the repo for each one:
  - user-secrets: the four listed keys, plus any other key in the store, marked "not listed";
  - `.env`: `SPLUNK_PASSWORD` and `SPLUNK_HEC_TOKEN`;
  - `az`, if you're signed in (read-only): the tenant, the subscription and the signed-in account (`az account show`),
    the signed-in user's object ID (`/me`), the `txnwatch-*` users' object IDs and their domain, the `TxnWatch*`
    apps' client and object IDs, and their enterprise apps' object IDs (Microsoft Graph through `az rest`).

  A GUID is also searched without dashes and by its first 8 hex digits. It looks in tracked files as they are in the
  working tree, untracked files git doesn't ignore, staged changes, and every commit in `main..HEAD` (message and
  patch), or on every ref with `-AllHistory`. Exit code 0 clean, 1 found, 2 can't run. A source it can't read (no
  `az` sign-in, no `.env`) is a SKIPPED line and doesn't change the exit code.
- **The values to check are one list** (`$Values` at the top of the script): one line per user-secrets key, `.env`
  key or `az` lookup. M5's Azure IDs are one line each; an `az` lookup can be `account`, a Graph path, or an Azure
  Resource Manager URL.
- **It prints where, never what:** labels (a key name, or what `az` says the value is, such as "object ID of user
  txnwatch-reader"), file names, line numbers and commit hashes. Never a value, part of one, or a matching line.
  The same goes for checks run by hand (a standing rule in CLAUDE.md): two greps in the first sweep printed the old
  Splunk values into the session. They were already public and are rotated now, but that's how a live one would leak.
- **Why its own script, not a scanner such as gitleaks or TruffleHog:** those look for things shaped like secrets
  (key formats, entropy). A tenant ID or an object ID is a plain GUID, like the hundreds of fake ones in the tests,
  and no pattern tells them apart; only the real value can. This script knows the real values and nothing else. A
  pattern scanner in CI would complement it (M7), not replace it.
- **Why not a pre-push hook:** hooks aren't versioned with the repo, and this check needs your user-secrets and
  your `az` sign-in, which CI doesn't have. You run it before you push (README); CI runs its tests.
- **Details that matter:**
  - `az` is `az.cmd` on Windows, and cmd.exe reinterprets `( ) & | < > ^` and quotes. Graph filters such as
    `startswith(userPrincipalName,'txnwatch-')` go percent-encoded. Windows PowerShell's `EscapeDataString` leaves
    `( ) '` alone, so the script encodes them itself, and refuses an argument that still has one, as `Setup-Entra.ps1`
    does. A paged answer (`@odata.nextLink`, whose URL needs `&`) is reported as SKIPPED rather than looking complete.
  - git runs through `Process` with UTF-8 output, so the console's code page can't garble what it reads.
  - A file with a NUL byte in its first 8,000 bytes is skipped as binary, and the count is printed.

### POSTGRES_PASSWORD stays a published default: the rule behind it
- **The rule:** a value is either a **published development default**, documented as one and used for nothing real,
  or a **secret** that never appears in the repo. Never both.
- **`POSTGRES_PASSWORD` is the first kind:** it's in `.env.example` and `appsettings.Development.json` on purpose
  (M2), for a PostgreSQL on 127.0.0.1 that holds generated data, and production has no password at all (managed
  identity, M5). So `Test-NoSecrets.ps1` leaves it out, and its header says why: searching for it would only find the
  places that document it.
- **The Splunk values were both at once:** published in `.env.example` as "development values", and at the same time
  the live token and admin password of the running Splunk, copied into every `.env`. Mixing the two is what made the
  HEC token a problem ([follow-up](#follow-up-2026-12-08-both-values-rotated-after-the-m4-pre-push-sweep)). Now they
  are secrets: empty in `.env.example`, made per machine.
- **Simplification:** the dev default is still a password that works on any machine that copied it. That's fine for
  generated data on loopback and nowhere else.

### Verified and tested
- **Verified on 2026-12-08** (after the rotation): `-AllHistory`, 53 commits on every ref (local branches,
  `origin/main`, `origin/m3-splunk`), 15 values with `az` signed in: clean. The old Splunk values, searched the same
  way: added only in `1b28e8d` (`.env.example`). `2f8d7b5`, the rotation, shows them again as the lines its diff
  removes; that is the same old blob, not a new copy.
- **Tests:** `TestNoSecretsScriptTests` (8 per PowerShell host) run the real script against a throwaway git
  repository with fake values in each place a leak hides: a file, an older commit, a commit message, an untracked
  file, staged changes, a commit outside the branch, and an ignored file (which must not count). Fake user-secrets
  come through `APPDATA`, with a fake `.env` and the fake `az` that `SetupEntraScriptTests` uses (now
  `tests/TxnWatch.UnitTests/Scripts/FakeAz.ps1`, shared). No value, no value without dashes and no first 8 hex digits
  appear in any output. `ScriptSyntaxTests` parses every `.ps1` under `scripts/` in each host, so a syntax error such
  as `"... $EnvFile: ..."` (a drive-qualified variable) fails the suite instead of reaching the script's first user;
  its second test feeds it exactly that line.
- **Simplification:** it's run by hand, and it finds only the values it knows: a secret pasted in from somewhere
  else (another service's key) isn't one of them.

---

## Tests and CI

- **Size, counted honestly:** **646 test methods** (524 unit, 122 integration). Some are xUnit theories that run once
  per input, so they expand to **1,716 cases**. 600 of those cases come from just 10 methods that sweep 25 random seeds
  through the scenario builder; the case count mostly measures seeds, not separate behaviours. M2 ended at 247
  methods / 1,000 cases; M3 added 114 methods / 206 cases, most of them under `Observability/` (agent B, and
  commit 9's fixes and agent C's review). M4 added 285 methods / 510 cases: the API (114 unit methods, 113
  integration, mostly sub-agent B), the Entra manifest and scripts (33), the secrets sweep, a parse check for
  every script and a check of the fake `az` (11), the model's move to `TxnWatch.Persistence`
  with its review columns, and token and email masking.

  | Test class | Methods | Cases | What it covers |
  |---|---:|---:|---|
  | **Rules (Domain)** | | | |
  | `LargeCashRuleTests` | 7 | 9 | $10,000.00 fires and $9,999.99 doesn't, for deposits and withdrawals; a $50,000 non-cash transaction doesn't; the alert's content |
  | `StructuringRuleTests` | 12 | 15 | fires on the 3rd in-band deposit, not the 2nd; band edges $7,999.99 / $8,000.00 / $9,999.99 / $10,000.00; 24 h inclusive vs 24 h + 1 tick; withdrawals don't count; the 4th fires again; later or wider history changes nothing; related ids oldest first |
  | `VelocityRuleTests` | 9 | 9 | 11 in 10 minutes fire, 10 don't; 10 minutes inclusive vs + 1 tick; any transaction type counts; the 12th fires again; later or wider history changes nothing |
  | `HighRiskCountryRuleTests` | 6 | 15 | listed vs unlisted countries; the list is configuration; invalid lists rejected |
  | `AmlRuleEngineTests` | 13 | 13 | the four rule ids and the 24 h look-back; guards (the current transaction in its own history, another account's history); wider history gives the same alerts; replays: structuring fires only on the 3rd, velocity on the 11th and 12th, accounts never combine |
  | `TransactionTests` | 10 | 21 | constructor guards (id, account, amount, currency, country, UTC offset, enums) and `IsCash` |
  | **Scenarios and generator** | | | |
  | `ScenarioRuleTests` | 1 | 200 | 8 scenarios × 25 seeds through the real engine, replayed as the monitor does: each trigger fires exactly its own rule, on its last transaction; each near-miss fires nothing |
  | `ScenarioShapeTests` | 10 | 401 | the exact shape of each of the 8 scenarios in literals ($10,000.00, $9,999.99, 3/2 deposits, 11/10 payments; 8 methods × 25 seeds); common invariants (UTC, ascending `occurredAt`, scale 2, UUIDv7; 8 × 25); same seed gives the same amounts and times (1) |
  | `ScenarioCatalogTests` | 6 | 6 | 8 entries, unique names matching the `ScenarioNames` constants, lookup by name |
  | `BaselineTrafficTests` | 4 | 6 | normal traffic fires no rule in the real engine (3 seeds × 20,000 transactions); stays inside its limits; never a 6th transaction within 10 minutes; throws rather than exceed the cap when every account is full |
  | `TrafficSourceTests` | 4 | 4 | a seed repeats a run, different seeds differ, zero rates give only normal traffic, injected batches use `INJ-` accounts |
  | `ScenarioAccountIdsTests` | 6 | 6 | `DEMO-`/`INJ-` prefixes, no duplicates in 10,000, never shaped like `ACC-` ids, zero padding |
  | `BrokenMessageCatalogTests` | 8 | 13 | the four broken messages, each rejected by the **monitor's own parser** with its expected reason; the overflow passes parsing; names never collide with AML scenarios |
  | `GeneratorOptionsValidatorTests` | 11 | 11 | appsettings values pass; accounts vs. rate at the exact boundary; bad countries, rates, injection keys and flush timeout each fail naming the setting |
  | `CommandLineTests` | 5 | 5 | splitting `demo` arguments from host overrides |
  | `TransactionEventMapperTests` | 7 | 13 | every Domain enum member maps to the same-named wire member, the enum counts match, every field is copied, `schemaVersion` 1 |
  | **Contract and Kafka plumbing** | | | |
  | `TransactionEventContractTests` | 7 | 16 | golden file byte for byte and read back; `0.3` stays `0.3`; amount digits and scale round-trip (3); unknown fields ignored; offsets normalised to UTC; 8 invalid messages rejected |
  | `SchemaVersionPeekTests` | 2 | 14 | finds the top-level `schemaVersion` even in a renamed v2 shape or a message truncated after it; a nested one, a string or fraction, or broken JSON before it give "not found" |
  | `TraceContextTests` | 11 | 15 | `traceparent` inject → extract gives back the activity's context; no activity → no header; missing or garbled → false; repeated headers: the last one wins, whether it's the valid one or not; `tracestate` travels too |
  | `HeaderExtensionsTests` | 3 | 3 | `GetLastString`: a repeated header gives the last value; missing header or no headers → null |
  | **Monitor** | | | |
  | `MessageParserTests` | 10 | 29 | the classification table: empty body, truncated JSON, unsupported `schemaVersion`, Domain violations, more than 2 decimals (by value: `9999.990` passes), key ≠ `accountId`, missing key; the generator's output round-trips |
  | `MonitorTransactionMapperTests` | 5 | 11 | every wire enum member maps to a Domain member; every field is copied |
  | `FailureClassifierTests` | 5 | 36 | SQLSTATE classes → transient, environment or message failure (server-side timeouts 57014 and 55P03 transient, 25006 read-only the environment); connection-level exceptions; causes found inside `AggregateException` |
  | `TransactionProcessorTests` | 6 | 12 | the redelivery comparison (a scale-only amount difference isn't one; a changed field is named); microsecond normalisation |
  | `DeadLetterMessageTests` | 7 | 7 | original key, value and headers byte for byte and first; each `x-dlq-*` header once; truncation; UTC failed-at; no copied timestamp |
  | `OutageBackoffTests` | 5 | 14 | doubling up to the cap, ±20% jitter, never above the cap, invalid bounds rejected |
  | `MonitorConsumerTests` | 14 | 20 | consumer configuration per protocol (no client-side group settings with KIP-848; cooperative-sticky and session timeout with Classic; static membership; manual offset store, commit every 5 s); only settled outcomes store an offset; log formats, one line even when PostgreSQL adds a DETAIL; counters |
  | `MonitorOptionsValidatorTests` | 17 | 26 | every monitor setting's limits, each failure naming the setting |
  | `AppSettingsTests` | 3 | 3 | the high-risk list is the same in both apps; the monitor's appsettings bind and validate; no connection string in the base appsettings |
  | `ReportBuilderTests` | 17 | 20 | every check passes on healthy input and fails on its own failure (a duplicate alert, a missed or doubled batch, the wrong rule, an alert on a near-miss, a committed message missing everywhere); lag; DLQ duplicates count once; the printout |
  | `ReportDataSourceTests` | 3 | 3 | a partition the group never committed on is `none` with lag from the low watermark; a committed offset of 0 stays 0 |
  | `MonitorCommandLineTests` | 5 | 6 | `report` vs the monitor; host overrides; unexpected words |
  | **Persistence (M4: the model moved here from the Monitor)** | | | |
  | `TxnWatchModelTests` | 10 | 17 | (was `MonitorModelTests`) snake_case names everywhere; `numeric(18,2)`; enums as strings; one alert per transaction and rule; nullable `varchar(32)` `trace_id` columns without an index; the review columns nullable with their sizes, the review check constraint and the queue index; no timestamp converter on PostgreSQL; migrations match the model |
  | `SqliteModelTests` | 4 | 4 | on SQLite every `DateTimeOffset` is stored as UTC ticks; timestamps round-trip to the microsecond and compare by instant; the review check constraint refuses a half-closed alert and accepts a close without a name |
  | `DatabaseOptionsValidatorTests` | 3 | 5 | connection string required and parseable; the error never echoes the password |
  | **Observability and tracing (M3)** | | | |
  | `AccountIdMaskingTests` | 22 | 71 | last 4 for a property named `AccountId` (any casing, commit 9) at any depth (structures, sequences, dictionary values), scalar or not; the pattern safety net for ids inside other text and dictionary keys; every id format the generator issues matches the pattern; nothing to mask → the same instance; the enricher through the real MEL → Serilog pipeline, scopes included (gate G8), with a control test that leaks without it |
  | `HecEventFormatterTests` | 12 | 12 | the HEC envelope byte for byte against a golden file; one JSON document per event; metadata and indexed fields; epoch seconds with milliseconds; EventName, EventId, TraceId, SpanId; no `MessageContext`, no template; no JSON quotes around a Guid in the message; property types kept; message and exception masked again |
  | `SplunkSinkSettingsTests` | 20 | 43 | on or off with a reason, never an exception: no Url (off, not a warning), not absolute, not https, no token, empty index or sourcetype, non-positive limits (`RequestTimeout` included), a `RequestTimeout` above 100 s, values that don't bind, a CA file that's missing or not a certificate; an absolute CA path whatever the content root, a relative one without an absolute content root, a path no file system accepts (commit 9); defaults and overrides bind |
  | `SplunkSinkNeverBlocksTests` | 3 | 5 | the real wiring against an HEC endpoint that hangs before TLS, one that hangs after it, and a closed port: 5,000 logging calls stay under 5 s in total and 2 s for the slowest (measured: milliseconds); shutdown with a hung endpoint ends within 2 × `RequestTimeout` + 3 s (commit 9) |
  | `RequestTimeoutHandlerTests` | 8 | 10 | no answer → `TimeoutException` after the timeout, naming only the host (never user info), the cancellation as inner exception; a body that never ends is inside the timeout; a body that breaks is a failure and its response is disposed; the caller's own cancellation stays a cancellation; an answer in time comes back with its body read; timeouts not positive or above 100 s refused; the sink's handler wraps the TLS handler and caps its connect timeout (commit 9) |
  | `HecTlsAndMaskingTests` | 3 | 3 | against a local HTTPS endpoint: the dev CA's certificate for 127.0.0.1 is accepted; the same CA's certificate for another host is refused (`RemoteCertificateNameMismatch`, though the chain builds); the Splunk sink masks account ids with no enricher on the root logger, Debug events included, and leaves other sinks' events alone (commit 9) |
  | `CaChainPolicyTests` | 6 | 6 | an in-memory CA (gate G7): its leaf builds, an unrelated CA's doesn't, and the CA isn't trusted from the OS store either; `CustomRootTrust` with only that CA; no validation callback anywhere; the 5 s connect timeout |
  | `RateLimitedSelfLogTests` | 6 | 6 | one line per interval with the prefix, first line only, masked; then how many were suppressed; the counter starts over (fake clock) |
  | `AppSettingsSecretsTests` | 2 | 2 | no appsettings file in the repo holds a `Splunk:Token` |
  | `LogEventIdTests` | 8 | 29 | per `[LoggerMessage]` class: EventIds and names unique, ids positive; the events the Splunk app searches for keep their name and id; the rebalance events exist; the API's events in 4000–4099, Splunk logging's in the 9000s |
  | `TokenAndEmailMaskingTests` | 6 | 10 | (M4) a JWT, signed or `alg` none, becomes `[jwt redacted]` and an email `[email redacted]`, also together in one text; an object id stays readable; ordinary text is untouched |
  | `SplunkAppDriftTests` | 4 | 4 | every `EventName=…` in the app's SPL is a `[LoggerMessage]` method; every `index=` is `txnwatch`; the dashboard covers the events the brief names |
  | `TracingTests` | 10 | 10 | producer → consumer: one TraceId, the consumer span a child of the producer span; the sampled flag on the wire; no valid `traceparent` → a new root; Serilog's TraceId/SpanId come from the current activity (none without one); the message scope has no TraceId key; the console suffix |
  | **Entra setup (M4)** | | | |
  | `EntraManifestApiDriftTests` | 7 | 7 | the manifest and the API agree: scope and role names equal the API's constants; each test user gets a role the API knows; the redirect path is the docs page's; the port is `launchSettings.json`'s HTTPS port; the user-secrets id and keys are the API's |
  | `EntraGuideAndScriptDriftTests` | 7 | 65 | every manifest value appears verbatim in the portal guide, with the full redirect URI; the script reads the manifest and hard-codes no name from it (comments don't count); the manifest's shape; no ids or secrets in it |
  | `SetupEntraScriptTests` | 13 | 13 | the real script against a fake `az` that replays recorded Graph JSON (fake GUIDs): a correct setup checks clean and writes nothing, with or without `-Force`; an empty tenant is all MISSING; drift is reported and `-Check` writes nothing; one-item, many-item and empty lists read correctly (the 5.1 bug); `-Force` fixes what it read with well-formed bodies, never acts on an answer it couldn't read, and stops writing after the first; not signed in → preflight, exit 2; the client ids are printed |
  | `ShowTokenClaimsScriptTests` | 6 | 6 | the real script on test tokens: a reader's claims and the API's checks; the token is never printed; `Bearer …` and a whole token response are read; the audience is compared with the user secret and nothing else is read from it; a token the API refuses is explained; anything else is refused without being shown |
  | **Scripts (M4, before the push)** | | | |
  | `TestNoSecretsScriptTests` | 8 | 8 | the real `Test-NoSecrets.ps1` on a throwaway repository with fake values: found by label and place in a file, an older commit, a commit message (the reader's object ID from the fake `az`), an untracked file, staged changes, and by a GUID's first 8 hex digits; a commit outside the branch only with `-AllHistory`; an ignored file never; `POSTGRES_PASSWORD` not searched; an unlisted user-secret searched by its key name; no `az` sign-in → its values SKIPPED, exit 0; not a repository or a bad range → exit 2; no value, or part of one, in any output |
  | `ScriptSyntaxTests` | 2 | 2 | every `.ps1` under `scripts/` parses without errors; the check catches a drive-qualified variable in a string (`"$EnvFile: …"`) |
  | `FakeAzTests` | 1 | 1 | the fake `az` the script tests load: the `az` a script finds is the function, the first `az` program on PATH is a stub that exits 99, the real CLI gets an empty config folder, and git is still found ([lesson](#lesson-m4-ci-caught-a-windows-only-assumption-that-only-windows-had-tested)) |
  | **API (M4)** | | | |
  | `AuthorizationPolicyTests` | 5 | 23 | every policy requires the scope; a matrix of scope × roles: each user gets exactly what they grant; no identity, or one without an authentication type, gets nothing; the fallback policy is set |
  | `EntraOptionsTests` | 11 | 27 | ids must be real GUIDs (a placeholder fails with the setup hint, not echoed); the docs client id is required in Development only; the instance is an absolute https URL; the derived issuer and metadata URLs; every problem reported at once |
  | `ErrorHandlerTests` | 12 | 26 | how a binding failure becomes a field and a message: a bad query value, a missing parameter, an unmapped member ("who closed an alert and when come from your token and the clock"), malformed JSON → `body`; camelCase per segment; errors grouped by field |
  | `ListAlertsHandlerTests` | 11 | 13 | (SQLite) Open by default, newest first, ties broken by id so pages are stable; filters by status, rule, `from` (inclusive) and `to` (exclusive), compared by instant; paging and the total; closed alerts carry outcome and `closedAt` |
  | `GetAlertHandlerTests` | 8 | 10 | the alert and its transaction; the review after a close (a null name allowed), none while open; unknown → null; the Splunk link only with a URL and a TraceId |
  | `CloseAlertHandlerTests` | 9 | 9 | an open alert closes with every review field, the reviewer and the clock to the microsecond, the reason trimmed; unknown → NotFound; closed → AlreadyClosed with the stored who, when and outcome, nothing changed; twice: the first wins; only the named alert changes; no outcome or reason → throws rather than write a half-closed alert |
  | `ListAlertsValidatorTests` | 16 | 30 | status in the enum; page 1–10,000; page size 1 to the configured maximum; rule null or non-blank and ≤ 64 characters; `from` before `to` by instant; every mistake reported |
  | `CloseAlertValidatorTests` | 8 | 21 | outcome required and in the enum; reason 10–1,000 characters after trimming; blank is one message; both missing → both fields |
  | `ValidatingHandlersTests` | 10 | 10 | the query and command decorators: valid → the inner handler once; invalid → every failure from every validator and the inner handler never called; no validators → straight through |
  | `ReviewerTests` | 13 | 22 | oid and name from the token, never `preferred_username` or email; no or invalid oid → null; the name trimmed, blank → null, cut to the 200-character column without splitting a surrogate pair |
  | `SplunkSearchLinkTests` | 9 | 19 | the exact URL for a known trace; the base's scheme and path kept, a trailing slash trimmed; the 14-day retention equals the index's; the app and the saved search exist in the Splunk app; no URL or a malformed trace → null (the `\z` bug) |
  | `IdentityModelLoggingTests` | 2 | 2 | IdentityModel's `ShowPII` and `LogCompleteSecurityArtifact` are off |
  | **Unit total** | **513** | **1,522** | |
  | **Integration (Testcontainers)** | | | |
  | `KafkaRoundTripTests` | 1 | 1 | the generator's real producer against a real broker: one partition per account, production order, Java-compatible partitioning, the JSON round trip, both headers; `traceparent` is W3C and sampled, with a new TraceId per transaction |
  | `MonitorEndToEndTests` | 1 | 1 | the 8 scenarios and the 4 broken messages through the real monitor: exactly 4 alerts on the expected transactions and none on near-misses; each broken message in the DLQ once, with all 9 headers, its expected reason and attempt count, and its original bytes; report exit code 0. M3: every stored row has the TraceId its message carried, every alert its trigger's, and each DLQ record's `traceparent` leads back to the producer's trace |
  | `ReplayTests` | 3 | 3 | group reset to earliest → everything redelivered, nothing processed, rows and alert ids unchanged; the same transaction twice → `AlreadyProcessed`; the same id with a different amount → `Conflict`, stored row kept |
  | `DatabaseOutageTests` | 2 | 2 | PostgreSQL paused mid-stream → the monitor pauses, dead-letters nothing and commits nothing for 12 s; unpaused → all 60 transactions stored once, the 8 expected alerts, report exit code 0. And with two monitors: one leaves during the outage, the survivor keeps the moved partitions paused (newly assigned or rewound), then processes everything once |
  | `SplunkEndToEndTests` | 2 | 2 | laptop only (`TXNWATCH_SPLUNK_E2E=1`, otherwise skipped): an event through the real pipeline (MEL → Serilog → masking → HEC over verified TLS) is found by a REST search within 60 s, with the indexed `service`, EventName, Level, the activity's TraceId and SpanId, and a masked account id; the token is refused for `index=main` (400, code 7) and accepted for `txnwatch` |
  | **API (M4): `WebApplicationFactory`, fake Entra keys, real PostgreSQL** | | | |
  | `AuthenticationTests` | 11 | 25 | a valid token is accepted, so each failure is the token's fault; 12 broken kinds → 401 on every protected endpoint; clock skew both ways; a token in the query string isn't read; another scheme → 401; the challenge doesn't say which check failed, and the body never echoes the token |
  | `AuthorizationTests` | 12 | 23 | reader and reviewer both list and get; a reader's close is 403 whatever the body, and for an unknown alert 403, not 404, changing nothing; no role, an unknown role, no scope, app-only (roles, no scope) → 403; extra scopes are fine; a reviewer without a valid oid can't close (403); a reader without one can read |
  | `AlertsReadTests` | 18 | 34 | list defaults, filters, the page envelope, camelCase with enum names; `from`/`to` by instant; the maximum page size; 400s naming the field, every field at once; POST to the list → 405; get: alert, transaction, TraceId and link, a closed alert's review, no TraceId → no link; an unknown or non-GUID id → 404 |
  | `CloseAlertTests` | 21 | 36 | 200 with every review field in the row; no name claim still closes; 409 naming who and when (the same reviewer too), nothing changed; unknown or non-GUID id → 404; 400s listing missing or invalid fields, wrong types, an unmapped member such as `closedBy` (nothing set), malformed, empty, truncated or no body; reasons of 10 and 1,000 characters pass, 1,001 doesn't; wrong content type → 415; a bad body on a closed alert is 400 before the handler looks; many reviewers at once → exactly one 200, and 20 simultaneous pairs → one winner each; a closed alert leaves the open queue |
  | `EndpointPolicyTests` | 7 | 7 | the three alert endpoints exist; every endpoint outside the anonymous allowlist → 401 without a token and 403 without the scope; the anonymous endpoints are exactly the allowlist; the fallback policy is set on the built host; every handler is registered, scoped and behind its validating decorator |
  | `HealthTests` | 9 | 11 | probes are anonymous (even with a bad token) and not request-logged; live stays Healthy with the database down; ready → 503 without details when the database is unreachable or migrations are pending (the API doesn't migrate), Healthy once the Monitor has migrated; startup logs the latest migration, or warns with the fix |
  | `ApiOutageTests` | 2 | 2 | a database failure mid-request → 500 with no exception text outside Development, logged at Error without the password |
  | `DocsPageTests` | 7 | 9 | in Development the docs page, favicon and OpenAPI document are anonymous, the document describes the Entra sign-in for every alert operation, the API still needs a token, and a challenge says which check failed; outside Development the docs aren't there, not even for a signed-in user |
  | `ProductionConfigurationTests` | 7 | 8 | the resolved JwtBearer options have no static keys and fetch the tenant's metadata over HTTPS; `dotnet user-jwts` keys in configuration (present, so the test isn't vacuous) are ignored and its tokens refused; a placeholder Entra id stops startup |
  | `HostSetupTests` | 6 | 6 | the API's own content root and appsettings, not the Monitor's; no appsettings.Development.json in Testing; the Splunk sink off in every test host, whatever this machine's secrets hold; the API never applies migrations |
  | `ApiLoggingTests` | 10 | 10 | after a close, a 409, a 403 and a rejected token, no log event holds a token, its payload, a name, an email or the close reason; the request line carries the oid (not the name) and the TraceId, no query string or headers, and no oid when anonymous; `AlertClosed` carries the alert's TraceId and the reason's length; rejected tokens by failure type; a 400 is logged as a 400 at Information, without the exception or the input |
  | `RealEntraTokenTests` | 3 | 3 | optional, against your running API with real tokens (skipped without them): 401 without a token; the reader lists but can't close (403); the reviewer lists and passes authorization on a close of a random id (404), changing nothing |
  | **Total** | **646** | **1,716** | 5 of them skipped without their flag or tokens, as in CI |

- **Unit test design (xUnit v3, plain `Assert`):**
  - Rule tests assert **literal** thresholds, deliberately not `AmlThresholds`. If someone edits a constant, the
    generator and the rules can't drift together unnoticed.
  - Shape assertions use literals too, never the generator's own constants.
  - The monitor's logic is unit-tested without infrastructure where it can be: parsing and classification,
    failure classification by SQLSTATE, DLQ headers, backoff bounds, consumer configuration, options validation,
    the EF model (names, types, keys, pending migrations), and the report's math.
- **Integration tests (Testcontainers.Kafka and Testcontainers.PostgreSql 4.17; the 7 Kafka and Monitor tests and the
  API's 174 cases take about 2¼ minutes together, plus the 2 Splunk tests and the 3 real-token tests):**
  - They run the **same images as docker-compose**: the tags are read from the `x-kafka-image` and `x-postgres-image`
    anchors in `docker-compose.yml`, which the test project copies next to its assembly. The two can't drift, and
    there's no second copy of an image on a tight disk.
  - One Kafka and one PostgreSQL container for the whole run (an xUnit v3 assembly fixture). Each test creates its
    own topics, consumer group and database, so tests run in parallel without seeing each other's data. The outage
    tests pause a **private** PostgreSQL container each, so they can't freeze another test's database.
  - The monitor runs in-process with `Program`'s own registrations (`AddMonitor`, `AddMonitorWorker`), in
    Development, so it migrates its test database exactly as it does locally.
  - Writing them found two races, both in the test code (sub-agent B): topics created but not yet visible in the
    broker's metadata (the monitor, by design, stops on a missing topic), and a partition with no committed offset
    counted as −1. Both fixed; every full run since has passed (B's last 3, and mine for the commit).
- **API tests (M4, sub-agent B):**
  - **Unit:** the three handlers against SQLite in memory (the same model, with the SQLite-only timestamp converter), both
    validators, the decorators, the error handlers, the authorization policies as a matrix of scopes and roles, the
    Entra options, `Reviewer` and `SplunkSearchLink`.
  - **Integration:** `WebApplicationFactory` hosts the real `Program` in-process, against a real PostgreSQL container.
    Entra is replaced in one place only: the signing keys. A key pair is made up for each run and handed to JwtBearer
    in place of the tenant's published keys, and tests mint v2-shaped tokens with it, one knob per failure
    (another audience or its `api://` form, another tenant, a v1 issuer, expired beyond the skew, not yet valid, a
    forged key under the real `kid`, HS256, `alg` none, no `exp`, no `iss`, no `aud`; and, for authorization, no scope,
    no role, no oid). Audience, issuer, lifetime and algorithm checks stay the production ones, so every 401
    is the real validator saying no. Real Entra can't be signed into from a test (the test users have MFA).
  - **The real-token test** (`RealEntraTokenTests`, 3 tests) runs against the API you started, with the reader's and
    the reviewer's real tokens from environment variables. Without them it reports itself skipped, as in CI.
- **Script tests (M4):** `SetupEntraScriptTests`, `ShowTokenClaimsScriptTests`, `TestNoSecretsScriptTests`,
  `ScriptSyntaxTests` and `FakeAzTests` run the real PowerShell scripts (`Setup-Entra.ps1` and `Test-NoSecrets.ps1`
  against a fake `az` that replays recorded JSON with fake GUIDs) in every PowerShell they find: Windows PowerShell
  5.1 here (pwsh isn't installed), pwsh on ubuntu in CI, and 5.1 only in CI's Windows job
  (`TXNWATCH_SCRIPT_HOSTS=powershell`). They carry the trait `Category=Scripts` and share the xUnit collection
  `ScriptProcessTests`, which runs without parallelisation after everything else
  ([why](#lesson-m4-ci-caught-a-windows-only-assumption-that-only-windows-had-tested)).
- **The Splunk end-to-end tests use the running compose Splunk (a deliberate deviation from the brief, which asked
  for a test container):** a second Splunk would need another ~2 GB of RAM on a 16 GB laptop that already runs
  Kafka, Kafka UI, PostgreSQL and Splunk, and minutes to start. So the tests skip themselves unless
  `TXNWATCH_SPLUNK_E2E=1` is set, take `SPLUNK_PASSWORD` and `SPLUNK_HEC_TOKEN` from the environment or else the repo's
  `.env`, trust the dev CA in `docker/splunk/certs/`, and write a few events per run into `txnwatch` under `service=txnwatch-e2e-test`
  (the dashboard and saved searches don't count them). Splunk has no image small enough for CI, which is the other
  reason they don't run there.
- **No FluentAssertions:** v8+ is commercially licensed. License hygiene matters at a bank, and plain asserts are enough.
- **CI (`.github/workflows/ci.yml`):** on push to `main` and on PRs, two jobs. `build-and-test` on `ubuntu-latest`
  (free for public repos, Docker preinstalled, so the Testcontainers tests run too) runs restore → build (Release) →
  test. `script-tests-windows-powershell` on `windows-latest` (M4) builds the unit tests and runs only the script
  tests (trait `Category=Scripts`, 30 cases) under Windows PowerShell 5.1: no Docker, no integration tests. Least-privilege
  `contents: read`. Actions are **pinned to commit SHAs** with the version in a comment: a tag can be moved to
  malicious code, a SHA can't. Dependabot will keep them current in M7 (plan). CodeQL also waits for M7. The Splunk
  end-to-end tests report themselves skipped there.

### Lesson (M4): CI caught a Windows-only assumption that only Windows had tested
- **What happened:** M4's first CI run failed 6 unit tests on ubuntu (1,704 passed, 5 skipped). All six were
  `TestNoSecretsScriptTests` under pwsh, each printing "CANNOT RUN: git is not on PATH.". The Setup-Entra,
  Show-TokenClaims and syntax tests passed there.
- **Reproduced before fixing:** the unit tests in `mcr.microsoft.com/dotnet/sdk:10.0.404` (pwsh 7.6, git 2.43, no git
  identity, like a fresh runner), the repo mounted read-only and copied in. Without an `az`: 1,532 of 1,532 green.
  With a dummy `/usr/bin/az`, where GitHub's ubuntu runners have the Azure CLI: exactly the 6 CI failures, same
  message.
- **Cause:** not the script, but its test harness. `FakeAz.ps1` (the fake `az` that came from the Setup-Entra harness)
  removed every PATH folder holding an `az`, so the real CLI couldn't run. On Windows that folder is the Azure CLI's
  own. On the ubuntu runner it's `/usr/bin`, and git went with it. The Setup-Entra tests never start git;
  Test-NoSecrets is the first script test that does. The script itself had no Windows-only assumption: git through
  `Process`, `[IO.Path]::PathSeparator`, `APPDATA` or else `~/.microsoft/usersecrets`.
- **Fix:** the same protection by other means. A stub `az` that exits 99 goes first on PATH (`az.cmd` on Windows, an
  executable `az` elsewhere), the `az` function still answers, the real CLI gets an empty config folder, and nothing
  is removed from PATH. `FakeAzTests` checks it in each host. Both layouts in the container: 1,533 of 1,533.
- **The other half: Windows PowerShell 5.1 in CI.** CI ran the scripts only in pwsh 7, while they're used in Windows
  PowerShell 5.1, where most of M4's script bugs came from: one-item Graph lists, the BOM `Set-SplunkDevSecrets.ps1`
  piped to `dotnet user-secrets`, and `"$EnvFile:"`. So a second job, `script-tests-windows-powershell` on
  `windows-latest`, runs the 30 script tests under 5.1 and nothing else (no Docker). `TXNWATCH_SCRIPT_HOSTS=powershell`
  makes 5.1 the only host. A host it names that isn't installed fails every script test instead of skipping them:
  checked here by naming pwsh. The ubuntu job is unchanged.
- **Found on the way:** after the fix, the full unit run on this laptop failed
  `HecTlsAndMaskingTests.ACertificateFromTheTrustedCa_IssuedForAnotherHost_IsRefused` 5 runs in a row, and
  `SplunkSinkNeverBlocksTests.Shutdown_IsBounded_WhenTheHecEndpointHangs(TlsHandshake)` once. The TLS handshake
  outlasted the sink's 5-second connect timeout, so the expected name-mismatch refusal became a timeout. It passed
  alone (4 of 4) and with the script tests left out (3 of 3), so the cause is the load the script tests bring: about
  25 Windows PowerShell processes and dozens of git processes within seconds. Which resource ran out (CPU, or thread
  pool threads held by `Process.Start`) wasn't established. The script tests now share the xUnit collection
  `ScriptProcessTests`, without parallelisation, which xUnit runs after every parallel test: 3 of 3 full runs green,
  and no assertion changed. Cost: the unit run takes about 43 s instead of 24 s.
- **The lesson:** the test environment is code too, and it carried the assumption (az has a folder of its own). Run
  script tests where the scripts run (Windows PowerShell 5.1) and where CI runs (pwsh on Linux). A Linux container
  reproduces the CI job in minutes, which beats reading its log. And tests that start many processes can break
  timing-sensitive ones in the same run, so they run apart.
- **Simplification:** pwsh 7 on Windows isn't tested anywhere (not installed here; the Windows job runs 5.1 only).

---

## Verified on this machine

Windows 11, Docker Desktop 29.5.3, SDK 10.0.404.

**Milestone 1**, on 2026-12-01; the last four rows re-checked on 2026-12-02 after the switch to `127.0.0.1`:

| Check | Result |
|---|---|
| `docker compose up -d` / `ps -a` | kafka `healthy`; kafka-init `Exited (0)`, created both topics; on re-run, the `--if-not-exists` path still exited 0 |
| Kafka UI | `transactions` 3 partitions RF 1, `transactions.dlq` 1 partition; `__consumer_offsets` (internal, `IN`) after the first consumer group |
| Generator | messages on all 3 partitions (e.g. 247 / 276 / 254) |
| Key affinity | 777 messages read back, 0 keys on more than one partition; a velocity demo's 11 messages were on partition 2, offsets 258–268 in order |
| Message | `schemaVersion` 1, `"amount":10000.00`, `occurredAt` ending in `Z`, headers `traceparent` + `x-demo-scenario` |
| Demo | all 8 scenarios print AccountId, TransactionIds, partition, offset; exit code 0 |
| Broker stop/start | errors logged, no crash; 115 messages buffered during a 28 s outage, all delivered after restart |
| Ctrl+C | `Flushing 0 in-flight messages` → `Produced 163, delivered 163, failed 0, undelivered 0` |
| Ports | `Get-NetTCPConnection`: Docker listens on `127.0.0.1:9092` and `127.0.0.1:8081` (from `.env`) only |
| Generator start | `BootstrapServers 127.0.0.1:9092`: no IPv6 errors, topic found in ~0.1 s, 67 delivered in a 14 s run |
| Invalid config | `--Generator:NumberOfAccounts 1199` at 5 msg/s: exit code 1, message names `NumberOfAccounts` and the 1,200 minimum |

**Milestone 2**, on 2026-12-02:

| Check | Result |
|---|---|
| Stack | kafka and postgres `healthy`, kafka-init `Exited (0)`, kafka-ui up |
| Ports | `Get-NetTCPConnection -State Listen`: `com.docker.backend` on `127.0.0.1:9092`, `127.0.0.1:8081` and `127.0.0.1:5435` only |
| Monitor start | `Database ready (Development): 1 migrations applied`; `Assigned +[0,1,2], now owns [0,1,2]` |
| `demo all` → report | 4 alerts, one per pattern, on the expected trigger transactions; 0 on the 4 near-misses; exit code 0 |
| Stream, ~6 minutes in two runs → report | over everything in the topic by then (the stream plus earlier demos): 1,426 messages; 24 of 24 trigger batches detected exactly once; 0 alerts on 1,302 normal-traffic messages and on 54 near-miss messages in 23 batches; 0 duplicates; exit code 0 |
| Crash test (`Stop-Process -Name TxnWatch.Monitor -Force` mid-stream) | restart waited 44 s for the session timeout, then `redelivered 16`, all skipped; report: all 5 checks pass, committed offsets reconciled against 1,426 messages |
| Unplanned reboot mid-stream (monitor, Kafka and PostgreSQL all killed) | Kafka kept every acknowledged message; committed offsets trailed the database by 6 messages; restart skipped exactly those 6; report: all 5 checks pass |
| 2 monitors, KIP-848 | partitions split [0,1] + [2] about 5 s after the second joined; Ctrl+C on one → the survivor owned [0,1,2] 1.4 s later; 4 alerts across both, none twice |
| 2 monitors, Classic cooperative-sticky | two rounds, 3 s apart, only partition 0 moved; Ctrl+C on one → survivor owned [0,1,2] 2 s later |
| `demo broken` | 4 DLQ records with the expected reasons and all 9 headers; overflow failed attempts 1 and 2, then `ProcessingFailed after 3 attempt(s)`; the monitor kept going |
| `docker compose stop postgres` / `start` | `OUTAGE … Paused [0,1,2] and holding p0@4`, no DLQ records, lag grew; after start `Outage over: p0@4 processed after 00:00:37.99. Resumed [0,1,2]`; report 0 duplicates, nothing missing |
| Offset reset to earliest (replay) | `redelivered 42`, 0 new rows, alerts unchanged |
| Report, sources down | wrong Kafka port → exit 2; wrong PostgreSQL port → exit 2; `report extra` → usage, exit 1 |
| `dotnet test` | after the review fixes: 1,000 of 1,000 passed (993 unit cases, 7 integration tests; the integration suite took 88 s); build with 0 warnings |

**Milestone 3**, on 2026-12-05 (MST; Splunk's clock says 2026-12-06 UTC), Splunk 10.6.2 on its trial licence:

| Check | Result |
|---|---|
| `docker compose --profile splunk up -d` | `splunk` healthy, `splunk-certs` and `splunk-init` Exited (0); first start on new volumes 10.5 min, a restart about 2–3 min; plain `docker compose up -d` still starts only Kafka and PostgreSQL |
| Ports | `Get-NetTCPConnection`: 8000, 8088 and 8089 on `127.0.0.1` only |
| TLS | `curl.exe --cacert`: 8088 → 200, 8089 → 401 (no credentials), `ssl_verify_result` 0; without the CA, exit 60 |
| Token | `btool` (as `-u splunk`): limited to `txnwatch`; `"index":"main"` → HTTP 400, code 7; `main` has 0 events |
| Both programs in Splunk | `stats count by service`: generator and monitor, from the first run |
| Follow a trace | `demo all`: 30 of 30 traces span both programs; the 4 alerts sit on the 4 TraceIds the demo marks `<- alert`; the saved search, given an alert's `trace_id` from PostgreSQL, returns TransactionProduced → TransactionProcessed → AlertRaised in time order |
| `demo broken` | 4 `DeadLettered`, each with the producer's TraceId; `broken-overflow` shows 3 attempt spans in one trace; the DLQ alert fired once (Triggered Alerts, over REST) |
| Dashboard | all 9 panel queries run without errors over REST; the outage (18 s PostgreSQL stop) and redelivery (16 after a hard kill) panels are populated. **Not checked visually in a browser** |
| Masking | the masking check returns 0; positive control: 320 masked values across 127 accounts |
| Splunk outage, run A (2 min, defaults) | 0 of 1,591 events lost per program; index lag max 220.5 s; both programs kept their rate |
| Splunk outage, run B (3 min, `RetryTimeLimit` 1 min) | monitor: 403 of 1,054 lost, all from the first ~80 s; generator, stopped during the outage: 934 of 1,054 lost; shutdown under 7 s |
| Monitor slowdown during Splunk restarts | 3 controlled trials plus Splunk's own I/O records: disk stalls after dirty starts, not CPU, not the sink ([entry](#logging-must-never-slow-the-monitor-the-run-a-slowdown-investigated)) |
| `trace_id` in PostgreSQL | new rows and alerts carry the TraceId the demo printed; older rows stay null; at the end: 17,907 of 19,508 transactions and 187 of 221 alerts with a trace_id, all distinct |
| Free licence (throwaway container) | HEC ingests; the DLQ search runs every minute but no alert fires; remote REST logins refused (401), so `splunk-init` can't provision under Free. Container and volume removed afterwards |
| Cheat sheet | all 10 queries and the bonus run against the index |
| Volume | 791 bytes per message at Debug (~352 MB a day at 5 msg/s); licence use for the whole of 2026-12-06 (UTC): 10,723,206 bytes (10.2 MiB) of the 500 MB quota, no licence messages |
| RAM, everything running | Splunk 1.38 GiB / 2 GiB, Kafka 521 MiB, Kafka UI 360 MiB, PostgreSQL 53 MiB; monitor 99 MB and generator 59 MB working set. At the end of commit 9, minutes after a restart and during the test run: Splunk 1.67 GiB |
| Review fixes (commit 9) | the CA key moved out of Splunk's mount (inside the container `/opt/txnwatch-certs` holds the two certificates only; same CA); the alert's 6-minute window read back over REST after a reload; telemetry off per `btool`; a trusted certificate for another host refused (`HecTlsAndMaskingTests`) |
| `dotnet test` | end of M3 (commit 9), 1,206 cases: with `TXNWATCH_SPLUNK_E2E=1` and the compose Splunk, 1,206 passed; without it, 1,204 passed and the 2 Splunk tests skipped. An earlier full run failed once: `DatabaseOutageTests.PostgresPaused…` timed out after 90 s waiting for the monitor to report its pause (its database retries had started, then nothing for 90 s), while Splunk was starting and 1.6 GB of build output was being deleted on the same disk. The class passed alone right after (2 of 2), and so did both full runs above. Cause not established |


**Milestone 4**, on 2026-12-07 and 2026-12-08. The Entra rows and the reviewer's checks are the user's (gate G2),
against their real directory and their running API; the rest are mine:

| Check | Result |
|---|---|
| `Setup-Entra.ps1 -Check` (user) | exit code 0, 25 OK, 0 warnings, after the Windows PowerShell 5.1 fix ([entry](#the-first-real--check-was-wrong-on-windows-powershell-51-fixed-regression-tested)); the same again after the G4 test |
| `-Check`, not signed in | an empty `AZURE_CONFIG_DIR` → `PREFLIGHT FAILED: not logged in…`, exit code 2, nothing read or written |
| Both scripts on Windows PowerShell 5.1 | parse with 0 errors; their tests run the real scripts |
| Sign-in through the docs page (user) | `txnwatch-reader` signed in; `GET /alerts` → 200 |
| The reader's token, decoded locally (user, gate G3) | `aud` = the API's client id; `iss` = `https://login.microsoftonline.com/<tenant>/v2.0`; `scp` = `Alerts.Access`; `roles` = `[Alerts.Reader]`; `oid`, `tid`; `ver` 2.0; `name` present (the docs client asks for `profile`) |
| "Assignment required" (user, gate G4) | the Global Administrator, unassigned: a token without `roles`, then 403 problem+json from the API; `txnwatch-reader`, unassigned for the test: AADSTS50105 at sign-in ([entry](#assignment-required)) |
| Migration `AddAlertReview` | `\d alerts`: the six review columns, `ck_alerts_review_fields`, `ix_alerts_status_created_at`; the API logs `Database schema ready: 3 migrations applied, latest 20261207172339_AddAlertReview` |
| The final build, anonymous (port 7244, Development, beside the user's own API on 7243) | `/health/live` and `/health/ready` → 200 `Healthy`, not request-logged; `GET /alerts`, `GET /alerts/{id}`, an unknown path and a `POST …/close` with a bad body → 401 problem+json with `WWW-Authenticate: Bearer` and a `traceId`; `/favicon.ico` → 204; the docs page and the OpenAPI document → 200; request lines at Information |
| Final check (sub-agent C, fresh, changed nothing) | its own build and test run: the same 1,705 / 1,700 / 5 skipped, 0 warnings; its API on port 7245 answered as above; `-Check` without a login → exit 2; no `Migrate` in the API; no token, email or test name in its logs; the user-secrets' Entra ids in no tracked file or commit; every per-class count matches the source; no broken anchors. No must-fix gaps. Fixed in commit 8: the guide's check step ran `dotnet user-secrets list`, which also prints M3's HEC token (now filtered to `Entra:`); the README said only the probes answer without a token (in Development the docs page does too); the user-facing guide and script referred to "the plan"; a broken code span here |
| A reviewer's close with a real token (user, 2026-12-08) | `txnwatch-reviewer` closed an open alert: 200, and the alert's row has its review filled in |
| A second close of the same alert (user, 2026-12-08) | 409 problem+json naming the first close's `closedBy`, `closedAt` and `outcome`. A cosmetic difference, left as is: the `detail` text shows `closedAt` with 7 fraction digits (.NET's round-trip "O" format) and the `closedAt` field with 6 (PostgreSQL stores microseconds). Same instant |
| The reviewer's token, decoded locally (user, 2026-12-08) | `Show-TokenClaims.ps1`: `roles` = `[Alerts.Reviewer]` |
| Pre-push sweep (2026-12-08) | the HEC token from M3 found in `.env.example` (public since `1b28e8d`): both Splunk values rotated, 11 of 11 checks ([follow-up](#follow-up-2026-12-08-both-values-rotated-after-the-m4-pre-push-sweep)); then `Test-NoSecrets.ps1`, `main..m4-entra` and `-AllHistory`: clean ([entry](#verified-and-tested)) |
| **Not checked on this machine** | `RealEntraTokenTests` (needs the user's tokens in environment variables); the API's events in Splunk (Splunk wasn't running during the M4 checks: plan verification 5 skipped) |
| `dotnet test` | 1,705 cases at commit 8: 1,700 passed, 5 skipped (the 2 Splunk e2e tests and the 3 real-token tests), 0 warnings; unit 1,522 in about 16 s, integration 183 in about 2¼ minutes. At the end (2026-12-08, with the script tests): 1,715 cases, 1,710 passed, the same 5 skipped, 0 warnings; unit 1,532 in about 21 s, integration 183 in about 2¾ minutes. After the CI fix: 1,716 cases, 1,711 passed, the same 5 skipped, 0 failed; unit 1,533 in about 49 s (the script tests now run after the rest), integration 183 in about 2 minutes. The unit tests in the Linux SDK container (pwsh 7.6): 1,533 of 1,533, with and without an `az` in `/usr/bin` |

---

## Not built yet

Plans, in order. None of this exists in the repo today.
- **Left over from M2, on purpose:** a DLQ replay tool; a backfill job that re-runs changed rules over stored
  transactions; persisted attempt counts (so a process-crashing message can't loop forever); re-evaluation on late
  arrivals; currency conversion; case management on top of alerts; per-partition workers for throughput.
- **Left over from M3, on purpose:** the Splunk OpenTelemetry Collector between the apps and Splunk (a persistent
  queue, the `splunk_hec` exporter); exporting the spans (OTLP to an APM); HEC indexer acknowledgement; a keyed hash
  (HMAC) for account ids instead of last 4; alert actions (email, on-call); Splunk roles and users beyond `admin`;
  a Splunk cluster; committing the monitor's writes in batches.
- **Left over from M4, on purpose:** app-only (client-credentials) callers; role assignment through groups
  (Entra ID P1) and an access-review process; Conditional Access (P1); Continuous Access Evaluation; calling another
  API on the user's behalf (on-behalf-of, the point to switch to Microsoft.Identity.Web); keyset paging; API
  versioning; rate limiting; reopening an alert, and an append-only review history instead of the alert's own
  columns; ETag/If-Match; an OpenTelemetry span link from a close to the alert's trace; a least-privilege database
  role for the API; containerising the API. "Assignment required" on the docs app was weighed and left off
  ([entry](#assignment-required)).
- **M5:** Azure Container Apps, with managed-identity database access (no password). **M6:** kind. **M7:** CodeQL,
  Dependabot, and a pattern-based secret scanner in CI beside `Test-NoSecrets.ps1`.
