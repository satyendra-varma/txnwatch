# Build notes

One entry per decision: **what**, **why**, and **Simplification** where this is not production-grade.
Only Milestone 1 is built. Anything said about M2–M7 is a plan, and is labelled as one.

- [Kafka for a RabbitMQ user](#kafka-for-a-rabbitmq-user)
- [Solution and build](#solution-and-build)
- [Docker and the broker](#docker-and-the-broker)
- [Message contract](#message-contract)
- [Producer](#producer)
- [Scenarios and traffic](#scenarios-and-traffic)
- [Generator app](#generator-app)
- [Tests and CI](#tests-and-ci)
- [Verified on this machine](#verified-on-this-machine)
- [Not built yet](#not-built-yet)

---

## Kafka for a RabbitMQ user

The one-sentence version: RabbitMQ is a **smart broker that routes and deletes messages**; Kafka is an
**append-only log that keeps messages and lets each consumer track its own position**.

| Concept | RabbitMQ (MassTransit) | Kafka | What it means for TxnWatch |
|---|---|---|---|
| Where messages live | Queues. A message is gone once acked. | **Partitions** of a topic: ordered, append-only logs. Messages stay until **retention** removes them, whether or not anyone read them. | `transactions` has 3 partitions. A consumer can re-read history (M2 can replay after a bug fix). |
| Progress tracking | Per-message **ack/nack**; the broker tracks delivery state. | Per-partition **offset**: "I've processed up to here". The consumer commits it (stored in the internal `__consumer_offsets` topic). No per-message ack. | M2 will commit offsets manually *after* writing to PostgreSQL. A crash before the commit means re-reading, so processing must be idempotent. |
| Routing | Exchanges + **routing keys** + bindings decide which queues get a copy. | The producer picks the topic; the **message key** picks the partition (`hash(key) % partitions`). No broker-side routing logic. | Key = `accountId`, so one account's transactions always go to one partition, in order. |
| Scaling consumers | **Competing consumers** on one queue; any consumer gets any message, so ordering across consumers is lost. | A **consumer group** splits a topic's partitions among its members: each partition goes to exactly one member at a time. Max parallelism = partition count. | M2's group `aml-monitor` can run up to 3 instances. Each account is still handled by one instance, in order. That's what per-account, stateful rules need. |
| Fan-out | One queue per subscriber, bound to an exchange. | Another consumer group on the same topic. Each group has its own offsets. | A future reporting service would just be a second group. No change to the producer. |
| Failed messages | Dead-letter exchange, configured on the broker. Redelivery is built in. | No broker-side DLQ. The consumer decides: retry, skip, or publish to a DLQ topic itself. | `transactions.dlq` exists now. M2 will publish poison messages to it. |
| Ordering | Per queue, until there are competing consumers or redeliveries. | Per partition, always. Nothing across partitions. | Ordering is guaranteed per account, which is all the rules need. |

---

## Solution and build

### Project layout: Domain, Contracts, Generator
- **What:** `TxnWatch.Domain` (Transaction, enums, `AmlThresholds`; no dependencies), `TxnWatch.Contracts`
  (the v1 wire contract; BCL only, **no Domain reference**, its own enums), `TxnWatch.Generator` (worker,
  scenarios, Kafka producer, demo command). The Generator maps Domain → Contracts with exhaustive `switch`
  expressions. No Monitor or Api projects yet.
- **Why:** M2's monitor needs the contract, not the generator. The wire format is a published language that
  must change slower than the domain model: if Contracts reused Domain's enums, renaming `Channel.Atm` would
  silently change `"channel":"ATM"` on the wire. With separate enums, a rename doesn't compile or fails the
  "every member maps" unit test and the golden-file test. Contracts doesn't reference Confluent.Kafka, so any
  reader can use it without pulling in librdkafka's native binaries. The Kafka plumbing (config, serializer
  adapter, error handling) stays in the Generator until M2's consumer shows what's really shared. Then it
  moves to a `TxnWatch.Kafka` project. That's a plan, not built.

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
- **Why:** A warning nobody fixes hides the next real one. The analyzers already caught two real issues while I
  built this: a culture-dependent log sink (CA1305) and a log argument computed even when the level was off (CA1873).
  Central versions mean one file to review and one file for Dependabot (M7). Source mapping stops a package from
  being pulled from an unexpected feed (dependency confusion).
- **Pinned on purpose:** Serilog's hosting packages track .NET majors. `Serilog.Extensions.Hosting` 11.x depends on
  `Microsoft.Extensions.*` **11.0.0**, so this net10.0 app stays on the 10.x line (10.0.0 / 10.0.1).
- Two analyzer rules are turned off, each with its reason in `.editorconfig`: CA2007 (`ConfigureAwait`; there's
  no SynchronizationContext in a generic host), and, in tests only, CA1707/CA1515 (test naming, test visibility).

### `.gitattributes`
- **What:** `*.sh text eol=lf`, and golden JSON files LF too.
- **Why:** On Windows, Git converts text to CRLF on checkout. `docker/kafka/create-topics.sh` runs inside a
  Linux container, and a CRLF script fails with `/bin/sh^M: bad interpreter`. The golden file is compared
  byte-for-byte, so it must not change between OSes.

### No MediatR / CQRS in the generator
- **Why:** It's a producer loop: tick, build a transaction, hand it to Kafka. There's no request to dispatch and
  no pipeline behaviour to add. A mediator would be ceremony that hides the one thing worth reading.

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
  The healthcheck CLI gets `-Xmx64m`.
- **Why:** 16 GB laptop, and Splunk joins in M3. Kafka needs little heap: it relies on the OS page cache for
  log data, which is why the container limit is well above the heap. The healthcheck runs a second JVM inside
  the container, and without its own small heap it would inherit the broker's 512 MB.

### Two listeners (the classic Kafka-in-Docker bug)
- **What:**

  | Listener | Binds | Advertised as | Used by |
  |---|---|---|---|
  | `INTERNAL` | `0.0.0.0:29092` | `kafka:29092` | other containers (kafka-init, kafka-ui, M2 monitor later) |
  | `EXTERNAL` | `0.0.0.0:9092` | `127.0.0.1:9092` | programs on the host (`dotnet run`) |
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
- **What:** The broker advertises `EXTERNAL://127.0.0.1:9092`, the generator's default `BootstrapServers` is
  `127.0.0.1:9092`, and compose has a single port binding for Kafka, `127.0.0.1:9092:9092`.
- **The problem:** Windows resolves `localhost` to `::1` (IPv6) *before* `127.0.0.1`, and librdkafka tries the
  addresses in that order. The port was only published on IPv4, so with `localhost` the first attempt went to
  `[::1]:9092` and failed. At every start, librdkafka logged two connection errors and lost about 2 s before it fell
  back to IPv4. Browsers hide this (they race both addresses); Kafka clients don't.
- **Rejected fix 1, also publish `[::1]:9092`:** my first attempt. It's fragile: on a machine with IPv6 disabled,
  Docker can't bind `[::1]` and `docker compose up` fails for `kafka`. The repo is public, so it has to start on
  machines I haven't seen.
- **Rejected fix 2, `BrokerAddressFamily = V4` in the producer:** it works, but only for this one client. Every
  other host-side client (M2's monitor under `dotnet run`, a Kafka CLI or Java client on the host) would need its own
  setting. A literal IPv4 address in `advertised.listeners` fixes it at the source: there's no name left to resolve.
- **Verified:** after the change, a generator start logs no IPv6 errors and finds the topic in about 0.1 s.
- **Caveat:** if you override `BootstrapServers` to `localhost:9092`, the *bootstrap* connection can still hit `::1`
  first. Every connection after it uses the advertised `127.0.0.1:9092`.

### Published ports are bound to `127.0.0.1` only
- **What:** Kafka `127.0.0.1:9092`, Kafka UI `127.0.0.1:${KAFKA_UI_PORT:-8080}`. The internal listener (29092) and
  the controller (9093) aren't published at all.
- **Why:** The broker is plaintext with no authentication, and Kafka UI has no login and can produce and delete
  messages. A short `"9092:9092"` binds on **all** interfaces, which would offer both to anyone on the same network.
- **Verified:** `Get-NetTCPConnection -State Listen` shows Docker listening on `127.0.0.1:9092` and
  `127.0.0.1:8081` only (8081 from `.env`, see Kafka UI below).
- **Not covered:** the Testcontainers integration test starts its own throwaway broker (and Testcontainers' Ryuk
  cleanup container) on random high ports. Docker publishes those on all interfaces (`::`), its default when no host
  IP is given. I watched them appear and disappear during a run: about 11 s, test data only. To change Docker's
  default for every container on a machine, set `"ip": "127.0.0.1"` in Docker Desktop → Settings → Docker Engine.

### Topics are provisioned, never auto-created
- **What:** `auto.create.topics.enable=false` on the broker, **and** `allow.auto.create.topics=false` on the producer.
  A one-shot `kafka-init` container (same image, so no second download) runs `docker/kafka/create-topics.sh` after
  the broker is healthy. The script uses `--create --if-not-exists`, then **checks the partition count** and exits 1
  if an existing topic has the wrong shape (`--if-not-exists` alone would silently accept it). Kafka UI starts
  only after `kafka-init` exits with code 0.
- **Why:** Topics have owners, partition counts, retention and ACLs. In a bank, a platform team or IaC (Terraform,
  Strimzi `KafkaTopic`, etc.) provisions them, not the application on first use. With auto-create on, a typo in a
  topic name would quietly create a new, empty topic. The generator would happily write to it while the monitor
  reads the real one. The generator also checks the topic at startup and **stops** if it's missing.
- `__consumer_offsets` is not an app topic. The broker creates it the first time any consumer group asks for a
  coordinator (Kafka UI, `kafka-console-consumer`, later M2). `auto.create.topics.enable` doesn't apply to
  internal topics.
- The broker warns that topic names mixing `.` and `_` can collide in metric names. These topics use only `.`.

### `transactions`: 3 partitions, 3-day retention, 6-hour segments
- **Partitions:** 3 lets M2 run up to 3 consumer instances and shows key distribution in Kafka UI. You can add
  partitions later, but never remove them. Adding them **remaps keys** (`hash % n` changes), which breaks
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
  M2 will send rejects to the DLQ (plan).
- **Simplification:** **Avro or Protobuf with a Schema Registry** is the production alternative. The registry
  enforces compatibility (BACKWARD/FORWARD/FULL) *at produce time*, payloads are smaller (binary, with a schema id
  instead of field names), and every team's consumers get generated types. JSON + `schemaVersion` relies on the
  golden test and discipline instead. It's chosen here for readability in Kafka UI and zero extra infrastructure.

### Field decisions
- **`amount` is `decimal`, never `double`.** `0.1 + 0.2` is `0.30000000000000004` in binary floating point. A unit
  test proves the JSON says `0.3`. Two decimal places are kept on the wire (`10000.00`, not `10000`).
  **Risk to note:** JSON numbers have arbitrary precision, but a consumer that parses them into a double (JavaScript, or a
  careless Java mapper) loses it. Common alternatives are amounts as strings or integer minor units (`amountMinor: 999999`).
- **`transactionId` is a UUIDv7** (`Guid.CreateVersion7()`): time-ordered, so as a PostgreSQL primary key (M2) new
  rows append to the index instead of splitting random pages. Note: .NET fills the bits after the millisecond
  timestamp randomly, so ids created in the same millisecond aren't ordered among themselves.
- **`occurredAt` is event time, in UTC, written with `Z`.** It's when the transaction happened, not when it was
  published or processed. M2's 24 h and 10 min windows must use it. Readers accept `+02:00` and normalize to
  UTC, but reject timestamps with no offset, whose meaning would depend on the reader's time zone.
- The Kafka **record timestamp** is left as `CreateTime` (publish time). Event time travels in the payload.
  Overwriting the record timestamp with `occurredAt` would mix two meanings, and time-based retention would treat
  back-dated events as older than they are.
- `currency` ISO 4217, `counterpartyCountry` ISO 3166-1 alpha-2. The Domain constructor enforces both,
  plus amount > 0, a UTC offset, a non-empty id and defined enum values.

### Headers
- **`traceparent`** (W3C Trace Context, `00-<32 hex trace id>-<16 hex span id>-01`): a new root trace per
  transaction, because each one starts here with no upstream caller. M3 will replace the hand-made value with a
  real `Activity` so one trace id follows a transaction through generator → Kafka → monitor → Splunk (plan).
- **`x-demo-scenario`** (`none`, `structuring`, `structuring-near-miss`, …): ground truth for measuring what M2
  catches (true positives, false positives on near-misses, misses). **The monitor must never use it for detection**,
  and the same goes for the `DEMO-`/`INJ-` account prefixes. A rule that reads the answer key isn't a rule. In
  production, no such header exists.

---

## Producer

### Key = `accountId`
- **Why:** Kafka orders messages per partition, and the key decides the partition. Keying by account puts all of
  one account's transactions on one partition, in production order. M2's rules are per-account and stateful
  (counting deposits in 24 h, transactions in 10 min), so one consumer instance sees all of an account's
  transactions, in order, without coordination.
- **Trade-off:** A single very busy account (a large business) is a **hot partition** that one consumer has to keep up
  with. Re-keying would break per-account order, so in production you'd see it in partition-lag metrics first.

### `Partitioner = Murmur2Random`
- **Why:** librdkafka's (and so Confluent.Kafka's) default partitioner is `consistent_random` (CRC32). The Java
  client hashes keys with **murmur2**. In a bank, Java and .NET services share topics. With different
  partitioners, the same account produced from both would land on two partitions, and per-account ordering is gone.
  `murmur2_random` = Java-compatible murmur2 for keyed messages, random for null keys.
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
  - It does nothing for consumers. M2 will commit offsets after writing to PostgreSQL, so a crash between the
    write and the commit re-processes messages (**at-least-once**). M2 must be idempotent itself, e.g. a unique
    constraint on `transactionId` and upsert or ignore duplicates (plan).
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

### Settings deliberately left at their defaults
`linger.ms` (5 ms), `batch.size`, `compression.type` (none), `message.timeout.ms` (5 min),
`max.in.flight.requests.per.connection` (5, the maximum idempotence allows while keeping order). Every setting
that *is* changed has a reason in `KafkaProducerConfig.cs` and above.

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
  the only correct basis.
- **Background, not built:** in Canada, FINTRAC's Large Cash Transaction Report covers $10,000+ in cash, either in a
  single transaction or in several within 24 consecutive hours (the "24-hour rule"). M2's large-cash rule only checks
  single transactions. Two $8,500 deposits (our structuring near-miss) would be reportable under the 24-hour rule.
  That's a good example of why rule definitions need compliance sign-off. Check current FINTRAC guidance before
  quoting any of this.
- **High-risk list:** default `KP, IR, MM` (the jurisdictions on FATF's "call for action" list when I wrote this).
  It's illustrative. Production loads a governed, versioned reference list.

### Scenario accounts are always new and never shared with normal traffic
- **What:** Normal traffic uses `ACC-000001…ACC-00N`. Every demo run uses a new `DEMO-xxxxxxxxxx`, and every
  scenario the stream injects uses a new `INJ-xxxxxxxxxx` (40 random bits from a v4 GUID). **Never seeded.**
- **Why:** If normal traffic reached a near-miss account, the velocity near-miss (exactly 10) would become 11 and
  fire. The test would then fail for the wrong reason. Running a demo twice must not add up across runs either
  (2 + 2 structuring deposits = 4).

### Normal traffic is engineered never to trigger a rule
- **Plainly:** the normal traffic (`ACC-` accounts) is built so that it **cannot** fire any of the four rules.
  Every alert M2 raises will come from an injected scenario. So M2's alert numbers only show whether it catches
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
- **Tested:** a reference implementation of the 4 rules runs over 20,000 normal transactions (3 seeds) and must
  find nothing.

### How "at most 5 per account per 10 minutes" is enforced
- **Mechanism:** `BaselineTraffic` keeps, for each normal account, a queue of the event times of its transactions in
  the last 10 minutes. To place a normal transaction it picks an account, drops timestamps *strictly* older than
  now − 10 min, and uses the account only if fewer than 5 remain (then records the new time). A transaction
  exactly 10 minutes old still counts, so the cap holds whichever boundary convention M2 picks.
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

---

## Tests and CI

- **Size, counted honestly:** **84 test methods** (83 unit, 1 integration). Some are xUnit theories that run once per
  input, so they expand to **703 cases**. 600 of those cases come from just 10 methods that sweep 25 random seeds
  through the scenario builder; the case count mostly measures seeds, not separate behaviours.

  | Test class | Methods | Cases | What it covers |
  |---|---:|---:|---|
  | `ScenarioRuleTests` | 1 | 200 | 8 scenarios × 25 seeds: each trigger fires exactly its own rule and each near-miss fires none, judged by the reference oracle |
  | `ScenarioShapeTests` | 10 | 401 | the exact shape of each of the 8 scenarios in literals ($10,000.00, $9,999.99, 3/2 deposits, 11/10 payments; 8 methods × 25 seeds); common invariants (UTC, ascending `occurredAt`, scale 2, UUIDv7; 8 × 25); same seed gives the same amounts and times (1) |
  | `ScenarioCatalogTests` | 6 | 6 | 8 entries, unique names matching the `ScenarioNames` constants, lookup by name |
  | `ReferenceAmlRulesTests` | 12 | 13 | the test-only oracle itself, at each boundary: $10,000.00 vs $9,999.99, cash vs non-cash, band edges, 24 h vs 25 h, 10 vs 11 in 10 min, listed vs unlisted country, accounts don't combine |
  | `BaselineTrafficTests` | 4 | 6 | normal traffic fires no rule (3 seeds × 20,000 transactions); stays inside its limits; never a 6th transaction within 10 minutes; throws rather than exceed the cap when every account is full |
  | `TrafficSourceTests` | 4 | 4 | a seed repeats a run, different seeds differ, zero rates give only normal traffic, injected batches use `INJ-` accounts |
  | `ScenarioAccountIdsTests` | 6 | 6 | `DEMO-`/`INJ-` prefixes, no duplicates in 10,000, never shaped like `ACC-` ids, zero padding |
  | `GeneratorOptionsValidatorTests` | 11 | 11 | appsettings values pass; accounts vs. rate at the exact boundary; bad countries, rates, injection keys and flush timeout each fail naming the setting |
  | `CommandLineTests` | 5 | 5 | splitting `demo` arguments from host overrides |
  | `TransactionEventMapperTests` | 7 | 13 | every Domain enum member maps to the same-named wire member, the enum counts match, every field is copied, `schemaVersion` 1 |
  | `TransactionEventContractTests` | 7 | 16 | golden file byte for byte and read back; `0.3` stays `0.3`; amount digits and scale round-trip (3); unknown fields ignored; offsets normalised to UTC; 8 invalid messages rejected |
  | `TransactionTests` (Domain) | 10 | 21 | constructor guards (id, account, amount, currency, country, UTC offset, enums) and `IsCash` |
  | `KafkaRoundTripTests` (integration) | 1 | 1 | a real broker, see below |
  | **Total** | **84** | **703** | |

- **Unit test design (xUnit v3, plain `Assert`):**
  - A test-only **reference oracle** implements the 4 rules with **literal** thresholds, deliberately not using
    `AmlThresholds`. If someone edits a constant, the generator and its tests can't drift together unnoticed.
  - Shape assertions use literals too, never the generator's own constants.
- **Integration test (Testcontainers.Kafka 4.17, one test):**
  - Runs the **same image as docker-compose**: it reads the tag from the `x-kafka-image` anchor in
    `docker-compose.yml`, which the test project copies next to its assembly. The two can't drift, and there's no
    second Kafka image on a tight disk. The module detects Apache images and configures KRaft itself.
  - Produces 20 messages for one account interleaved with 40 for 30 others, through the generator's real producer.
  - Asserts one partition per account, production order, Java-compatible partitioning, the JSON round-trip with
    `schemaVersion` 1, both headers, and unique `traceparent`s.
- **No FluentAssertions:** v8+ is commercially licensed. License hygiene matters at a bank, and plain asserts are enough.
- **CI (`.github/workflows/ci.yml`):** on push to `main` and on PRs, on `ubuntu-latest` (free for public repos, Docker
  preinstalled, so the Testcontainers test runs too). It runs restore → build (Release) → test. Least-privilege
  `contents: read`. Actions are **pinned to commit SHAs** with the version in a comment: a tag can be moved to
  malicious code, a SHA can't. Dependabot will keep them current in M7 (plan). CodeQL also waits for M7.

---

## Verified on this machine

Windows 11, Docker Desktop 29.5.3, SDK 10.0.404, on 2026-12-01; the last four rows re-checked on 2026-12-02 after the
switch to `127.0.0.1`:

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
| `dotnet test --solution TxnWatch.slnx -c Release` | 84 test methods, 703 cases once theories expand: all passed; Release build 0 warnings |

---

## Not built yet

Plans, in order. None of this exists in the repo today:
- **M2:** `TxnWatch.Monitor`, consumer group `aml-monitor`, the 4 rules over event-time windows, PostgreSQL via EF
  Core, manual offset commits after the DB write, idempotent on `transactionId`, poison messages to `transactions.dlq`.
  The shared Kafka code moves into `TxnWatch.Kafka`.
- **M3:** Serilog → Splunk HEC; a real `Activity` per transaction so one TraceId spans generator → monitor.
- **M4:** an API protected by Entra ID. **M5:** Azure Container Apps. **M6:** kind. **M7:** CodeQL, Dependabot.
