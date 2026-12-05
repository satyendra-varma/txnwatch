# Build notes

One entry per decision: **what**, **why**, and **Simplification** where this is not production-grade.
Milestones 1 and 2 are built. Anything said about M3–M7 is a plan, and is labelled as one.

M2 (2026-12-04): TxnWatch.Monitor (group aml-monitor) → PostgreSQL 18. 4 pure Domain rules over event-time windows; transaction row = inbox (INSERT … ON CONFLICT DO NOTHING) + UNIQUE (TransactionId, RuleId); offsets stored after the DB commit, auto-committed every 5 s and on handover. DLQ only for messages that can never succeed (9 error headers); DB outage → pause, never DLQ. Verified: hard kill, an accidental full reboot (6 redelivered, 0 duplicates), 2 monitors (KIP-848 and classic), DB stop/start. 247 test methods / 1,000 cases. Not exercised: a held message's partition revoked during an outage; lost partitions; two monitors migrating at the same instant. Simplifications: 1 broker, migrations at startup (Development only), dev password, DLQ is at-least-once, no DLQ replay tool.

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

### Project layout: Domain, Contracts, Kafka, Generator, Monitor
- **What:**
  - `TxnWatch.Domain`: Transaction, enums, `AmlThresholds`, and `Rules/` (`IRule`, the four rules, `AmlRuleEngine`,
    `Alert`). No dependencies.
  - `TxnWatch.Contracts`: the v1 wire contract; BCL only, **no Domain reference**, its own enums. M2 added the
    dead-letter header and reason names, the broken-message names, and `TryReadSchemaVersion`. No wire change.
  - `TxnWatch.Kafka`: the Confluent.Kafka plumbing both apps share: `KafkaProducerSettings` (acks=all,
    idempotence, `Murmur2Random`, no topic auto-creation), librdkafka log mapping, the startup topic probe, the
    serializer adapter, `TraceParent`, header helpers. The plan named the reader `GetString`; it is
    `GetLastString`, because Kafka headers can repeat a name and the name should say which one you get (the last,
    as Confluent's own `GetLastBytes` does).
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
- **What:** `*.sh text eol=lf`, and golden JSON files LF too.
- **Why:** On Windows, Git converts text to CRLF on checkout. `docker/kafka/create-topics.sh` runs inside a
  Linux container, and a CRLF script fails with `/bin/sh^M: bad interpreter`. The golden file is compared
  byte-for-byte, so it must not change between OSes.

### No MediatR / CQRS
- **Why:** The generator is a producer loop: tick, build a transaction, hand it to Kafka. The monitor is a consume
  loop with one handler. There's no request to dispatch and no pipeline behaviour to add. A mediator would be
  ceremony that hides the one thing worth reading.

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
- **Why:** 16 GB laptop, and Splunk joins in M3. Kafka needs little heap: it relies on the OS page cache for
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
  `127.0.0.1:${POSTGRES_PORT:-5432}`. The internal listener (29092) and the controller (9093) aren't published at all.
- **Why:** The broker is plaintext with no authentication, Kafka UI has no login and can produce and delete
  messages, and PostgreSQL has a development password. A short `"9092:9092"` binds on **all** interfaces, which
  would offer all three to anyone on the same network.
- **Verified:** `Get-NetTCPConnection -State Listen` shows Docker (`com.docker.backend`) listening on
  `127.0.0.1:9092`, `127.0.0.1:8081` and `127.0.0.1:5435` only (8081 and 5435 from `.env`; see Kafka UI and
  PostgreSQL below).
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
  transaction, because each one starts here with no upstream caller. The monitor parses it with the BCL's
  `ActivityContext.TryParse` and puts the trace id on every log line for that message. M3 will replace the
  hand-made value with a real `Activity` so one trace id follows a transaction through generator → Kafka →
  monitor → Splunk (plan).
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
  M3 adds a Splunk HEC sink without code changes (plan).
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
- **Per-message scope:** `Partition`, `Offset`, `AccountId`, `TransactionId`, `TraceId` (from `traceparent`) are
  structured properties on every log event while a message is handled. The console template renders them as a
  suffix, e.g. `[p1@27 DEMO-FF53E9DB2D tx 01a239fb-… trace a4d6dfb0…]`, via `{MessageContext:l}`. A message that
  doesn't parse shows what's known (position and key).
- Every 10 s: `Processed, redelivered, alerts, dead-lettered, paused`. In Development, `TxnWatch` logs at Debug, so
  each message also gets a `Processed: N alerts` line.
- **EF Core's command, connection, query and update logs and Polly's telemetry are set to Fatal.** During an outage
  they printed an Error with a full stack trace for every failed attempt. The monitor's own lines (`Database
  retry`, `OUTAGE`) say the same in one line each. To see EF's SQL while debugging, lower
  `Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command` to `Information`.
- Npgsql's error **DETAIL is redacted** by default ("Include Error Detail" is off), and it stays off: the detail
  can contain column values, i.e. customer data, which would end up in logs and DLQ headers.
- **One event, one line:** Npgsql puts that DETAIL after a blank line inside `PostgresException.Message`, which split
  the overflow demo's `Processing failed` and `Dead-lettered` lines over three console lines. Log text now joins
  lines with a space (`ExceptionText.OneLine`); the DLQ's `x-dlq-error-message` header keeps the message as it was.
  Found in the live demo run; matters for any line-based log shipper (Splunk in M3), which would split the event.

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

### EF Core 10 with Npgsql, one `DbContext` per unit of work
- **What:** `IDbContextFactory<MonitorDbContext>`; each processing attempt creates and disposes its own context.
- **Why:** a retry must start clean, without entities tracked by the failed try. A context per message is cheap.
- **Tables:**
  - `transactions`: `transaction_id` uuid primary key, `account_id`, `occurred_at` timestamptz, `amount`
    `numeric(18,2)`, `currency`, `type`, `channel`, `counterparty_country`, `demo_scenario` (report only),
    `source_partition`, `source_offset` (traceability back to the Kafka record), `processed_at`. Index
    `(account_id, occurred_at)` for the history query.
  - `alerts`: `id` uuid (v7) primary key, `transaction_id` (foreign key, delete restricted), `account_id`, `rule_id`,
    `reason`, `related_transaction_ids` uuid[], `status` (default `Open`), `created_at`, `closed_at`, `closed_by`.
    `UNIQUE (transaction_id, rule_id)`; index on `account_id`.
- **snake_case names** come from a small model-building convention, not an extra package; a test checks every
  table, column, key and index name. **Enums are stored as names**, for the same reason as on the wire: an integer
  means nothing to someone reading the table, and reordering a C# enum would silently change what stored rows mean.
- **`IDesignTimeDbContextFactory`**: `dotnet ef` builds the context directly instead of running `Program`, which
  would start a Kafka consumer just to add a migration.
- One migration, `InitialCreate`. A test fails if the model has changes no migration covers.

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

---

## Tests and CI

- **Size, counted honestly:** **247 test methods** (240 unit, 7 integration). Some are xUnit theories that run once
  per input, so they expand to **1,000 cases**. 600 of those cases come from just 10 methods that sweep 25 random seeds
  through the scenario builder; the case count mostly measures seeds, not separate behaviours.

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
  | `TraceParentTests`, `HeaderExtensionsTests` | 6 | 11 | W3C `traceparent` format and parsing; header helpers |
  | **Monitor** | | | |
  | `MessageParserTests` | 10 | 29 | the classification table: empty body, truncated JSON, unsupported `schemaVersion`, Domain violations, more than 2 decimals (by value: `9999.990` passes), key ≠ `accountId`, missing key; the generator's output round-trips |
  | `MonitorTransactionMapperTests` | 5 | 11 | every wire enum member maps to a Domain member; every field is copied |
  | `FailureClassifierTests` | 5 | 36 | SQLSTATE classes → transient, environment or message failure (server-side timeouts 57014 and 55P03 transient, 25006 read-only the environment); connection-level exceptions; causes found inside `AggregateException` |
  | `TransactionProcessorTests` | 6 | 12 | the redelivery comparison (a scale-only amount difference isn't one; a changed field is named); microsecond normalisation |
  | `DeadLetterMessageTests` | 7 | 7 | original key, value and headers byte for byte and first; each `x-dlq-*` header once; truncation; UTC failed-at; no copied timestamp |
  | `OutageBackoffTests` | 5 | 14 | doubling up to the cap, ±20% jitter, never above the cap, invalid bounds rejected |
  | `MonitorConsumerTests` | 14 | 20 | consumer configuration per protocol (no client-side group settings with KIP-848; cooperative-sticky and session timeout with Classic; static membership; manual offset store, commit every 5 s); only settled outcomes store an offset; log formats, one line even when PostgreSQL adds a DETAIL; counters |
  | `MonitorOptionsValidatorTests` | 17 | 26 | every monitor setting's limits, each failure naming the setting |
  | `DatabaseOptionsValidatorTests` | 3 | 5 | connection string required and parseable; the error never echoes the password |
  | `MonitorModelTests` | 6 | 13 | snake_case names everywhere; `numeric(18,2)`; enums as strings; one alert per transaction and rule; migrations match the model |
  | `AppSettingsTests` | 3 | 3 | the high-risk list is the same in both apps; the monitor's appsettings bind and validate; no connection string in the base appsettings |
  | `ReportBuilderTests` | 17 | 20 | every check passes on healthy input and fails on its own failure (a duplicate alert, a missed or doubled batch, the wrong rule, an alert on a near-miss, a committed message missing everywhere); lag; DLQ duplicates count once; the printout |
  | `ReportDataSourceTests` | 3 | 3 | a partition the group never committed on is `none` with lag from the low watermark; a committed offset of 0 stays 0 |
  | `MonitorCommandLineTests` | 5 | 6 | `report` vs the monitor; host overrides; unexpected words |
  | **Unit total** | **240** | **993** | |
  | **Integration (Testcontainers)** | | | |
  | `KafkaRoundTripTests` | 1 | 1 | the generator's real producer against a real broker: one partition per account, production order, Java-compatible partitioning, the JSON round trip, both headers |
  | `MonitorEndToEndTests` | 1 | 1 | the 8 scenarios and the 4 broken messages through the real monitor: exactly 4 alerts on the expected transactions and none on near-misses; each broken message in the DLQ once, with all 9 headers, its expected reason and attempt count, and its original bytes; report exit code 0 |
  | `ReplayTests` | 3 | 3 | group reset to earliest → everything redelivered, nothing processed, rows and alert ids unchanged; the same transaction twice → `AlreadyProcessed`; the same id with a different amount → `Conflict`, stored row kept |
  | `DatabaseOutageTests` | 2 | 2 | PostgreSQL paused mid-stream → the monitor pauses, dead-letters nothing and commits nothing for 12 s; unpaused → all 60 transactions stored once, the 8 expected alerts, report exit code 0. And with two monitors: one leaves during the outage, the survivor keeps the moved partitions paused (newly assigned or rewound), then processes everything once |
  | **Total** | **247** | **1,000** | |

- **Unit test design (xUnit v3, plain `Assert`):**
  - Rule tests assert **literal** thresholds, deliberately not `AmlThresholds`. If someone edits a constant, the
    generator and the rules can't drift together unnoticed.
  - Shape assertions use literals too, never the generator's own constants.
  - The monitor's logic is unit-tested without infrastructure where it can be: parsing and classification,
    failure classification by SQLSTATE, DLQ headers, backoff bounds, consumer configuration, options validation,
    the EF model (names, types, keys, pending migrations), and the report's math.
- **Integration tests (Testcontainers.Kafka and Testcontainers.PostgreSql 4.17; 7 tests, about 90 s):**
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
- **No FluentAssertions:** v8+ is commercially licensed. License hygiene matters at a bank, and plain asserts are enough.
- **CI (`.github/workflows/ci.yml`):** on push to `main` and on PRs, on `ubuntu-latest` (free for public repos, Docker
  preinstalled, so the Testcontainers tests run too). It runs restore → build (Release) → test. Least-privilege
  `contents: read`. Actions are **pinned to commit SHAs** with the version in a comment: a tag can be moved to
  malicious code, a SHA can't. Dependabot will keep them current in M7 (plan). CodeQL also waits for M7.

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

---

## Not built yet

Plans, in order. None of this exists in the repo today.
- **Left over from M2, on purpose:** a DLQ replay tool; a backfill job that re-runs changed rules over stored
  transactions; persisted attempt counts (so a process-crashing message can't loop forever); re-evaluation on late
  arrivals; currency conversion; case management on top of alerts; per-partition workers for throughput.
- **M3:** Serilog → Splunk HEC; a real `Activity` per transaction so one TraceId spans generator → monitor.
- **M4:** an API protected by Entra ID, including closing alerts. **M5:** Azure Container Apps, with managed-identity
  database access (no password). **M6:** kind. **M7:** CodeQL, Dependabot.
