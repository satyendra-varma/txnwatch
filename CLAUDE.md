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



\## Commands

\- Infra: `docker compose up -d`

\- Build and test: `dotnet build`, `dotnet test`

\- Generator: `dotnet run --project src/TxnWatch.Generator` (demos: `-- demo list`, `-- demo <scenario>`, `-- demo all`)

\- Monitor: dotnet run --project src/TxnWatch.Monitor (report: -- report)

