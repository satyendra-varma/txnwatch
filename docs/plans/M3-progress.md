# M3 progress: handover for commits 8 and 9

> **Superseded (end of M3):** commits 8 and 9 are done. The measured results, the run A slowdown investigation and
> the fixes are in BUILD_NOTES.md (the M3 sections and "Verified on this machine"); the current state is in
> CLAUDE.md, Status. This file stays as the handover it was.

Written 2026-12-05 (evening, MST) at the end of the build session, so commits 8 and 9 can run in a fresh context
from this file and [M3-plan.md](M3-plan.md). Branch `m3-splunk`, nothing pushed. Times are MST (UTC−7) unless marked
UTC; Splunk stores UTC.

## Where things stand

| # | Commit | Hash | State |
|---|--------|------|-------|
| 0 | Plan | 454c5af | done |
| 1 | Splunk in compose | 1b28e8d | done |
| 2 | Splunk app content (agent A) | b6e6fb4 | done |
| 3 | TxnWatch.Observability | dc5e85c | done |
| 4 | Trace propagation | 61913d9 | done |
| 5 | trace_id migration | 0271b54 | done |
| 6 | Unit tests (agent B) | 5d09b76 | done |
| 7 | Integration and Splunk e2e tests | a54d664 | done |
| 8 | BUILD_NOTES, README, CLAUDE.md | (none) | **to do** |
| 9 | Fixes from the review (fresh Sonnet agent C) | (none) | **to do** |

Verification steps 1–9 and 11 are done (results below). Step 10 checks commit 8's documentation, so it runs after
commit 8. The "Finish" list from the plan is done except deleting `.artifacts/` and the final report, which belong
after commit 9.

State at handover (20:45 MST): Kafka, Kafka UI, PostgreSQL and the main (trial) Splunk are up; the generator and
the monitor are stopped (Ctrl+C, graceful); `splunk-certs` and `splunk-init` Exited (0). The throwaway Free Splunk
from step 11 and its volumes are removed. The working tree is clean apart from this file and the git-ignored
`.artifacts/`.

## Test counts per commit

All runs `dotnet test` on the whole solution unless noted; all green.

| After commit | Total | Passed | Skipped | Duration | Note |
|---|---|---|---|---|---|
| 3 | 1,000 | 1,000 | 0 | 3m 00s | integration 2m 52s |
| 4 | 1,001 | 1,001 | 0 | 1m 51s | |
| 5 | 7 | 7 | 0 | 2m 26s | integration tests only; unit tests ran from an exported index copy (agent B was mid-edit) |
| 6 | 1,172 | 1,172 | 0 | 1m 49s | agent B added 84 methods / 164 cases under Observability/, plus 6 TraceContext methods |
| 7 | 1,174 | 1,172 | 2 | 1m 59s | the 2 skips are the Splunk e2e tests without `TXNWATCH_SPLUNK_E2E=1` (the CI command) |

With `TXNWATCH_SPLUNK_E2E=1` and the compose Splunk running, both e2e tests passed (2 of 2), and the `main` index
received 0 events from them (the token is refused there: HTTP 400, code 7).

## Gates

| Gate | Result |
|---|---|
| G1 pull, start, healthy, login | Passed. Image 7.82 GB unpacked; S: went from 29.5 to 18.78 GB free after the pull. Healthy; REST login as admin OK; web UI answers 303 → /en-US/; ports on 127.0.0.1 only. Trial licence: quota 524,288,000 B/day, expires 2027-02-04. |
| G2 read-only app mount | **Failed, fallback recorded.** See "Scratch BUILD_NOTES notes". |
| G3 HEC and 8089 serve the dev cert | Passed. Host `curl.exe --cacert`: 8088 → 200, 8089 → 401 (no credentials), ssl_verify_result 0; without the CA, exit 60. Inside, splunk-init verifies TLS to `splunk:8089`. The .NET side is covered by the e2e test (passed). |
| G4 bundled openssl | **Failed, fallback recorded.** |
| G5 `:?` vs profiles | **Failed, fallback recorded.** |
| G6 `EventCollectorSink` constructor | Passed: public ctor (splunkHost, token, uriPath, ITextFormatter, HttpMessageHandler). |
| G7 `CertificateChainPolicy` | Passed, by agent B's `CaChainPolicyTests` (our leaf builds, an unrelated CA's leaf fails). |
| G8 masking covers MEL scopes | Passed, by agent B's `AccountIdMaskingTests` through the real MEL → Serilog pipeline and `MessageLogScope`; a control test without the enricher shows the raw id would leak. |

## Verification results

1. **Stack up.** `splunk` healthy; `splunk-certs` and `splunk-init` Exited (0); REST login with the `.env` password
   works; index `txnwatch` exists; `btool` (run as `-u splunk`) shows the token limited to `txnwatch`;
   `Get-NetTCPConnection` shows 8000/8088/8089 on 127.0.0.1 only. Healthy times: first start on new volumes 10.5 min;
   restart on existing volumes about 3 min (ansible total 2:53); after the Windows reboot, `up` was healthy in about
   1 min; after `compose stop/start` in step 7, about 2 min. The web UI login itself was not done by me (no password
   entry into a third-party login page); you can log in with the `.env` password.
2. **Both programs in Splunk.** Monitor running, then `demo all`: both programs show up (`stats count by service`).
   At handover, all time: txnwatch-generator 3,481 events, txnwatch-monitor 4,108, txnwatch-e2e-test 2. The top
   event names are TransactionProcessed 3,691 and TransactionProduced 3,166. 120 `Delivered` and 120 `Processed` events come from
   commit 3's live run, before the renames, and the dashboard doesn't count them.
3. **Follow a trace.** `demo all` gave 30 transactions, and 30 of 30 traces span both services. The 4 alerts sit on
   the 4 TraceIds the demo marks `<- alert`. Re-checked at handover with an alert from PostgreSQL
   (`c69f70c230db7c6d35e0589e13fce893`, high-risk-country): "TxnWatch - follow a trace" returns TransactionProduced
   (generator, 03:26:36.318 UTC) → TransactionProcessed (monitor, .325) → AlertRaised (monitor, .326), in time
   order, with the same Partition/Offset (2/1823). The monitor's two events share one SpanId (the process span); the
   generator's event has the publish span's SpanId.
4. **demo broken.** 4 DeadLettered events, each with the producer's TraceId (the DLQ record's traceparent carries the
   producer's TraceId). `broken-overflow` shows 3 attempt spans (3 SpanIds) in one trace. The DLQ alert fired once
   (Triggered Alerts, checked over REST).
5. **Dashboard.** All 9 panel queries run without errors over REST. The outage and redelivery panels are populated:
   OutagePaused at 03:24:20.992 UTC, OutageResumed at 03:24:38.998 UTC with PausedFor 00:00:18.0055596 (PostgreSQL
   stopped 20:24:11–20:24:39), and AlreadyProcessed 16 (the monitor was hard-killed, then a new one redelivered 16).
   **Not checked visually in a browser**: open http://127.0.0.1:8000 > TxnWatch > Overview to see it.
6. **Masking.** The masking-check search returns 0. Positive control: 320 masked `****` values across 127 accounts.
7. **Splunk outage.** Two runs, below.
8. **trace_id in PostgreSQL.** The live row and its alert both carried `9d1dfd63…`, the TraceId the demo printed;
   the 1,601 older rows stayed null, as planned. At handover: `transactions` 5,463 rows, 3,862 with a trace_id (all
   3,862 distinct: one trace per message), 1,601 null; `alerts` 67 rows, 33 with a trace_id, 34 null (pre-M3).
   Splunk finds that alert's journey from its stored trace_id (step 3).
9. **Tests.** Green (table above); e2e 2 of 2 with the flag, skipped without it.
10. **Docs.** Not done: it checks commit 8.
11. **Free licence.** Done; results in their own section below. Short answer: HEC ingests under Free; the
    scheduled search runs, but no alert fires (Free has no Alerting feature); and remote REST logins are refused,
    so `splunk-init` can't provision the token under Free.

### Step 11: throwaway Free-licence Splunk

- How: `docker compose stop splunk` (main), then `docker run` of `txnwatch-splunk-free` (splunk/splunk:10.6.2) with
  `SPLUNK_LICENSE_URI=Free`, `--memory 2g`, ports 127.0.0.1:8000/8088/8089, network `txnwatch_default` with alias
  `splunk`, the same `default.yml` and certs mounts, a *copy* of the app (so the repo's app folder couldn't be written),
  and the licence and password lines from `.env` passed by `--env-file` (temporary file, deleted at once). Volume
  `txnwatch-splunk-free-data` on `/opt/splunk/var`; `/opt/splunk/etc` was an anonymous volume (the image declares
  both), removed with `docker rm -v`. S: had 11 GiB free before it started.
- Start: `docker run` 20:30:19, ansible finished 4 min 36 s later (Start Splunk via CLI 90 s, Update /opt/splunk/etc
  36 s), healthy 20:35:28 (5 min 9 s). That is half the main Splunk's first start (10.5 min, Start Splunk via CLI
  353 s); the image was already on disk and cached this time, which probably explains most of it (not proven).
  ansible ran "Check current license group" and "Activate free license". RAM 1.38–1.68 GiB of the 2 GiB limit.
- **Licence:** `/services/licenser/groups` shows Free active (`is_active` True). Free's features:
  FwdData, KVStore, LocalSearch, RcvData, ScheduledSearch, SigningProcessor, SplunkWeb. The trial's list (checked on
  the main Splunk afterwards) also has **Alerting, ScheduledAlerts, Auth**, RollingWindowAlerts, DistSearch and more.
- **Remote REST is refused under Free.** `splunk-init` (its own container, `https://splunk:8089`) got HTTP 401:
  "Remote login disabled because you are using a free license which does not provide authentication … edit the
  'allowRemoteLogin' setting in your server.conf". REST from the host through the published port is refused the
  same way (401). Only connections from inside the container to 127.0.0.1 work, with no authentication at all.
  For the test I ran the same `splunk-init.sh` inside the container (`docker exec -i … bash -s`,
  `SPLUNK_URL=https://127.0.0.1:8089`, `CA_FILE=/opt/txnwatch-certs/txnwatch-dev-ca.pem`): token created, limited
  to `txnwatch`, no other tokens.
  Consequences: the compose `splunk-init` and the e2e test's REST search would both fail on Free;
  `allowRemoteLogin = always` would open an unauthenticated admin API (not acceptable, even on loopback).
- **HEC ingests under Free.** A POST to 8088 from the host (verified TLS, our token) returned
  `{"text":"Success","code":0}`, and the event was searchable within 3 s. The same token for index `main` was still refused
  (HTTP 400, code 7).
- **Alert schedule: runs, but doesn't alert.** I posted one synthetic `EventName=DeadLettered` event (service
  `txnwatch-free-check`, 03:35:51 UTC). The DLQ saved search ran every minute (7 runs, all `status=success`):
  result_count 0 at 03:34:53 and 03:35:00, then 1 at 03:36:00 (`suppressed=0`), 03:37 and 03:38 (`suppressed=1`, so
  the 5-minute suppression is evaluated). But `alert_actions=""`, `/alerts/fired_alerts` had **0 entries**, and
  `_audit action=alert_fired` had **0**. On the trial, the same alert fired and appeared in Triggered Alerts (step
  4). Under Free, the saved search's REST entity also no longer shows any `alert.*`/`alert_type` keys (only
  `dispatch.earliest_time` and `precalculate_required_fields_for_alerts`).
- Conclusion for BUILD_NOTES: the docs-based answer ("Free has no alerting and no authentication") is now
  **verified** on 10.6.2. After the trial ends (2027-02-04), switching to Free would keep log ingestion and the
  dashboard but lose the DLQ alert and the login, and break `splunk-init` and the e2e test as written.
- Cleanup: `docker rm -f -v txnwatch-splunk-free` and `docker volume rm txnwatch-splunk-free-data`. `docker volume ls`
  before and after: identical (the anonymous etc volume is gone too). No `*free*` container in `docker ps -a`. The
  app copy in the scratchpad was deleted. Main Splunk restarted with `docker compose --profile splunk up -d` at
  20:39:28; healthy and `splunk-init` Exited (0) ("Splunk is provisioned") within about 1 min.
- **Disk surprise:** S: free went from 11 GiB to 6.8 GiB (7.24 GB) and did not come back when the volumes were
  removed. Docker's virtual disk `S:\AppData\DockerData\DockerDesktopWSL\disk\docker_data.vhdx` is 27.47 GB and doesn't
  shrink by itself. See open items.

### Step 7, run A: 2-minute outage, default settings (RetryTimeLimit 10 min)

- **0 lost.** 1,591 of 1,591 TransactionProduced and 1,591 TransactionProcessed reached Splunk; PostgreSQL has 1,591
  rows for the window.
- Index lag (`_indextime − _time`): max 220.5 s, average 72.6 s.
- Both programs kept the rate (300 messages/min) and their consoles kept going.
- One surprise: the monitor fell about 25 s behind while Splunk restarted (171 processed against 298 produced in the
  03:14 UTC minute, then 373 in 03:15 to catch up). Most likely CPU contention from Splunk's start-up (ansible plus
  splunkd), not the sink: the sink only queues.
- Splunk was healthy again at 20:15:44, about 2 min after `docker compose start splunk`.

### Step 7, run B: 3-minute outage with `--Splunk:RetryTimeLimit 00:01:00`

- Times: Splunk stopped 20:17:13; generator stopped 20:20:15 (Ctrl+C, while Splunk was still down); Splunk started
  20:20:31, healthy 20:21:28.
- **Monitor: 403 of 1,054 events lost (38 %).** All the lost ones were logged between 20:17:08 and 20:18:30 (03:17:08–
  03:18:30 UTC), the first ~80 s of the outage. Events logged after that were queued and delivered after Splunk came
  back. So Serilog's FailureAwareBatchScheduler drops the batches that exhaust RetryTimeLimit, and later batches wait in
  the queue (QueueLimit 10,000) and survive.
- **Generator: 934 of 1,054 lost (89 %).** Only the 120 from before the outage arrived: the generator was stopped
  while Splunk was down, and **shutdown does not wait for Splunk**, so everything still queued at exit is gone.
- Shutdown with Splunk down took under 7 s (no hang).
- SelfLog: at most one `[Splunk logging]` line per minute per program, with "(N similar messages suppressed)" counts.

## Measured: RAM, disk, licence

All at handover (20:40–20:45 MST).

- **RAM with everything running** (`docker stats --no-stream` plus Windows working sets, during a 50 s stream at the
  default rate: 204 produced, 204 processed, 3 alerts, both arrived in Splunk, index lag max 1.8 s, avg 0.5 s):

  | Process | Memory |
  |---|---|
  | txnwatch-splunk | 1.51 GiB / 2 GiB limit |
  | txnwatch-kafka | 504.6 MiB / 1 GiB |
  | txnwatch-kafka-ui | 347.7 MiB / 512 MiB |
  | txnwatch-postgres | 28.37 MiB / 512 MiB |
  | TxnWatch.Monitor.exe (host) | 131 MB working set |
  | TxnWatch.Generator.exe (host) | 68.2 MB working set |

  Containers total about 2.37 GiB of the Docker VM's 7.47 GiB (16 CPUs). Each `dotnet run` host process adds about
  167 MB, and six idle MSBuild nodes about 95–107 MB each (they exit by themselves).
- **Licence use today: 2.336 MB of 500 MB (0.47 %)**, all in index `txnwatch`, from `license_usage.log`
  (`type=Usage`, last entry 03:43:09 UTC, after the RAM run). Before the RAM run it was 2.173 MB; by hour (UTC):
  00:00 0.083 MB, 01:00 0.037 MB, 03:00 2.053 MB (step 7's two outage runs and step 5's stream); the RAM run added
  0.16 MB. There is no earlier day in the log (Splunk first started at about 00:00 UTC).
  `/services/licenser/messages` is empty: no warnings, no violations. The licence day follows the container's clock (UTC), so it resets at 17:00 MST.
- **Index sizes** (`/services/data/indexes`): txnwatch 2 MB, 7,591 events (limit 1,024 MB, 14 days); `_internal`
  28 MB, 319,994 events; `_introspection` 22 MB; `_audit` 8 MB; `main` 1 MB, 0 events.
- **Volumes** (`docker system df -v`): txnwatch_splunk-etc 2.026 GB, txnwatch_splunk-var 1.464 GB, txnwatch_kafka-data
  1.164 GB, txnwatch_postgres-data 67.17 MB. (The Free test's var volume reached 1.224 GB in 9 minutes.) The etc
  volume is mostly the image's own `/opt/splunk/etc`, copied into the volume at first start.
- **`docker system df`:** images 9 / 11.47 GB (81.44 MB reclaimable); containers 13 / 47.32 MB; local volumes
  36 / 5.218 GB (352.6 MB reclaimable); build cache 231.1 MB (all reclaimable).
- **S: free: 6.8 GiB (7,237,406,720 bytes)**, above the 2 GB floor. `.artifacts/` holds 745 MB (agent-b 372 MB,
  c5-check 373 MB).

Earlier readings, for comparison:
- Splunk 1.45 GiB of its 2 GiB limit at first start; 1.55 GiB during commit 5; `docker stats` during the build:
  Splunk 1.549 GiB / 2 GiB, Kafka 454.5 MiB, Kafka UI 306.1 MiB, PostgreSQL 22.64 MiB. Docker VM: 7.47 GiB
  (8,021,950,464 bytes).
- Licence use today: 4.9 KB after commit 3's live run, 0.11 MB during commit 5, 0.120 MB before step 7.
- S: free: 29.5 GB before the pull, 18.78 GB after, 12 GB during agent B, 11 GiB before step 11.

## Surprises worth an interview story

- **G2:** a read-only bind mount breaks the Splunk image: splunk-ansible chowns `/opt/splunk/etc` recursively at every
  start and retries for minutes on `Read-only file system`.
- **First start is slow:** 10.5 min on new volumes, 6 of them in "Start Splunk via CLI". The plan's 5-min
  start_period was too short; it is 15 min.
- **`${VAR:?}` in compose** is interpolated for services in inactive profiles too, so a plain `docker compose up -d`
  failed without the Splunk variables.
- **`{Message:lj}`** renders a Guid with JSON quotes inside the message text; `{Message:l}` doesn't. Found in the
  commit-4 live run.
- **Activity.Current is AsyncLocal:** an async method restores it for the caller, so the producer span has to be
  ended in the delivery callback (librdkafka's thread) with Activity.Current set there, and set to null before
  StartActivity to force a root per message.
- **The drop path (run B):** losses are the *first* ~80 s of an outage, not the last, and a program that stops while
  Splunk is down loses its whole queue.
- **The monitor slowed during Splunk's restart** (run A), with no loss.
- **Free licence (step 11):** HEC works, the alert's search runs every minute and even applies suppression, but
  nothing fires; and splunkd refuses every remote REST login, because Free has no authentication at all.
- **`docker compose stop splunk` kills Splunk.** Before step 11 it exited 137 (OOMKilled false) at 03:30:16 UTC,
  about 10 s after the stop began: compose's default grace period is 10 s, and Splunk needed longer to shut down.
- **Docker's virtual disk only grows:** S: lost about 4 GiB during step 11 (11 → 6.8 GiB free), most likely the Free
  container's var volume (1.2 GB) and its copy of `/opt/splunk/etc` (~2 GB) inside the VHDX, and deleting them did
  not give it back.
- **Windows rebooted at 18:11 mid-build.** Docker Desktop did not restart by itself, containers exited 137, and an
  interrupted Testcontainers run left two containers behind (see open items). The CLAUDE.md recipe brought the stack
  back.

## Open items

For commit 8 (docs):
- **BUILD_NOTES:** one entry per decision (what, why, "Simplification: …"), from the plan plus every deviation and
  fallback in "Scratch BUILD_NOTES notes" below. It must say:
  - the dev HEC token is in user-secrets, whose file lives in the Windows profile on C:
    (`%APPDATA%\Microsoft\UserSecrets\<id>\secrets.json`), and that production uses Key Vault plus managed identity
    (M5) (note 1);
  - the Splunk e2e test uses the running compose Splunk, a deliberate deviation from the brief, because a second
    Splunk needs another ~2 GB of RAM and minutes to start (note 4);
  - the step 7 numbers above (what the sink loses and when), the Free licence answer from step 11, and the cheat
    sheet (plan, step 10).
- **README:** how to start the `splunk` profile, the licence lines in `.env`, the first-start wait (up to 15 min),
  following a TraceId, the e2e flag, and cleaning up.
- **CLAUDE.md:** the standing rule from note 3 ("Don't leave the generator stream running with Splunk up: 500 MB/day;
  repeated licence warnings block search"), and the Status section: M3 done on `m3-splunk`, not merged, with the
  current message and DLQ counts.
- **Free licence in the docs:** README/BUILD_NOTES should say what happens after the trial (2027-02-04): with
  Free, `splunk-init` fails (remote login refused), the e2e test can't search, and the DLQ alert stops firing; the
  options are a new trial volume (wipe `splunk-etc`/`splunk-var`) or a developer licence. No code change is planned
  for Free.
- **The demo's Kafka UI hint** says `http://localhost:8080 (or the KAFKA_UI_PORT in your .env)`
  (`src/TxnWatch.Generator/Demo/DemoCommand.cs:107`). On this machine Kafka UI is on 8081. It's pre-M3 text and
  correct as written; decide in commit 8 or 9 whether to print the configured port instead.

For commit 9 (agent C's review, then fixes):
- **Queued fix: `stop_grace_period` for Splunk.** `docker-compose.yml`, service `splunk`, has none, so
  `docker compose stop` SIGKILLs splunkd after 10 s (seen before step 11: Exited 137, OOMKilled false; step 7's
  stops probably did the same, not checked). Add `stop_grace_period` (for example `2m`) with a comment and a
  BUILD_NOTES line, then time one clean stop and record it.
- **Queued fix: `SplunkSinkSettings.Check` can throw.** `src/TxnWatch.Observability/SplunkOptions.cs:137`,
  `Path.GetFullPath(options.TrustedCaFile, contentRoot)`, throws `ArgumentException` ("Basepath argument is not fully
  qualified") when `contentRoot` isn't fully qualified, even if `TrustedCaFile` is absolute. That breaks the "never
  throws" promise (settings off with a reason instead). The hosts pass an absolute content root, so it hasn't shown up
  at run time. Fix: resolve only relative CA paths, and make a non-rooted content root a reason ("off"), not an
  exception; add a test with a relative content root to `SplunkSinkSettingsTests`.
- **Agent B's other notes** (no change needed, but agent C should confirm):
  - `HecEventFormatter` masks only `Message` and `Exception`; other string properties rely on the enricher on the
    root logger. Looks intended; the tests assert it.
  - `CaChainPolicyTests` asserts only `Build == false` and a non-empty `ChainStatus` for the unrelated CA's leaf; it
    doesn't pin the exact status flag.
  - Process note: agent B ran `git diff --stat` once, read-only, against the no-git rule. It changed nothing.
- **Small text nit:** the generator's `TransactionProduced` event (2000) still renders "Delivered {TransactionId} for
  …" as its message text (`src/TxnWatch.Generator/GeneratorLog.cs`); only the event name changed. Harmless (the
  searches use EventName), but agent C may flag it. Rename the text or leave it and say why.
- Agent C: fresh Sonnet, built nothing, read-only; checks every rule in the brief and runs the checks in the plan;
  `--artifacts-path .artifacts/agent-c`; check S: free space before it starts.

After commit 9:
- Delete `.artifacts/` (it holds `agent-b` and `c5-check` now).
- The final report from the plan's "Finish" list: what was built, simplifications, what didn't work, RAM, licence use
  today, `docker system df`, free space on S:.

Your call, not done: **compact Docker's virtual disk** to get S: space back. `docker_data.vhdx` on S: is
27.47 GB and grew by about 4 GB during step 11; deleting the volumes freed the space inside the disk but not on S:.
Docker Desktop doesn't shrink it by itself. Options: Docker Desktop > Troubleshoot > "Clean / Purge data" (deletes
everything, including other projects' containers, so no), or stop Docker Desktop and `wsl --shutdown`, then compact
with `diskpart` (`select vdisk file=…docker_data.vhdx`, `attach vdisk readonly`, `compact vdisk`, `detach vdisk`).
`Optimize-VHD` needs Hyper-V, which Windows 11 Home doesn't have. Any of these stops every container on the machine,
so I left it to you. S: has 6.8 GiB free now, enough for commits 8 and 9 (no image pulls planned).

Not mine to remove (outside the `txnwatch-*` rule): two containers in state "Created" left by the Testcontainers run
the 18:11 reboot interrupted, `confident_hugle` (postgres:18.7-alpine3.24) and `flamboyant_volhard`
(apache/kafka:4.4.0), both labelled `org.testcontainers=true`, session `2a14ae4b-4c32-45e4-b202-0a4ab7941868`. They
never started and use no RAM. To remove them yourself:
`docker rm confident_hugle flamboyant_volhard`.

## Scratch BUILD_NOTES notes (verbatim, for commit 8)

### M3 notes collected during the build (for BUILD_NOTES, commit 8)

### Deviations / fallbacks from the plan (record each)
- G2 read-only app mount FAILED: splunk-ansible's "Update Splunk directory owner" chowns /opt/splunk/etc recursively
  and retries forever on ":ro" mounts (Read-only file system) -> unhealthy after 7 min. Fallback: app folder mounted
  read-write (Splunk may write local/ there; local/ and metadata/local.meta are git-ignored), certs moved to
  /opt/txnwatch-certs:ro (outside /opt/splunk, so no chown). Agent A: Splunk read everything and created no local/.
- G4: `splunk cmd openssl` fails in the certs container ("Couldn't read /opt/splunk/etc/splunk-launch.conf": no etc
  there). Fallback: /opt/splunk/bin/openssl directly, LD_LIBRARY_PATH=/opt/splunk/lib, minimal OPENSSL_CONF.
- G5: `${VAR:?}` is interpolated for every service, even ones in an inactive profile -> plain `docker compose up -d`
  failed without Splunk vars. Fallback: `${VAR:-}`; the scripts check their vars themselves (`: "${X:?...}"`).
- start_period 15m (plan 5m): first start took 10.5 min (6 of them "Start Splunk via CLI"); restart on existing
  volumes ~3 min. Ansible timings first start: Start Splunk via CLI 353 s, Update /opt/splunk/etc 105 s, Hash the
  password 56 s; total 10:14. Restart: Start Splunk via CLI 82 s, total 2:53.
- G6 passed: EventCollectorSink public ctor (splunkHost, token, uriPath, ITextFormatter, HttpMessageHandler).
- G3 passed: host curl.exe --cacert: 8088 200, 8089 401 (no creds), ssl_verify_result 0; without CA exit 60. Inside:
  splunk-init verified TLS to splunk:8089.
- G1: healthy; REST login as admin ok; web UI 303 -> /en-US/; ports only on 127.0.0.1; trial licence quota
  524288000 B/day, expires 2027-02-04. Image 7.82 GB unpacked; S: 29.5 -> 18.78 GB after pull.
- TxnWatch.Observability "depends on Serilog only" -> plus Serilog.Sinks.Splunk, Microsoft.Extensions.Configuration.Binder
  and Microsoft.Extensions.Logging.Abstractions (options binding, the LogDecision line). No TxnWatch project refs.
- btool must run as the splunk user (`docker exec -u splunk`): as root/ansible it shows only defaults.
- splunk-ansible also enables [splunktcp://9997] (not published) and writes an sslPassword in server.conf.
- Message text: HEC formatter renders {Message:l}, not :lj (Guid quoted otherwise). Found in the commit-4 live run.
- Windows rebooted at 18:11 mid-build (Docker Desktop then not running; containers exit 137). CLAUDE.md recipe worked.

### Facts measured
- Splunk RAM ~1.45 GiB / 2 GiB limit at first start. Docker VM 7.47 GiB.
- Commit 3 live: 20 s stream, 120 produced/processed, masking check 0 raw ids, licence today 4.9 KB at that point.
- Commit 4 live: demo all = 30 transactions, 30/30 traces span both services, 4 alerts on the 4 `<- alert` TraceIds;
  demo broken = 4 DeadLettered with the producer's TraceId; broken-overflow shows 3 attempt spans (3 SpanIds).
- Test counts: commit 3 = 1000 cases green (3 min, integration 2m52s).
