# TxnWatch

A learning project: a .NET 10 back end that watches bank transactions for anti-money-laundering (AML)
patterns, built one milestone at a time. **All data is fake.** Nothing here touches a real bank,
real customers or real money.

**Milestone 1 (this one):** a local Kafka in Docker, and `TxnWatch.Generator`, a worker that produces fake
transactions to Kafka keyed by account, injects four AML patterns (and a near-miss for each) at a
configurable rate, and fires any of them on demand. The service that detects those patterns is
Milestone 2 and does not exist yet. See [BUILD_NOTES.md](BUILD_NOTES.md) for every design decision and
what each one simplifies.

```
 dotnet run (host)                         Docker (docker compose)
┌─────────────────────┐  127.0.0.1:9092  ┌───────────────────────────────┐
│ TxnWatch.Generator  │ ───────────────▶ │ kafka (KRaft, 1 node)         │
│  stream  ─┐         │  key = accountId │  ├─ transactions      3 parts │
│  demo    ─┴ producer│                  │  └─ transactions.dlq  1 part  │
└─────────────────────┘                  │ kafka-init (creates topics)   │
                                         │ kafka-ui  ◀── 127.0.0.1:8080  │
                                         └───────────────────────────────┘
```

## The four patterns

| Pattern | Fires when | Near-miss (must not fire) |
|---|---|---|
| Large cash | one cash transaction of $10,000.00 or more | one cash deposit of $9,999.99 |
| Structuring | 3+ cash deposits of $8,000–$9,999.99 on one account within 24 h (event time) | only 2 such deposits |
| Velocity | more than 10 transactions on one account within 10 minutes | exactly 10 |
| High-risk country | counterparty country on the configured list | the same kind of wire to a country not on it |

Normal traffic is engineered never to fire any of these, so every alert in M2 will come from an injected scenario.
That makes M2 measurable against an answer key, but it also means M2's alert numbers say nothing about real-world
false-positive rates. See [BUILD_NOTES](BUILD_NOTES.md#normal-traffic-is-engineered-never-to-trigger-a-rule).

## Prerequisites

- Windows, macOS or Linux with **Docker Desktop** (or Docker Engine with Compose v2).
- **.NET SDK 10.0.100 or later in the 10.0 line**. `global.json` selects it even if other SDKs are installed.
- About **1.4 GB of disk** for the two images (`apache/kafka:4.4.0` ≈ 705 MB, `kafbat/kafka-ui:v1.5.1` ≈ 619 MB),
  plus the Kafka data volume (bounded by 3-day retention).
- Free ports **9092** (Kafka) and **8080** (Kafka UI). If 8080 is taken, see [Port 8080 is busy](#port-8080-is-busy).

Both ports are published on `127.0.0.1` only, so the plaintext broker and the login-free UI aren't reachable from
your network.

## Run it (PowerShell)

Optional: if port 8080 is taken on your machine, create a local `.env` first. It moves Kafka UI to 8081, and it's
git-ignored:

```powershell
Copy-Item .env.example .env
```

Start Kafka, create the topics, start Kafka UI:

```powershell
docker compose up -d
```

Check it. `kafka` should be `healthy` and `kafka-init` should be `Exited (0)`:

```powershell
docker compose ps -a
```

Open Kafka UI at http://localhost:8080 (or http://localhost:8081 with the `.env` above). You should see `transactions` (3 partitions) and `transactions.dlq` (1 partition).

Run the generator. Ctrl+C stops it after flushing anything in flight:

```powershell
dotnet run --project src/TxnWatch.Generator
```

Fire one pattern on demand. It prints the AccountId and each TransactionId, partition and offset:

```powershell
dotnet run --project src/TxnWatch.Generator -- demo structuring
```

List the eight scenarios, or fire all of them:

```powershell
dotnet run --project src/TxnWatch.Generator -- demo list
```

```powershell
dotnet run --project src/TxnWatch.Generator -- demo all
```

Find a demo's messages in Kafka UI: **Topics → transactions → Messages**, type the AccountId (e.g. `DEMO-3F9A2C71B0`)
in **Search**. Every message for that account is on the same partition, in order. Expand one and open
**Headers** to see `traceparent` and `x-demo-scenario`.

Run all tests: 83 unit test methods plus one Testcontainers test that starts its own Kafka container. Theories run
some methods once per input (mostly 25 random seeds per scenario), so the runner reports 703 cases. What each test
class covers is in [BUILD_NOTES](BUILD_NOTES.md#tests-and-ci).

```powershell
dotnet test
```

See what the generator does when the broker disappears. It logs errors and keeps going; after the
restart it delivers what it buffered:

```powershell
docker compose stop kafka
```

```powershell
docker compose start kafka
```

Stop everything, keeping topics and messages:

```powershell
docker compose down
```

Stop everything and delete the Kafka data volume:

```powershell
docker compose down -v
```

## Configuration

`src/TxnWatch.Generator/appsettings.json`, section `Generator`. Any value can be overridden on the command
line, e.g. `dotnet run --project src/TxnWatch.Generator -- --Generator:MessagesPerSecond 20 --Generator:NumberOfAccounts 5000`.
Invalid values stop the app at startup with a list of what's wrong.

| Setting | Default | Meaning |
|---|---|---|
| `BootstrapServers` | `127.0.0.1:9092` | Kafka's host listener. `127.0.0.1`, not `localhost`: Windows resolves `localhost` to `::1` first ([why it matters](BUILD_NOTES.md#127001-not-localhost-windows-resolves-localhost-to-1-first)) |
| `Topic` | `transactions` | Must already exist: the app never creates topics |
| `MessagesPerSecond` | `5` | Average rate, including injected scenarios |
| `NumberOfAccounts` | `2000` | Normal-traffic accounts `ACC-000001`…; must be ≥ 240 × MessagesPerSecond so each stays at ≤ 5 transactions per 10 minutes ([how](BUILD_NOTES.md#how-at-most-5-per-account-per-10-minutes-is-enforced)) |
| `Currency` | `CAD` | ISO 4217 |
| `HighRiskCountries` | `KP`, `IR`, `MM` | ISO 3166-1 alpha-2; illustrative, not a compliance list |
| `InjectionRates` | 0.001–0.004 each | Per scenario name: probability that a generated item is that scenario |
| `RandomSeed` | none | Repeats a run's amounts, timings and choices (ids are always fresh) |
| `FlushTimeout` | `00:00:10` | How long shutdown waits for in-flight messages |

Per-message delivery logs (`Delivered … to partition … at offset …`) are at Debug level and shown in the
`Development` environment, which `dotnet run` uses via `launchSettings.json`.

## Layout

```
src/TxnWatch.Domain        Transaction, enums, AML thresholds. No dependencies.
src/TxnWatch.Contracts     The v1 wire contract: TransactionEvent JSON, topic and header names. BCL only.
src/TxnWatch.Generator     Worker + demo command: scenarios, normal traffic, Kafka producer.
tests/TxnWatch.UnitTests   Scenario shapes vs. a reference rule oracle, golden contract file, validation.
tests/TxnWatch.IntegrationTests   Testcontainers round-trip against a real broker.
docker-compose.yml, docker/kafka/create-topics.sh   Local Kafka, topic provisioning, Kafka UI.
.env.example               Local compose overrides (KAFKA_UI_PORT); copy to .env.
```

## Troubleshooting

### Port 8080 is busy

Another program (often a local web server) owns 8080, and `docker compose up` fails for `kafka-ui` with
"ports are not available". Either stop that program, or move Kafka UI to 8081 with the checked-in example
(`.env` itself is git-ignored, so edit the port there if 8081 is taken too):

```powershell
Copy-Item .env.example .env
```

```powershell
docker compose up -d
```

Kafka UI is then at http://localhost:8081.

### I see `__consumer_offsets` in Kafka UI

That is Kafka's own internal topic for consumer-group offsets. The broker creates it the first time any
consumer group asks for its coordinator (Kafka UI, `kafka-console-consumer`, later the M2 monitor). It is
labelled `IN` (internal). Untick **Show Internal Topics** to hide it. Application topics still only come
from `kafka-init`.

### A warning `Failed to acquire idempotence PID … Coordinator load in progress`

It appears once right after Kafka starts: the idempotent producer asks for a producer id while the broker
is still loading its transaction coordinator. The client retries by itself; nothing is lost.

## License

[MIT](LICENSE) © 2026 Satyendra Varma Nadimpalli
