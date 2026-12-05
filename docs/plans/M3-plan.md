# TxnWatch M3: Serilog → Splunk via HEC, one TraceId end to end

## Context
M1 and M2 are on `main`: the generator produces to Kafka with a hand-made W3C `traceparent`, and the monitor reads it
into its log scope. Logs go to the console only. M3 sends both programs' logs to a local Splunk (Docker) through the
HTTP Event Collector (HEC). Splunk is configured entirely from files in the repo, with an index, a least-privilege HEC
token, saved searches, a dashboard and a DLQ alert. One real `System.Diagnostics.Activity` TraceId follows each
transaction: generator → Kafka → monitor → alert, DLQ record and database row.
Done = one Splunk search shows a single transaction's whole journey, generator to alert, in time order.
This is interview prep, so every Splunk concept gets a BUILD_NOTES entry that compares it with Seq.

Working rules (CLAUDE.md): branch `m3-splunk` from `main`, in this folder, no worktree. Commit locally; never push
or open PRs. Every port on 127.0.0.1. Pin versions (Directory.Packages.props, image tags). Shell scripts and Splunk
config use LF. Check S: free space before pulling (27.5 GB free on 2026-12-05; stop under 2 GB). Only touch
`txnwatch-*` containers and volumes. Sub-agents build with `--artifacts-path .artifacts/<agent>`; delete
`.artifacts/` at the end.

Workflow: this file is saved word for word to `docs/plans/M3-plan.md` and committed on `m3-splunk`. The build
happens in a fresh session from that file.

## Chosen variations (user's picks, 2026-12-05)
1. **HEC security: (d) private dev CA, verified TLS.** A one-shot container creates a local CA and one server
   certificate (SAN `IP:127.0.0.1`, `DNS:localhost`, `DNS:splunk`) in the git-ignored `docker/splunk/certs/`. HEC
   (8088) and splunkd's REST port (8089) both serve it. The apps trust only that CA:
   `SocketsHttpHandler.SslOptions.CertificateChainPolicy` = `X509ChainPolicy { TrustMode = CustomRootTrust, CustomTrustStore = { ca } }`.
   The hostname is checked and nothing is disabled. The CA is never added to the Windows store, so a leaked dev CA
   key can fool only TxnWatch. Without `TrustedCaFile`, the normal OS trust store applies, which is the production path
   (the bank's PKI). No code path turns certificate validation off.
   Rejected: (a) Splunk's default cert: its CA ships in every Splunk install, and its name doesn't match 127.0.0.1.
   (b) skipping checks in Development: a "disable validation" path in a bank repo. (c) plain HTTP: no TLS to show.
2. **Starting Splunk: (b) compose profile `splunk`.** `docker compose --profile splunk up -d`. Plain
   `docker compose up -d` stays the fast M1/M2 stack. `COMPOSE_PROFILES=splunk` in a personal `.env` makes it the
   default on one machine.
3. **Dashboard: (a) Dashboard Studio**, one view file (XML wrapper with a JSON definition, grid layout).
4. **Extra, per-transaction log level: keep Debug.** `TransactionProduced` and `TransactionProcessed` stay Debug.
   Development (which `dotnet run` uses) turns `TxnWatch` up to Debug, so the full journey is in Splunk locally.
   Production config sends only Information and above: alerts, DLQ, outages, rebalances, stats. BUILD_NOTES shows
   the volume arithmetic for both settings.

## User's notes on approval (2026-12-05, verbatim)
1. Keep user-secrets for the dev token. In BUILD_NOTES, say the secrets file lives in my Windows profile on C: (tiny) and that production uses Key Vault + managed identity (M5).
2. The throwaway Free-license Splunk: name it txnwatch-*, check S: free space before it starts, and remove the container and its volume afterwards.
3. Licence budget: keep every verification stream short and stay well under 500 MB/day. At the end, report today's licence usage from license_usage.log. Add a CLAUDE.md standing rule: don't leave the generator stream running with Splunk up (500 MB/day; repeated warnings block search).
4. The Splunk e2e test uses the running compose Splunk instead of starting its own container. Record that in BUILD_NOTES as a deliberate deviation from the brief (RAM).

Where each note lands: (1) Design → Token, and Docs → BUILD_NOTES; (2) Verification step 11; (3) Verification
(licence budget) and Docs → CLAUDE.md; (4) Tests → Splunk end-to-end, and Docs → BUILD_NOTES.

## Facts (Haiku agent, checked 2026-12-05; re-check pins at restore)
| Item | Fact | Status |
|---|---|---|
| Image | `splunk/splunk:10.6.2` = `latest` digest, updated 2026-11-19, 2,162,865,552 B compressed (amd64). Uncompressed size unknown: measure after the pull | verified; check for a newer 10.6.x first |
| Image env | `SPLUNK_START_ARGS=--accept-license`; `SPLUNK_GENERAL_TERMS=--accept-sgt-current-at-splunk-com` (required on 10.x); `SPLUNK_PASSWORD`; `default.yml` read from `/tmp/defaults/default.yml` | verified |
| splunk-ansible HEC | `SPLUNK_HEC_TOKEN` creates token `splunk_hec_token` over REST **without `index`/`indexes`** (`roles/splunk_common/tasks/set_as_hec_receiver.yml`), so it can't be limited to one index. M3 provisions its own token instead (splunk-init below) | verified |
| default.yml keys | `splunk.hec.{enable,ssl,port,token,cert,password}`, `splunk.ssl.{enable,cert,password,ca}` (splunkd 8089), `splunk.conf` (list of arbitrary .conf files) | verified (spec doc) |
| Image internals | `HEALTHCHECK` runs `/sbin/checkstate.sh` (`curl --insecure https://localhost:8089`, start-period 3m, interval 30s); `VOLUME /opt/splunk/etc, /opt/splunk/var`; curl present; openssl is bundled with Splunk (`splunk cmd openssl`) | verified, except openssl: check |
| inputs.conf | token stanza `index` = default index; `indexes` = allowed indexes. An event naming another index is rejected (HTTP 400, HEC code 7 "Incorrect index", per forum reports: the e2e test confirms it) | verified / to confirm |
| Licences | Free: 500 MB/day; **no alerting**; no login (straight in as admin); 3 warnings in 30 days block search. The 60-day trial does **not** convert by itself: you switch to Free; an expired trial allows admin login only. HEC under Free: **unverified** (the docs only say TCP/HTTP *forwarding* is unavailable) | verified, except HEC |
| Serilog.Sinks.Splunk | 5.2.0 (Serilog ≥ 4.2.0). `EventCollectorSink : IBatchedLogEventSink`. Options: `batchIntervalInSeconds`=2, `batchSizeLimit`=100, `queueLimit`, `messageHandler`, `jsonFormatter`. Posts to `services/collector/event` with `Authorization: Splunk <token>`. HTTP 400/403/405 → batch dropped + SelfLog; other failures throw → retried | verified |
| Serilog 4 batching | Bounded channel; `TryWrite` result ignored, so when full the **newest event is refused, silently** (oldest-first isn't supported). Retry backoff 5 s doubling to 1 min; a batch is dropped when its next retry would pass `RetryTimeLimit` (default 10 min); after 10 dropped batches in a row the whole queue is dropped. Failures → `SelfLog.FailureListener`. Dispose flushes; failures then drop. Defaults: BatchSize 1000, BufferingTime 2 s, QueueLimit 100,000 | verified (source) |
| Serilog + Activity | `Serilog.Extensions.Logging` fills `LogEvent.TraceId/SpanId` from `Activity.Current` on the MEL path. Console output templates render `{TraceId}`/`{SpanId}`. MEL scopes are added by a provider enricher (`AddPropertyIfAbsent`); their order relative to root enrichers is unverified, so a test proves masking covers scopes | verified / test |
| .NET | `DistributedContextPropagator.Current.Inject/ExtractTraceIdAndState`; `ActivitySource.StartActivity` returns **null when nobody listens** | verified |
| Versions | Serilog 4.4.2, Serilog.Sinks.Console 6.1.2 (6.1.1 pinned today; keep unless needed) | verified |
| Machine | Ports 8000/8088/8089 free; 15.4 GB RAM; S: 27.5 GB free; Docker images 3.6 GB | measured 2026-12-05 |

## Design

### Docker (`docker-compose.yml`, all three services under `profiles: [splunk]`)
- `x-splunk-image: &splunk-image splunk/splunk:10.6.2` anchor. Integration tests don't use it (no Splunk in CI).
- **`splunk-certs`** (one-shot, same image, so no second download, like kafka-init): `docker/splunk/make-dev-certs.sh`
  (LF) creates `txnwatch-dev-ca.pem/.key` and `splunk-server.pem` (cert + key + CA chain, unencrypted key; SAN
  127.0.0.1/localhost/splunk; validity 1 year) in bind-mounted `docker/splunk/certs/` (git-ignored), only if missing.
  It prints the expiry. Uses Splunk's bundled openssl.
- **`splunk`**: `container_name: txnwatch-splunk`, `hostname: splunk`. Ports
  `127.0.0.1:${SPLUNK_WEB_PORT:-8000}:8000`, `127.0.0.1:${SPLUNK_HEC_PORT:-8088}:8088`,
  `127.0.0.1:${SPLUNK_MGMT_PORT:-8089}:8089`. Env `SPLUNK_START_ARGS`, `SPLUNK_GENERAL_TERMS`, `SPLUNK_PASSWORD`
  from `.env`, no `SPLUNK_HEC_TOKEN`. Named volumes `splunk-etc`, `splunk-var`. Bind mounts: app
  `docker/splunk/apps/txnwatch` → `/opt/splunk/etc/apps/txnwatch:ro`; `docker/splunk/default.yml` →
  `/tmp/defaults/default.yml:ro`; certs → `/opt/splunk/etc/auth/txnwatch:ro`. Memory limit 2g (raise to 3g only if
  `docker inspect` shows OOMKilled; record which). Healthcheck: the image's `checkstate.sh`, restated with
  `start_period: 5m`, `start_interval: 5s`. Depends on splunk-certs completing.
- **`splunk-init`** (one-shot, same image, kafka-init pattern): `docker/splunk/splunk-init.sh` (LF, bash + curl),
  after `splunk` is healthy. Talks to `https://splunk:8089` with `--cacert` (no `-k`). The admin password goes to
  curl through `-K -` (stdin), not argv. Steps:
  1. Check that index `txnwatch` exists (otherwise the app didn't load): exit 1.
  2. Create or replace HEC token `txnwatch` in app `splunk_httpinput`, with `token=$SPLUNK_HEC_TOKEN`,
     `index=txnwatch`, `indexes=txnwatch`, `useACK=0`, enabled. It's idempotent: unchanged → nothing; different →
     delete and recreate.
  3. Read it back and assert index/indexes/disabled, like create-topics.sh checks the partition count. Never print
     the token.
  4. Fail if any other enabled HEC token exists.
- **`default.yml`** (committed, no secrets): `splunk.hec` enable/ssl/port 8088/cert; `splunk.ssl` enable/cert/ca;
  pop-ups off; Splunk's usage-data sharing off via `splunk.conf` → `telemetry.conf` (check with `btool`).
- `.env.example`: `SPLUNK_PASSWORD` (dev value), `SPLUNK_HEC_TOKEN` (fixed dev GUID), `SPLUNK_WEB_PORT=8000`,
  `SPLUNK_HEC_PORT=8088`, `SPLUNK_MGMT_PORT=8089`. The two licence lines are present but **commented out**, with the
  licence links: nobody accepts Splunk's terms by copying a file. The user's own `.env` gets them uncommented (the
  user accepted the terms for this local trial). Use `${VAR:?message}` only if plain `docker compose up -d` (no
  profile) still works with those vars unset; otherwise use `${VAR:-}` and let the image's own startup check fail
  loudly. Document which.
- `.gitattributes`: `docker/splunk/** text eol=lf`. With CRLF, a Splunk `.conf` value would end in `\r`
  (`index = txnwatch\r`). `.gitignore`: `docker/splunk/certs/`.

### Splunk app `docker/splunk/apps/txnwatch/` (sub-agent A)
- `default/app.conf` (label TxnWatch, version 0.3.0); `metadata/default.meta` with `export = system`, so field
  extraction and saved searches also work from Search & Reporting.
- `default/indexes.conf`:
  - `[txnwatch]`: `frozenTimePeriodInSecs = 1209600` (14 days, the same as the DLQ topic, so every DLQ record's
    logs still exist). `maxTotalDataSizeMB = 1024`. `maxHotSpanSecs = 86400`: daily buckets, so retention can delete
    by day; the same idea as Kafka's `segment.ms`.
  - Caps on Splunk's own `_internal`, `_introspection`, `_metrics`, `_audit` (7 days, 256–512 MB).
  - Why: Splunk's `minFreeSpace` (5 GB) sees the free space of Docker's virtual disk, not of S:, so only explicit
    caps protect S:.
- `default/props.conf` `[txnwatch:log]`: `KV_MODE = json`, `SHOULD_LINEMERGE = false`, `TRUNCATE = 20000`.
  `default/fields.conf`: `[service]` and `[environment]` `INDEXED = true` (HEC indexed fields; enables
  `service=…` and `tstats`).
- `default/savedsearches.conf`:
  - `TxnWatch - follow a trace`: `index=txnwatch TraceId="$trace_id$" | sort 0 _time | table _time service EventName Level Message Partition Offset DeadLetterPartition DeadLetterOffset SpanId`.
    Run it as `| savedsearch "TxnWatch - follow a trace" trace_id=<id>`. The name uses an ASCII hyphen, not the
    brief's en dash, so it can be typed.
  - `TxnWatch - DLQ: message dead-lettered` (alert):
    `index=txnwatch EventName=DeadLettered | stats count AS dead_lettered values(ErrorType) AS reasons values(TraceId) AS trace_ids BY service`.
    Schedule `* * * * *`; earliest `-5m`, latest `now`; trigger when results > 0; `alert.track = 1` (Triggered
    Alerts list, no email); `alert.digest_mode = 1`; `alert.suppress = 1` with period `5m`. The 5-minute window
    overlaps itself, which tolerates indexing lag; the throttle turns one burst into one alert. BUILD_NOTES
    compares this with a tumbling 1-minute window.
  - `TxnWatch - masking check`:
    `index=txnwatch | regex _raw="(ACC-\d{6}|DEMO-[0-9A-F]{10}|INJ-[0-9A-F]{10})" | stats count` → 0.
- `default/data/ui/views/txnwatch_overview.xml`, Dashboard Studio with a grid layout:
  - A global time range and a `trace_id` text input.
  - KPI singles: processed, alerts, dead-lettered.
  - Alerts per rule over time (`timechart count by RuleId`); DLQ by reason (`stats count by ErrorType`).
  - Errors and warnings per program (`Level IN (Warning, Error, Fatal) | stats count by service, Level`).
  - Redeliveries (`EventName=AlreadyProcessed | timechart`) and outage pauses (`OutagePaused`/`OutageResumed` table).
  - A trace table running the saved search with `$trace_id$`.
- `default/data/ui/nav/default.xml`: Overview (default), Search, Alerts, Dashboards.
- Mounted read-only, so UI edits can't persist and a wipe recreates everything from the repo. **Gate:** if
  splunk-ansible fails on a read-only app folder, mount it read-write and git-ignore `local/` and
  `metadata/local.meta`. Record that as a deviation.

### New project `src/TxnWatch.Observability` (both apps and the tests reference it; it depends on Serilog only)
- **`TxnWatchTracing`**: `ActivitySource("TxnWatch")` and `EnsureListening()`, which registers one idempotent
  `ActivityListener` with `AllDataAndRecorded`, so `traceparent` keeps the sampled flag `-01` as in M1. Called from
  the shared registrations (`AddGeneratorCore`, `AddMonitor`), so the integration harness gets it too. BUILD_NOTES:
  StartActivity is null without a listener; the OpenTelemetry SDK is such a listener; no span exporter yet (APM
  isn't built).
- **`SplunkOptions`** (section `Splunk`): `Url`, `Token`, `Index`=`txnwatch`, `SourceType`=`txnwatch:log`,
  `TrustedCaFile`, `QueueLimit`=10,000, `BatchSizeLimit`=100, `BufferingTimeLimit`=2 s, `RetryTimeLimit`=10 min.
  - The check never throws. Any problem turns the sink off with one console line, `Splunk logging off: <reason>`
    (EventId 9001): missing Url or Token, a non-https Url, a missing CA file.
  - Otherwise one line `Splunk logging on: <url>, index <index>` (9000).
  - Base `appsettings.json`: no Url, so off. `appsettings.Development.json`: `Url https://127.0.0.1:8088` and
    `TrustedCaFile` pointing at `docker/splunk/certs/txnwatch-dev-ca.pem` (resolved from the content root).
- **Token: never in a committed appsettings.** Development uses user-secrets: a shared
  `<UserSecretsId>txnwatch-dev</UserSecretsId>` in both apps, and `scripts/Set-SplunkDevSecrets.ps1` copies
  `SPLUNK_HEC_TOKEN` from `.env`. Elsewhere, the env var `Splunk__Token`. BUILD_NOTES (user's note 1): the
  secrets file is `%APPDATA%\Microsoft\UserSecrets\txnwatch-dev\secrets.json`, in the Windows profile on C:, a few
  bytes and outside the repo. Production uses Key Vault + managed identity (M5), with no token on disk.
- **Sink wiring** (`LoggerConfiguration.WriteTo.TxnWatchSplunk(...)`): if `EventCollectorSink` has a public
  constructor, use `WriteTo.Sink(sink, new BatchingOptions{…})` for full control, including `RetryTimeLimit`.
  Otherwise use the extension method (`queueLimit`, `batchSizeLimit`, `batchIntervalInSeconds`, `jsonFormatter`,
  `messageHandler`) and document that RetryTimeLimit stays 10 min.
  - Handler: `SocketsHttpHandler` with `ConnectTimeout = 5 s` and the CA chain policy, revocation `NoCheck` for the
    dev CA only. Simplification: the dev CA has no CRL.
- **`HecEventFormatter : ITextFormatter`**, the explicit log schema (golden-file tested like the M1 wire contract).
  - Envelope: `time` (epoch with ms), `host`, `source` = service (`txnwatch-generator` / `txnwatch-monitor`),
    `sourcetype`, `index`, `fields: {service, environment}`.
  - Event: `Level`, `EventId` (int), `EventName` (from MEL's `EventId.Name`), `Message` (rendered),
    `TraceId`, `SpanId` (from LogEvent, when an Activity is current), `SourceContext`, `Exception` (masked text),
    then all other properties.
  - Excluded: `MessageContext` (console-only) and `MessageTemplate`. EventName already identifies the event type,
    and every byte counts against the licence: an interview point.
- **`AccountIdMaskingEnricher`**, the one central place, added to the root logger, so every sink sees masked values:
  1. A property named `AccountId`, at any depth (structures, sequences, dictionaries) → `****` + last 4.
  2. Safety net: any account-id-shaped substring in any string property → masked. This catches MessageParser's
     `Key 'X' differs from accountId 'Y'` inside `{Error}`, and the monitor's `MessageContext` suffix. The pattern
     covers the formats `ScenarioAccountIds` issues; a drift test proves it.
  - The HEC formatter masks exception text the same way. Console exception text isn't masked (documented
    limitation; our code puts no ids in exceptions).
  - Kafka keys, the DLQ record and the database keep real ids. The demo's console output (a dev tool, not logging)
    keeps full ids.
- **`RateLimitedSelfLog`**: `SelfLog.Enable` writes one line to stderr, prefixed `[Splunk logging]`, first line
  only, at most once per 60 s, then `(N similar messages suppressed)`. Takes a TimeProvider (unit-tested).
- Flush: both Programs already `await Log.CloseAndFlushAsync()`. Verify that the last events arrive after Ctrl+C,
  and measure shutdown time with Splunk down.

### TraceId end to end
- **TxnWatch.Kafka**: `TraceContext.Inject(Activity, Headers)` (via `DistributedContextPropagator.Current`) and
  `TraceContext.TryExtract(Headers, out ActivityContext)` (last `traceparent` + `tracestate`,
  `ActivityContext.TryParse(..., isRemote: true)`) replace `TraceParent`. One extraction path. Tests updated.
- **Generator**, one Activity per transaction, `publish transactions`, kind Producer. Tags: messaging system,
  destination, partition, offset. Never the key: it's an account id.
  - Stream: `EnqueueAsync` (async, so `Activity.Current` can't leak back to the loop) starts it, injects it, and
    produces with a per-message delivery callback that captures it. The callback runs on librdkafka's thread, where
    `Activity.Current` is empty. It makes the activity current, logs `TransactionProduced` (partition, offset), and
    `Stop()`s it. The span = produce → broker ack, what OTel calls a producer span.
  - Demo: `ProduceAndConfirmAsync` / `ProduceRawAndConfirmAsync` wrap the awaited produce and return the TraceId too.
  - Demo prints a `TraceId` column per transaction and marks the trigger row `<- alert` (the alert is on the last
    transaction of a trigger scenario), plus a closing hint: open the TxnWatch app in Splunk and paste a TraceId.
  - Demo mode restricts only the **console** sink to Warning (`Serilog:WriteTo:0:Args:restrictedToMinimumLevel`)
    instead of lowering the minimum level, so the demo's events still reach Splunk.
- **Monitor**: `MessageHandler.HandleAsync` starts `process transactions` (kind Consumer) with the extracted parent,
  so `Activity.Current.TraceId` = the generator's.
  - Tags: partition, offset, group.
  - No or garbled `traceparent` → a new root trace. A Debug `TraceContextMissing` (3305) is logged, and that TraceId
    is still logged and stored.
  - Every attempt, including retries and outage retries, gets its own span under the same trace.
  - **One source:** `MessageLogScope` drops its `TraceId` property. Serilog's TraceId comes from the Activity, and
    the console `MessageContext` suffix takes `trace …` from `Activity.Current`. `TraceParent.TryGetTraceId` is
    deleted.
  - The DLQ record keeps the original headers byte for byte, including the producer's `traceparent`, so its TraceId
    is the transaction's.
- **Event names** (method name = EventName; **EventIds unchanged**, they're the stable contract):
  - `Delivered` → `TransactionProduced` (2000); `Processed` → `TransactionProcessed` (3300).
  - `OutageStarted` → `OutagePaused` (3500); `OutageEnded` → `OutageResumed` (3502).
  - Kept: `AlreadyProcessed`, `AlertRaised`, `DeadLettered`, `PartitionsAssigned/Revoked/Lost`.
  - `TransactionProcessed` is now logged **before** the `AlertRaised` lines, so a journey ends with AlertRaised.
- **Database**: migration `AddTraceIds`: nullable `trace_id varchar(32)` on `transactions` and `alerts`.
  - Filled from `Activity.Current` through `MessageSource` → the INSERT, and `AlertRow.From(alert, now, traceId)`.
  - Not part of the redelivery comparison: a re-publish may carry a new trace for the same transaction, so the first
    one is kept.
  - No index: the lookup goes alert → trace_id; the reverse is Splunk's job.
  - Old rows stay null.

## Tests
- **Unit (sub-agent B, once the Observability and TraceContext APIs are committed):**
  - Masking: by name at any depth, the pattern safety net, every `ScenarioAccountIds` format, through the real
    MEL `AddSerilog` + `BeginScope` pipeline (scope and rendered message masked), exception text in the HEC
    formatter.
  - `HecEventFormatter` golden file (LF, `**/golden/*.json`).
  - TraceContext inject/extract round trip, missing, garbled and duplicate headers. Parentage: the monitor's
    activity has the generator's TraceId, and ParentSpanId = the producer's span id.
  - A log written inside an activity has `LogEvent.TraceId` = the activity's (one source).
  - `MessageLogScope` has no TraceId property.
  - SelfLog limiter (TestClock). SplunkOptions on/off reasons, never throws.
  - CA chain policy: in-memory CA and leaf via `CertificateRequest`; ours builds, another CA's doesn't.
  - EventIds unique per class; the required names exist.
  - **SPL drift test:** every `EventName=…` in the Splunk app files exists in GeneratorLog/MonitorLog.
  - No `Splunk:Token` in any appsettings.
- **Integration (Testcontainers, CI):**
  - `MonitorEndToEndTests` also asserts that every new `transactions.trace_id` is set, that each alert's
    `trace_id` = the trigger message's `traceparent` TraceId, and that DLQ records keep the original `traceparent`.
  - `KafkaRoundTripTests`: `traceparent` is W3C with `-01`.
- **Splunk end-to-end (laptop only):** `SplunkEndToEndTests` in IntegrationTests,
  `Assert.SkipUnless(TXNWATCH_SPLUNK_E2E == "1", …)`, so CI's unchanged `dotnet test` reports it skipped. It reads
  the token and password from env vars or the repo's `.env`, and trusts the dev CA.
  - It uses the **running compose Splunk** and never starts its own container (user's note 4). BUILD_NOTES records
    this as a deliberate deviation from the brief: a second Splunk would need another ~2 GB of RAM and minutes to
    start. Consequence: its events land in the real `txnwatch` index under `service=txnwatch-e2e-test`, a few
    events per run.
  1. Real Observability pipeline + an Activity + an MEL event with `ACC-123456` → poll the REST search on 8089
     (≤ 60 s) → the `service` indexed field, EventName, Level, TraceId/SpanId = the activity's,
     `AccountId=****3456`, and `_raw` without `ACC-123456`.
  2. A raw HEC post with `"index":"main"` is rejected (expect 400 / code 7); the same with `txnwatch` is accepted.
- Test counts in BUILD_NOTES, counted honestly (methods vs cases), as in M2.

## Docs
- **BUILD_NOTES:**
  - New "Splunk for a Seq user" table:
    - HEC ↔ Seq's ingestion API + API key.
    - Universal Forwarder ↔ Seq Forwarder; OTel Collector ↔ Seq's OTLP ingestion.
    - Index ↔ Seq's single store + retention policies.
    - host/source/sourcetype ↔ properties, where sourcetype = parsing rules.
    - Search-time JSON extraction vs indexed fields ↔ Seq's always-structured CLEF.
    - SPL pipeline ↔ Seq filters/SQL; saved search ↔ signal; dashboard; alert.
    - Licensing by daily volume ↔ Seq per seat.
    - HEC token per index ↔ Seq API key with Ingest-only permission.
    - Indexer acknowledgement ↔ none.
  - Entries:
    - HEC vs UF vs OTel Collector (production: the Splunk OTel Collector with a persistent queue + `splunk_hec`
      exporter; not built).
    - index/source/sourcetype/host and indexed `service`.
    - Token least privilege and why splunk-init, not `SPLUNK_HEC_TOKEN`.
    - Batching and what is lost when Splunk is down (**measured**); the newest event is refused when the queue is
      full.
    - HEC indexer ack (what it is, why not used).
    - W3C traceparent + Activity propagation across Kafka (vs MassTransit, which propagates for you).
    - Masking vs tokenization/keyed hash (last 4 isn't unique).
    - Licensing by volume (measured bytes per event, both level settings vs 500 MB/day); trial → Free (not
      automatic; no alerts, no login; HEC result from the check below).
    - The TLS choice; dashboard and alert (overlapping window + throttle).
    - Config as code (conf layering, `btool`, read-only app); the event schema (no template, EventName).
    - The disk caps and the `minFreeSpace` trap; RAM measured.
    - User-secrets for the dev token: where the file lives (C:, tiny) vs production Key Vault + managed identity
      (M5) (note 1).
    - The e2e test reuses the compose Splunk: a deliberate deviation from the brief, for RAM (note 4).
    - Today's measured licence usage from `license_usage.log` (note 3).
  - Simplifications marked "Simplification: …": unencrypted dev key, no revocation, Web UI over HTTP on loopback,
    single instance, no HEC ack, in-memory buffer only, console exceptions unmasked, no span export, admin user only.
  - A **"Splunk cheat sheet"** with 10 queries, every command explained in plain words:
    1. Follow a trace.
    2. `stats count by service`.
    3. `tstats` by indexed field.
    4. Alerts per rule (`stats`/`sort`).
    5. Alerts over time (`timechart`).
    6. DLQ by reason (`values`).
    7. Errors by service (`IN`).
    8. Redeliveries and outages.
    9. The masking check (`regex`).
    10. Volume and licence (`len(_raw)`, `license_usage.log`).
    - Bonus: produce → process latency per trace (`stats range(_time) by TraceId`).
  - Update the M3 status line, "Verified on this machine" (M3 table) and "Not built yet".
- **README:** a Splunk section:
  - Prerequisites: image size, RAM, ports 8000/8088/8089.
  - Accept the licence in `.env`; `docker compose --profile splunk up -d`; wait for healthy (first start minutes).
  - Log in at http://127.0.0.1:8000 with the `.env` password; `scripts/Set-SplunkDevSecrets.ps1`.
  - Monitor + `demo all`; follow a trace (dashboard box, or `| savedsearch …`); `demo broken` → Activity →
    Triggered Alerts.
  - The dashboard; the masking check; stopping and starting Splunk mid-stream; the e2e test.
  - Troubleshooting: slow first start, ports, licence/expired trial, certs (delete the folder to regenerate),
    OOM, `btool`, "no events" (token/user-secrets, the `Splunk logging off` line).
  - Start over for Splunk only (remove `txnwatch_splunk-*` volumes); diagram + layout updated.
- **CLAUDE.md:** Splunk commands, ports, the profile, the secrets script, a scripted REST check
  (`docker exec txnwatch-splunk curl --cacert … https://localhost:8089/services/search/jobs/export …`, with
  `MSYS_NO_PATHCONV=1` in Git Bash), Status: M3 done, M4 next.
  - New standing rule (note 3): don't leave the generator stream running with Splunk up. The licence allows
    500 MB/day, and repeated warnings block search.

## Commits on `m3-splunk` (each builds and tests green)
0. `docs/plans/M3-plan.md` (planning session; then stop).
1. Splunk in compose (profile, certs, splunk-init, default.yml, .env.example, .gitattributes/.gitignore) + an app
   skeleton with the index. Splunk up and verified (gates G1–G5).
2. Splunk app content: props, fields, saved searches, alert, dashboard (agent A, in parallel with 3–5).
3. TxnWatch.Observability + both apps wired (sink, formatter, masking, SelfLog, TLS, user-secrets).
4. Trace propagation, event renames and reorder, demo TraceId column, scope unification.
5. `trace_id` columns + migration.
6. Unit tests (agent B).
7. Integration test additions + Splunk e2e test.
8. BUILD_NOTES, README, CLAUDE.md.
9. Fixes from the review (fresh Sonnet agent C).

## Sub-agents (brief)
- Haiku facts: done in planning (table above). The build session only re-checks pins at restore and pull.
- **A, Sonnet:** writes only `docker/splunk/apps/txnwatch/**`, after commit 1 (Splunk running). It verifies its
  work against the live Splunk: `btool`, REST, the dashboard loading without errors, the alert scheduled.
- **B, Sonnet:** unit tests above, after commits 3–4.
- **C, fresh Sonnet, built nothing:** checks every rule in the brief and runs the checks below. Read-only; reports
  gaps.
- Each uses `--artifacts-path .artifacts/<agent>`. Check S: before each starts; delete `.artifacts/` at the end.

## Gates (verify early; an implementation fallback is fine if recorded in BUILD_NOTES; anything that would change a picked variation stops the build for a question)
- **G1** Pull (size and free space first), start, healthy, login.
- **G2** Read-only app mount.
- **G3** HEC and 8089 serve the dev cert. Check from the host with .NET (the e2e test) and from inside with
  `curl --cacert`.
- **G4** Bundled openssl usable in the certs container.
- **G5** `:?` vs profiles.
- **G6** `EventCollectorSink` constructor.
- **G7** `CertificateChainPolicy` with `SocketsHttpHandler`.
- **G8** Masking covers MEL scopes (test).

## Verification (I run all of these before handing over)
**Licence budget (note 3):** every verification stream is short (minutes, never left running). Stop the generator
as soon as a check has its data. Stay well under 500 MB/day; at Debug, 5 msg/s is roughly 0.4 GB per full day, so
minutes cost a few MB. Before each stream, check today's usage so far
(`index=_internal source=*license_usage.log type=Usage | stats sum(b)`).

1. `docker compose --profile splunk up -d`:
   - `splunk` healthy (time recorded); `splunk-certs` and `splunk-init` Exited (0).
   - The web UI logs in with the `.env` password; index `txnwatch` exists.
   - `btool` shows the token limited to `txnwatch`.
   - `Get-NetTCPConnection` shows 8000/8088/8089 on 127.0.0.1 only.
2. Monitor running, then `demo all` → `index=txnwatch | stats count by service` shows both programs.
3. A trigger TraceId from the demo output in "follow a trace" → TransactionProduced → TransactionProcessed →
   AlertRaised, in time order.
4. `demo broken` → a broken message's TraceId shows produced → (ProcessingFailed ×2 for overflow) → DeadLettered.
   The DLQ alert appears in Triggered Alerts.
5. The dashboard shows alerts per rule, DLQ by reason, errors per program, redeliveries, outages, and the trace box.
6. The masking check returns 0; a positive control finds masked `****` values.
7. Stream + monitor running, `docker compose stop splunk` for ~2 min:
   - Both keep working at the same rate; the console continues.
   - At most one `[Splunk logging]` line per minute.
   - `docker compose start splunk` → the backlog arrives. Count what was lost (Splunk TransactionProcessed vs DB
     rows in the window; TransactionProduced vs generator counters).
   - A second run with `--Splunk:RetryTimeLimit 00:01:00` and a 3-minute outage measures the drop path.
   - Record both runs, and the shutdown time with Splunk down.
8. `alerts.trace_id` and `transactions.trace_id` set on new rows; that TraceId in Splunk finds the alert's journey.
9. `dotnet test` green; the e2e test passes with `TXNWATCH_SPLUNK_E2E=1` and shows as skipped without it (the CI
   command).
10. BUILD_NOTES has the cheat sheet and every Docs entry; CLAUDE.md Status says M3 done.
11. Free vs trial evidence: a throwaway Splunk, only while the main Splunk is stopped (note 2).
    - Container `txnwatch-splunk-free`, volume `txnwatch-splunk-free-data`, `SPLUNK_LICENSE_URI=Free`, ports on
      127.0.0.1.
    - Check S: free space before it starts; stop under 2 GB.
    - Questions: does HEC ingest, and does the alert schedule run?
    - Afterwards: remove the container and its volume, and confirm with `docker ps -a` / `docker volume ls`.
    - If the image can't do it, say so and keep the docs-based answer marked unverified.

Finish:
- `docker stats --no-stream` with everything running (Kafka, UI, PostgreSQL, Splunk, both apps) → record RAM.
- Splunk volume and index sizes.
- **Today's licence usage** from `license_usage.log`, against 500 MB/day (note 3).
- Delete `.artifacts/`.
- Report: what was built, simplifications, anything that didn't work, RAM, licence usage today, `docker system df`,
  free space on S:.
