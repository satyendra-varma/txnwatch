\# TxnWatch: notes for Claude Code



Learning demo: .NET 10 AML transaction monitoring with Kafka. I'm preparing for a senior .NET interview with a bank's Fraud/AML team, so every decision must be explainable.



\## Read first

\- BUILD\_NOTES.md: every decision, its reason, and the simplifications. Keep these decisions unless a brief changes them.

\- README.md: how to run everything.



\## Standing rules

\- Never push, open PRs or touch GitHub. Commit locally on a feature branch; I push and merge myself.

\- Don't create git worktrees; work in this folder. (Last time a worktree folder stayed locked on Windows.)

\- Windows + PowerShell. Repo and Docker data are on S:, which is low on space: check free space before pulling images and stop if it's under 2 GB.

\- Free tools only. Warn me before anything that could cost money.

\- Bind every published Docker port to 127.0.0.1. Kafka is advertised on 127.0.0.1:9092 because Windows resolves localhost to ::1 first.

\- Kafka UI runs on 8081 via .env (8080 is taken on my machine).

\- Pin image tags and package versions; never `latest`. Packages go in Directory.Packages.props.

\- Shell scripts keep LF line endings (see .gitattributes).

\- Git Bash rewrites container paths: prefix docker exec commands with MSYS\_NO\_PATHCONV=1.

\- BUILD\_NOTES gets an entry per decision: what, why, and "Simplification: …" when something isn't production-grade. Never describe anything as built when it isn't.

\- Explain Kafka concepts by comparing them with RabbitMQ/MassTransit, which I know.

\- Finish each milestone with: `dotnet test` green, a summary, `docker system df`, and free space on S:.

\- PostgreSQL runs on 127.0.0.1:5435 via .env (5432 is a native Windows PostgreSQL service; 5433–5434 belong to other containers).

\- Plans: save the approved plan to docs/plans/M<n>-plan.md, then build from that file in a fresh session.

\- Sub-agents build with --artifacts-path under .artifacts/ (git-ignored); delete it at the end.

\- Never stop or reconfigure the native `postgresql-x64-15` Windows service, or other projects' containers (`bodychiselers-dev-*`). Only touch `txnwatch-*` containers and volumes.

\- Stop a monitor with Ctrl+C: it commits and leaves the group in about a second. Killing the process, or closing the terminal tab it runs in, is a hard kill: the next monitor in the group then waits ~45 s for the session timeout.

\- Git's "LF will be replaced by CRLF" warnings are expected (core.autocrlf=true; files are LF in the index and in the working tree). Don't change line endings.

\- Don't leave the generator stream running with Splunk up: the licence allows 500 MB/day (a day of the stream at Debug is about 350 MB), and repeated licence warnings block search. Stop the stream with Ctrl+C as soon as a check is done.

\- Splunk is opt-in (compose profile `splunk`): web UI 127.0.0.1:8000, HEC 8088, splunkd REST 8089. The admin password and the HEC token come from .env.



\## Commands

\- Infra: `docker compose up -d`

\- Build and test: `dotnet build`, `dotnet test`

\- Generator: `dotnet run --project src/TxnWatch.Generator` (demos: `-- demo list`, `-- demo <scenario>`, `-- demo all`)

\- Monitor: dotnet run --project src/TxnWatch.Monitor (report: -- report)

\- After a Windows reboot, Docker Desktop doesn't start by itself: `Start-Process "C:\Program Files\Docker\Docker\Docker Desktop.exe"`, wait until `docker info` answers, then `docker compose up -d`.

\- One integration test class, after `dotnet build`: `tests/TxnWatch.IntegrationTests/bin/Debug/net10.0/TxnWatch.IntegrationTests.exe -class TxnWatch.IntegrationTests.DatabaseOutageTests` (or `-method <full name>`; add `-showLiveOutput` to see test output). Docker must be running. `-list tests` on a test exe lists methods; case counts come from the `dotnet test` summary.

\- Kafka UI's REST API for scripted checks (cluster name `txnwatch-local`): `http://127.0.0.1:8081/api/clusters/txnwatch-local/consumer-groups/aml-monitor` (state, lag); DLQ records with headers: `http://127.0.0.1:8081/api/clusters/txnwatch-local/topics/transactions.dlq/messages/v2?mode=EARLIEST&limit=50`.

\- Splunk: `docker compose --profile splunk up -d` (a first start on new volumes takes up to 15 min; `docker compose --profile splunk ps -a` until `splunk` is healthy and `splunk-init` Exited (0)). The HEC token into user-secrets, once per machine: `./scripts/Set-SplunkDevSecrets.ps1`.

\- Splunk end-to-end tests (compose Splunk running): `$env:TXNWATCH_SPLUNK_E2E = '1'; dotnet test --project tests/TxnWatch.IntegrationTests; Remove-Item Env:TXNWATCH_SPLUNK_E2E`. Without the variable they report themselves skipped.

\- Splunk REST search from a script, the password staying inside the container (Git Bash): `MSYS_NO_PATHCONV=1 docker exec -i txnwatch-splunk bash -c 'printf "user = \"admin:%s\"\n" "$SPLUNK_PASSWORD" | curl -s -K - --cacert /opt/txnwatch-certs/txnwatch-dev-ca.pem https://localhost:8089/services/search/jobs/export --data-urlencode "search=search index=txnwatch | stats count by service" -d output_mode=csv -d earliest_time=-24h'`. Today's licence use: the same with `search index=_internal source=*license_usage.log type=Usage | stats sum(b) by idx` and `earliest_time=@d` (Splunk's day is UTC).

\- Splunk's config and logs need the splunk user: `docker exec -u splunk txnwatch-splunk /opt/splunk/bin/splunk btool <conf> list --debug`; splunkd's log is /opt/splunk/var/log/splunk/splunkd.log.



\## Status (2026-12-05)

\- M1 and M2 are merged to main (PR #2). M3 (Splunk and one TraceId end to end) is built on branch `m3-splunk`, not pushed: commits 0–8 done; commit 9 (agent C's review and the queued fixes: SplunkSinkSettings.Check, Splunk's stop\_grace\_period, a request timeout on the HEC sink, the index bucket sizes) is next. Plan and handover: docs/plans/M3-plan.md, docs/plans/M3-progress.md.

\- The local stack keeps every earlier run, so the report covers all of it: 19,522 messages in `transactions` at the end of M3's runs, 19,508 rows in PostgreSQL (17,907 with a trace\_id), 221 alerts. The DLQ has 22 records for 14 distinct messages: M2's 18 (the 2-monitor Classic demo's group `aml-monitor-classic` dead-lettered 10 messages again) plus M3's `demo broken`. 2 early dev-time broken messages without an `x-demo-scenario` header show up in the report as normal traffic "sent but not stored". Splunk's index `txnwatch` holds everything since M3 commit 3. For a clean slate, see "Start over" in the README.
