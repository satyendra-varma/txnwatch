# TxnWatch M4: TxnWatch.Api protected by Microsoft Entra ID

## Context
M1–M3 are on `main`: the generator produces to Kafka, the monitor raises alerts into PostgreSQL, and logs with one
TraceId per transaction go to Splunk. Nothing can read or close an alert yet. M4 adds **TxnWatch.Api**, a small
ASP.NET Core Minimal API where a signed-in human reviewer lists AML alerts and closes them. It is protected by
Microsoft Entra ID with two app roles. It also adds a by-hand portal guide (`docs/entra/setup-by-hand.md`) and a
re-runnable Azure CLI script (`scripts/Setup-Entra.ps1`) with a read-only `-Check` mode.
Done = no token → 401; a Reader closing an alert → 403; a Reviewer closing an alert → 200, with who, when, outcome
and reason recorded.
This is interview prep, and Entra is new to the user: every Entra concept gets a BUILD_NOTES entry that compares it
with their own JWT + RBAC setup.

Working rules (CLAUDE.md): branch `m4-entra` from `main`, in this folder, no worktree. Commit locally; never push
or open PRs. Every port on loopback. Pin versions (Directory.Packages.props). Check S: free space before pulling
(11.4 GB free on 2026-12-07; stop under 2 GB). Only touch `txnwatch-*` containers and volumes. Sub-agents build with
`--artifacts-path .artifacts/<agent>`; delete `.artifacts/` at the end. Don't install software or run
`dotnet dev-certs https --trust`, `az login` or the Entra script against the real tenant: tell the user the command.

Workflow: this file is saved word for word to `docs/plans/M4-plan.md` and committed on `m4-entra`. The build
happens in a fresh session from that file. The original brief is Appendix A; the final checker checks every rule in
it.

## Chosen variations (user's picks, 2026-12-07)
1. **Handlers: (b) common interfaces + explicit registration.** `ICommandHandler<TCommand, TResult>` and
   `IQueryHandler<TQuery, TResult>` (one method, `HandleAsync(message, ct)`). Every handler is registered by hand in
   one method, `AddAlertHandlers()`, with no assembly scanning. One decorator per interface
   (`ValidatingCommandHandler`, `ValidatingQueryHandler`) runs the FluentValidation validators for the message
   before the inner handler. That is what MediatR's pipeline behaviour gave us, in about 30 lines and no library.
   Rejected: (a) concrete handlers, because commands/queries would be only a naming convention, with no shared
   pipeline. (c) Mediator, because it adds a dependency and `Send()` hides which handler runs.
2. **Token validation: (b) plain `AddJwtBearer` with explicit settings.** The user's own JWT setup, with one
   change: the signing keys come from Entra's OpenID metadata (JWKS) instead of a secret. BUILD_NOTES has a table of
   what Microsoft.Identity.Web would add and when to switch: on-behalf-of calls to downstream APIs, token caching,
   certificate or managed-identity credentials, multi-tenant issuer validation. Microsoft.Identity.Web is what most
   Azure bank teams use; plain JwtBearer teaches more, and M4 calls no downstream API.
3. **Model sharing: (a) new `src/TxnWatch.Persistence`.** It holds the DbContext (renamed `TxnWatchDbContext`), the
   row classes, the naming convention, the design-time factory and **the migrations**. Monitor and Api both reference
   it. The Monitor stays the schema owner: only its `DatabaseInitializer` applies migrations (Development), the API
   never does. Migration IDs don't change, so existing databases notice nothing.
   Rejected: (b), because the API would pull in Kafka, Polly, hosted services and the Monitor's appsettings.json.
   (c) an API-owned read model, because one table would be mapped twice.
4. **Handler unit tests: SQLite in-memory** (my addition). Fast, no Docker, and it proves now that the API's queries
   translate on M5's provider. It needs one SQLite-only `DateTimeOffset` converter in the shared model (SQLite can't
   compare or order `DateTimeOffset`), which M5 needs anyway. PostgreSQL (Testcontainers) still covers concurrency
   and the real schema in the integration tests.

Also decided in planning (the user saw these with the picks): the docs UI is Scalar, with Swagger UI as the fallback
(gate G2). The port is `https://localhost:7243`. Concurrency uses a conditional `UPDATE … WHERE status = 'Open'`.
`closed_by` splits into `closed_by_oid` and `closed_by_name`, with a check constraint. The docs client asks for
`openid profile api://<api>/Alerts.Access`. Microsoft Graph `User.Read` is removed from both app registrations.

## User's notes on approval (2026-12-07, verbatim)
1. When you stop at G2, give me a short numbered list of exactly what to do and what to report back (never tokens or passwords), then wait.
2. BUILD_NOTES: add "How one request flows through the API": the middleware order (exception handler → status pages → authentication → authorization → endpoint → validation decorator → handler), in plain words, marking where 401, 403, 400, 404 and 409 come from.
3. In Cqrs/, put a short comment at the top of the registration method explaining how DI picks a handler by its generic type and how the decorator wraps it. I'm learning this pattern.

Where each note lands: (1) Gates → G2; (2) Design → API behaviour → Pipeline, and Docs → BUILD_NOTES; (3) Design
→ API behaviour → Handlers.

## Facts (Haiku agent and my checks, 2026-12-07; re-check pins at restore)
| Item | Fact | Status |
|---|---|---|
| .NET line | .NET 11 shipped in Nov 2026. JwtBearer, OpenApi, Mvc.Testing and EF health checks are now 11.0.0 (net11 only). Stay on **10.0.15** (matches EF Core 10.0.15). SDK 10.0.404 installed, global.json 10.0.100 rollForward latestFeature | verified |
| Packages | `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.15; `Microsoft.AspNetCore.OpenApi` 10.0.15 (uses Microsoft.OpenApi **2.x**, not the 3.x of .NET 11 samples); `Microsoft.AspNetCore.Mvc.Testing` 10.0.15; `Microsoft.IdentityModel.*` **8.25.0** (2026-12-02); `Scalar.AspNetCore` 3.4.3 (MIT); `FluentValidation` 12.2.0 (Apache-2.0); `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15; `Serilog.AspNetCore`: latest 10.x (check); Swashbuckle.AspNetCore 11.0.1 (fallback only) | verified, except OpenApi 10.0.15, Serilog.AspNetCore and SwaggerUI: check |
| Not used | `FluentValidation.AspNetCore` is deprecated (wire by hand). `AspNetCore.HealthChecks.NpgSql` is stale (9.0.0, net8). `Microsoft.Identity.Web` 4.18.0 supports net10 (not picked) | verified |
| MediatR | 15.0.0. Since v13 (July 2025) dual-licensed: RPL-1.5 or Lucky Penny commercial; licence key required. Community edition free under US$5M gross annual revenue, plus non-profits, education, non-production. 12.5.0 reported as the last Apache-2.0 release. A bank needs a paid licence | secondary sources agree; confirm from the official Lucky Penny page (G8) |
| Alternatives | Mediator (martinothamar) 3.0.2, MIT, source-generated, keeps `Send()`. Immediate.Handlers 4.4.0, MIT | verified |
| v2 tokens | `iss` = `https://login.microsoftonline.com/{tid}/v2.0`; `aud` = the API's client ID GUID (not `api://…`); `scp` = space-separated delegated scopes (user tokens only); `roles` = app roles; `oid`, `tid`. `name` and `preferred_username` need the `profile` scope | verified |
| App roles | Member types "Users/Groups" or "Applications". Group assignment needs a paid plan (P1/P2): exact wording unverified; the Free tier's picker shows it | check in the portal; record |
| Assignment required | Only assigned users can sign in. Expected error for others: AADSTS50105 | intent verified; token behaviour checked at G4 |
| Security defaults | No 14-day MFA grace since 2024-07-29: a new user registers Microsoft Authenticator at first sign-in. Device-code flow blocked on new tenants since 2026-07-01. Azure mandatory MFA phase 2 covers ARM create/update/delete, not Graph (`az ad`) | verified |
| Portal names | Entra admin center: Entra ID > App registrations / Enterprise apps / Users; blades Expose an API, App roles, API permissions (+ Grant admin consent for <tenant>), Authentication, Manifest, Users and groups, Properties > Assignment required? | verified (docs); check live blade names |
| az CLI | `az ad app create --display-name --sign-in-audience AzureADMyOrg --requested-access-token-version 2 --app-roles @file`; `--identifier-uris api://<appId>`. **No flag** for delegated scopes or SPA redirect URIs → `az rest --method PATCH https://graph.microsoft.com/v1.0/applications/{objectId}`. A scope or role must be disabled (`isEnabled=false`) and saved before it can be removed. `az ad app permission add --api-permissions <scopeId>=Scope`. `az ad sp create --id <appId>`; `az ad sp update --set appRoleAssignmentRequired=true`. User ↔ role: Graph `POST /servicePrincipals/{apiSpId}/appRoleAssignedTo` `{principalId, resourceId, appRoleId}` (list with GET). Admin consent: Graph `oauth2PermissionGrants` (`consentType: AllPrincipals`) | verified, except the update/GET forms: check |
| SPA + PKCE | Browser-side code redemption needs the redirect URI on the **Single-page application** platform (otherwise AADSTS9002326 / CORS error). `code_challenge_method` is required for SPAs. No client secret can be used from a browser origin | verified |
| Scalar | `MapScalarApiReference(o => o.AddPreferredSecuritySchemes("Entra").AddAuthorizationCodeFlow("Entra", f => { f.ClientId; f.Pkce = Pkce.Sha256; f.SelectedScopes }))`. The scheme name must exist in the OpenAPI document. Redirect URI default **not documented** | shape verified; redirect URI checked at G2 |
| Machine | `az` installed (C:\Program Files\Microsoft SDKs\Azure\CLI2); **pwsh not installed** → the script targets Windows PowerShell 5.1. Dev cert exists, **not trusted** (user runs `dotnet dev-certs https --trust`). Port 7243 free and outside Hyper-V's excluded ranges. `dotnet-ef` 10.0.15 in the local tool manifest | measured 2026-12-07 |

## Design

### Projects
- **New `src/TxnWatch.Persistence`** (class library; references Domain; packages EF Core + Npgsql provider):
  - Moved from the Monitor, with namespace `TxnWatch.Persistence`: `MonitorDbContext` → `TxnWatchDbContext`,
    `TransactionRow`, `AlertRow`, `SnakeCaseNamingConvention`, `PostgresPrecision` (from Monitor.Processing),
    `DatabaseOptions` + validator (message made app-neutral), `MonitorDbContextFactory` → `TxnWatchDbContextFactory`,
    `Migrations/` (IDs `20261203021653_InitialCreate` and `20261206011938_AddTraceIds` unchanged; update the
    `[DbContext]` attributes and the snapshot). Types become `public`.
  - `AddTxnWatchDatabaseOptions(configuration)`: the shared, validated connection-string options. Each app registers
    its own context lifetime: the Monitor keeps `AddDbContextFactory` (one context per unit of work); the API uses
    `AddDbContext` (scoped per request, `NoTracking` by default).
  - Stays in the Monitor: `DatabaseInitializer` (the only `MigrateAsync` caller), the report, everything Kafka.
  - New command (README, CLAUDE.md): `dotnet ef migrations add <Name> --project src/TxnWatch.Persistence --startup-project src/TxnWatch.Monitor`.
- **New `src/TxnWatch.Api`** (`Microsoft.NET.Sdk.Web`; `<UserSecretsId>txnwatch-dev</UserSecretsId>`, shared with
  M3; references Persistence, Domain, Observability; `public partial class Program`). Folders:
  `Security/` (Entra options, JwtBearer setup, policies, `Reviewer`), `Cqrs/` (interfaces, decorators,
  registration), `Alerts/` (one file per query or command: message, validator, handler, response, plus
  `AlertsEndpoints`), `Errors/` (Problem Details, exception handlers), `Health/`, `OpenApi/`, `ApiLog.cs`.
- `TxnWatch.slnx` gets both projects. **docker-compose.yml: unchanged.** The API runs on the host with `dotnet run`,
  like the monitor; containerising it is M5/M6.

### Data: migration `AddAlertReview` (generated in Persistence, applied by the Monitor in Development)
- New enum `AlertOutcome { FalsePositive, Escalated }` in `TxnWatch.Domain.Rules`, next to `AlertStatus`. Stored as
  its name (existing convention).
- `alerts` changes:
  - Rename `closed_by` → `closed_by_name`, `varchar(200)`. It was never written: nothing closed alerts before M4.
  - Add `closed_by_oid uuid NULL`, `outcome varchar(32) NULL` and `close_reason varchar(1000) NULL`.
  - Check constraint `ck_alerts_review_fields`. Open means closed_at, closed_by_oid, closed_by_name, outcome and
    close_reason are all null. Closed means closed_at, closed_by_oid, outcome and close_reason are all not null.
    `closed_by_name` may be null: the oid is the audit key, the name is a readable snapshot (gate G3). The database
    refuses a half-closed alert, whatever code writes it.
  - Index `(status, created_at)` for the reviewer queue (default: Open, newest first).
- `AlertRow` gains `ClosedByOid`, `ClosedByName`, `Outcome`, `CloseReason`.
- **SQLite-only converter** in `TxnWatchDbContext.ConfigureConventions`. When the provider is SQLite (checked by
  provider name, so Persistence has no SQLite package), `DateTimeOffset` gets `DateTimeOffsetToBinaryConverter` so
  it can be compared and ordered. The Npgsql model is unchanged; the "no pending model changes" test proves it.
- **Concurrency: conditional update, no extra column.** The close handler runs
  `ExecuteUpdateAsync(… WHERE id = @id AND status = 'Open')`.
  - 1 row → we closed it.
  - 0 rows → re-read the row: missing → NotFound; Closed → AlreadyClosed with its stored who and when.
  - Why: PostgreSQL row-locks the first UPDATE. The second waits, then re-checks `status = 'Open'` under READ
    COMMITTED and matches 0 rows. The guard is the business rule itself ("only an open alert can be closed").
  - Provider-neutral (SQLite serializes writes), and one round trip on the happy path.
  - BUILD_NOTES compares it with a row version (`xmin`, PostgreSQL-only) and with ETag/If-Match, which you'd use
    for editing (lost updates), not for a one-way state change.
- Timestamps: `closed_at` comes from the injected `TimeProvider`, truncated to microseconds with `PostgresPrecision`.
  The 200 response then equals the stored value.
- Simplification: the API connects as the same database user as the Monitor (DDL rights). Production would use a
  role with SELECT on `alerts`/`transactions` and column-level UPDATE on the six review columns only, through a
  managed identity (M5).

### Entra objects (single source of truth: `scripts/entra/txnwatch-entra.json`)
The manifest holds every name and value. The script reads it, the guide quotes it, the API's constants must equal
it, and a unit test checks all three.
- **"TxnWatch API"** (app registration):
  - Single tenant (`AzureADMyOrg`), identifier URI `api://{appId}`, `api.requestedAccessTokenVersion = 2`.
  - No redirect URIs, no secrets, no `requiredResourceAccess` (Graph User.Read removed: the API calls nothing).
  - Scope `Alerts.Access`: type `Admin` ("Admins only"), enabled, with an admin consent display name and description.
  - App roles: `Alerts.Reader` ("Alerts reader", "List and view AML alerts") and `Alerts.Reviewer` ("Alerts reviewer",
    "List, view and close AML alerts"). Allowed member types: `User`.
  - Its service principal (enterprise app) has `appRoleAssignmentRequired = true`.
- **"TxnWatch API Docs"** (app registration, public client):
  - SPA platform redirect URI = the docs page URL, expected `https://localhost:7243/scalar/v1` (confirmed at G2).
  - No implicit grant, no secret, no certificate.
  - `requiredResourceAccess`: TxnWatch API `Alerts.Access` (Scope) and Microsoft Graph delegated `openid`, `profile`
    (`name` in the access token needs `profile`). Admin consent for all three (`oauth2PermissionGrants`, AllPrincipals).
  - BUILD_NOTES: pre-authorizing the client on the API ("Authorized client applications") is the alternative.
- **Users** (created by the user in the portal; the script never creates users or touches passwords):
  `txnwatch-reader@<initial domain>` → `Alerts.Reader`; `txnwatch-reviewer@<initial domain>` → `Alerts.Reviewer`.
  Direct user assignment, because group assignment needs P1/P2.
- Never touched: directory-wide settings (security defaults, Conditional Access, user settings), any object whose
  display name doesn't start with "TxnWatch", any user whose UPN doesn't start with "txnwatch-".

### Portal guide `docs/entra/setup-by-hand.md` (sub-agent A)
Numbered steps in the Microsoft Entra admin center. Each step gives what to click, the value (quoted from the
manifest), what it does, and **"In your JWT world"**: a one-line mapping to the user's own JWT + RBAC (for example,
"app role = a row in your Roles table; the `roles` claim = what your token service wrote from it"). Each section ends
with **"Check your work"**.
0. Before you start: which directory (Overview → Tenant ID), your role (Global Administrator), cost (none: no
   subscription resources), security defaults stay on, Azure CLI present (`az version`), dev cert trusted.
1. Create the two test users (Users > All users > New user). You set the passwords; never write them down in the
   repo or paste them into chat. Check: both appear, Account enabled.
2. Register "TxnWatch API" (single tenant, no redirect URI). Check: note the Application (client) ID and Directory
   (tenant) ID.
3. Expose an API: accept `api://{clientId}`, add scope `Alerts.Access` (Admins only). Check: the scope shows Enabled.
4. App roles: `Alerts.Reader` and `Alerts.Reviewer` (Users/Groups). Check: both enabled with the exact values.
5. Manifest: `api.requestedAccessTokenVersion` → 2 (v1 vs v2: different `iss` and `aud`). Check: save succeeded.
6. API permissions: remove the default Microsoft Graph User.Read. Check: the list is empty.
7. Enterprise apps > TxnWatch API: Properties > Assignment required? = Yes. Users and groups: reader →
   Alerts.Reader, reviewer → Alerts.Reviewer (groups are greyed out on Free: P1). Check: two rows, right roles.
8. Register "TxnWatch API Docs": Authentication > Add a platform > Single-page application > the redirect URI. No
   implicit grant boxes, no secret. Check: the platform reads "Single-page application"; Certificates & secrets is
   empty.
9. API permissions on the docs app: remove User.Read; add TxnWatch API > Delegated > Alerts.Access; Microsoft Graph
   > Delegated > openid, profile; Grant admin consent for <tenant>. Check: three rows, all "Granted".
10. Run `scripts/Setup-Entra.ps1 -Check` (all OK), then `-WriteUserSecrets` (or the three `dotnet user-secrets set`
    commands by hand).
11. First sign-in per test user, in a private window: password change if required, then Authenticator registration
    (security defaults; no skip). Both accounts can live in one Authenticator app.
12. Sign in through the docs page. Check: the admin (unassigned) gets AADSTS50105; the reader gets a token.
13. Decode the reader's and the reviewer's tokens at jwt.ms. Find `aud` (= API client ID), `iss` (your tenant, v2.0),
    `scp` (`Alerts.Access`), `roles`, `oid`, `tid`, `ver`, `exp`, and compare them with one of your own JWTs. A
    token is a bearer credential: only test users' tokens, and they expire in 60–90 minutes.
- Troubleshooting table: AADSTS50105 (not assigned), 65001 (no consent), 9002326 (redirect not on the SPA platform),
  50011 (redirect URI mismatch), 500011 (resource not found: wrong tenant or app ID URI).

### Script `scripts/Setup-Entra.ps1` (sub-agent A)
- Runs on **Windows PowerShell 5.1** and pwsh 7: no `??`, no ternaries, no `&&`. `Set-StrictMode -Version Latest`,
  `$ErrorActionPreference = 'Stop'`, `[CmdletBinding(SupportsShouldProcess)]`.
- Parameters:
  - `-Check`: read-only. Write helpers throw if it's set.
  - `-TenantId`: default from `az account show`; refuses if the signed-in tenant differs.
  - `-ReaderUpn` / `-ReviewerUpn`: default `txnwatch-reader@` / `txnwatch-reviewer@` + the initial domain (Graph
    `/organization`).
  - `-ApiPort` (default from the manifest), `-WriteUserSecrets`, `-Force`.
- Every `az` call goes through one wrapper, which checks `$LASTEXITCODE` and parses `-o json --only-show-errors`.
  Graph bodies go through UTF-8-without-BOM temp files (`--body "@file"`), because PS 5.1 mangles quotes in native
  arguments; the files are deleted in `finally`.
- Create mode, in order, each step idempotent (find by exact display name; more than one match → stop with
  "ambiguous"):
  1. API app (identifier URI, token version 2, scope, roles).
  2. API service principal, Assignment required.
  3. Docs app (SPA redirect URIs, permissions).
  4. Docs service principal.
  5. Admin consent grants.
  6. Users: looked up only. A missing user → "create it in the portal (guide step 1)"; role assignments are skipped
     and the run exits non-zero.
  7. Role assignments.
- Changing a scope or role that is in use (disable → save → change) and removing anything extra (redirect URIs,
  roles, permissions, grants, assignments) happen **only with `-Force`**. Without it they're reported.
- Report: one line per check, `OK` / `CREATED` / `UPDATED` / `MISSING` / `DIFFERS` / `EXTRA` / `FAIL`, then the
  tenant and client IDs (not secrets).
  - Exit 0: everything matches.
  - Exit 1: drift (MISSING/DIFFERS/FAIL).
  - Exit 2: preflight (not logged in, wrong tenant, az missing).
  - EXTRA is a warning, except security findings, which FAIL: a secret or certificate on the docs app, implicit
    grant on, Assignment required off.
- `-WriteUserSecrets`: `dotnet user-secrets set --id txnwatch-dev` for `Entra:TenantId`, `Entra:ApiClientId` and
  `Entra:DocsClientId`.
- Never: `az login`, user creation, passwords, directory policies, deleting apps or service principals.

### API behaviour
- **Endpoints**: the `/alerts` group requires policy `ReadAlerts`.
  - `GET /alerts`: `[AsParameters]` `status` (Open | Closed | All, default Open), `rule`, `from`/`to` (on
    `created_at`; from inclusive, to exclusive), `page` (≥1), `pageSize` (1–100, default 25). Ordered `created_at
    DESC, id DESC`. Returns `{ items, page, pageSize, totalCount }`.
    Simplification: offset paging; a live queue shifts pages as alerts arrive. Keyset paging with an opaque cursor is
    the production answer (deferred: it needs a provider-specific row-value comparison).
  - `GET /alerts/{id:guid}`: the alert, its transaction (amount, currency, type, channel, country, occurred_at,
    partition, offset), related transaction ids, review fields, `traceId`, and `splunkSearchUrl`. The link is
    `{Alerts:SplunkWebUrl}/en-US/app/txnwatch/search?q=<escaped | savedsearch "TxnWatch - follow a trace" trace_id=…>`
    plus a time range covering the 14-day retention. It's null when there's no trace id (pre-M3 alerts) or no URL is
    configured (base appsettings; Development: `http://127.0.0.1:8000`).
  - `POST /alerts/{id:guid}/close`: also requires `ReviewAlerts`. Body `CloseAlertRequest(AlertOutcome? Outcome,
    string? Reason)` with `[JsonUnmappedMemberHandling(Disallow)]`, so a body carrying `closedBy`/`closedAt` gets a
    400 naming the field.
    - The reviewer comes from the token (`Reviewer.FromPrincipal`: `oid` as GUID, `name`), the time from
      `TimeProvider`.
    - Responses: 200 `{ id, status, outcome, closedAt, closedBy { oid, name } }`; 404; 409 Problem Details "Alert
      already closed" with extensions `closedBy` (name, oid) and `closedAt`.
  - `GET /health/live` (no checks) and `GET /health/ready` (`DatabaseReadyCheck`: `CanConnectAsync` and no pending
    migrations, 5 s timeout). Both `AllowAnonymous`; the body is only `Healthy`/`Unhealthy` with 200/503.
    "Ready" includes the schema because the API never migrates: it must refuse traffic while the schema is behind. At
    startup one line logs the latest applied migration, or a warning naming what's pending ("start the Monitor in
    Development, or run the bundle"). Startup isn't blocked.
- **Pipeline order** in Program (user's note 2), and where each status comes from:
  1. `UseExceptionHandler`: turns a `ValidationException` (from the decorator) or a binding failure into a 400 and
     any other exception into a bare 500.
  2. `UseStatusCodePages`: gives a body-less 401/403/404/405 a Problem Details body.
  3. `UseSerilogRequestLogging`: one line per request, with its final status.
  4. `UseAuthentication`: reads the bearer token and builds the user, or leaves the request anonymous. It never
     rejects anything itself.
  5. `UseAuthorization`: checks the endpoint's policy (or the fallback). No valid token → **401** (a challenge,
     written by JwtBearer with `WWW-Authenticate`). Valid token but missing scope or role → **403** (a forbid).
  6. The endpoint: binds route, query and body; a binding failure → **400**. It builds the command or query (the
     reviewer comes from the token).
  7. The validation decorator: runs the FluentValidation validators; failure → **400** (through step 1).
  8. The handler: returns NotFound → **404**, AlreadyClosed → **409**, or the result → 200. The endpoint maps the
     result to TypedResults.
  - The docs page and health endpoints sit at step 6 with `AllowAnonymous`, so step 5 lets them through.
- **Handlers**: `ListAlertsHandler`, `GetAlertHandler` (`IQueryHandler`), `CloseAlertHandler` (`ICommandHandler`).
  - `AddAlertHandlers()` in `Cqrs/` (user's note 3) starts with a short comment explaining the pattern:
    - DI keys services by their full closed generic type. An endpoint asking for
      `ICommandHandler<CloseAlert, CloseAlertResult>` gets the one registration for exactly that type, so the
      compiler-checked type is the routing (no `Send()`, no reflection).
    - Each registration is a factory that builds the concrete handler, then wraps it:
      `new ValidatingCommandHandler<CloseAlert, CloseAlertResult>(inner, validators)`. The endpoint receives the
      decorator, which validates and then calls the inner handler.
    - Adding a handler = one line here. Endpoint parameters use `[FromServices]`, so a missing registration is never
      mistaken for a request body. An integration test resolves every handler interface from the built container,
      so forgetting a line fails a test, not a reviewer's first request.
  - `CloseAlert(Guid AlertId, AlertOutcome? Outcome, string? Reason, Reviewer By)` returns a result union:
    `Closed(…)`, `NotFound`, `AlreadyClosed(oid, name, at)`. The endpoint maps it to TypedResults.
  - Invalid input is the caller's bug: the decorator throws `ValidationException`. NotFound and AlreadyClosed are
    expected outcomes, so they are values. BUILD_NOTES explains the split.
  - Validators: close (outcome required; reason required, trimmed length 10–1000); list (page, pageSize ≤
    `Alerts:MaxPageSize`, from < to, rule ≤ 64 chars). Registered explicitly as `IValidator<T>`, no scanning.
  - Queries are LINQ only: no raw SQL, no `EF.Functions` from Npgsql.
- **Authentication** (`AddEntraJwtBearer`, options `Entra` section validated on start: `TenantId`, `ApiClientId`
  GUIDs; `DocsClientId` GUID required in Development; placeholders fail with "run scripts/Setup-Entra.ps1
  -WriteUserSecrets"):
  - `Authority = {Instance}{TenantId}/v2.0`: keys from its OpenID metadata (JWKS), refreshed automatically.
    `RequireHttpsMetadata = true`. `MapInboundClaims = false`: `scp`, `roles` and `oid` keep their names.
  - A **fresh `TokenValidationParameters`**:
    - `ValidIssuer` = `https://login.microsoftonline.com/{tid}/v2.0`, `ValidAudience` = ApiClientId (the GUID).
    - `ValidAlgorithms = ["RS256"]`; issuer, audience, lifetime and signing key all validated; signed tokens and
      expiry required.
    - `ClockSkew = 2 min`.
    - `RoleClaimType = "roles"`. `NameClaimType = "oid"`: anything that logs `User.Identity.Name` logs the oid, never
      a name.
    - Because it's a fresh instance, keys configured under `Authentication:Schemes:Bearer:SigningKeys` (the
      `dotnet user-jwts` mechanism) are ignored. A test proves it.
  - `IncludeErrorDetails` only in Development. `OnAuthenticationFailed` logs the failure type only (EventId 4003),
    never the token. IdentityModel's `ShowPII`/`LogCompleteSecurityArtifact` stay false (asserted by a test).
  - A v1 token fails the issuer check. An app-only token (roles, no `scp`) fails the scope requirement → 403. App-only
    is the documented service-to-service alternative, not built.
- **Authorization** (`AddTxnWatchAuthorization`; constants in `Security/Entra.cs` = the manifest):
  - Requirement `Scope(Alerts.Access)`: the `scp` claim, split on spaces.
  - `ReadAlerts` = authenticated + scope + role in {Alerts.Reader, Alerts.Reviewer}.
  - `ReviewAlerts` = authenticated + scope + role Alerts.Reviewer.
  - Default and **fallback** policy = authenticated + scope, so a new endpoint can't be public by accident.
    Anonymous endpoints are an explicit allowlist (health; docs in Development).
  - Authorization runs before body binding, so a Reader gets 403 whatever the body says.
  - No CORS: same-origin docs page. CSRF doesn't apply: the browser never attaches a bearer token on its own, unlike
    a cookie.
- **Errors (RFC 9457)**:
  - `AddProblemDetails` (instance = method + path; `traceId` included), `UseExceptionHandler`, `UseStatusCodePages`,
    so 401/403/404/405 carry `application/problem+json`.
  - `ValidationExceptionHandler` → 400 `ValidationProblemDetails`, field keys in camelCase.
  - `RouteHandlerOptions.ThrowOnBadRequest = true` plus `BadRequestExceptionHandler`: malformed JSON, unknown enum
    values, unmapped members and bad query values → 400 listing the field (from `JsonException.Path` / the parameter
    name). Gate G7.
  - 500s carry no exception details outside Development.
- **Docs page (Development only)**:
  - `AddOpenApi` + `EntraSecuritySchemeTransformer`: an OAuth2 scheme "Entra", authorization code flow, authorize and
    token URLs of the tenant's v2 endpoints, scopes `api://{ApiClientId}/Alerts.Access`, `openid`, `profile`. A
    security requirement on every operation except the anonymous ones. Microsoft.OpenApi 2.x types (G5).
  - `MapOpenApi()` at `/openapi/v1.json` and `MapScalarApiReference()` at `/scalar/v1`, both `AllowAnonymous` (the
    fallback policy would otherwise block them).
  - Scalar: `AddAuthorizationCodeFlow("Entra")` with `ClientId = DocsClientId`, `Pkce = Sha256`, the three scopes, no
    client secret. Fallback at G2: Swagger UI (`Swashbuckle.AspNetCore.SwaggerUI` only, on the same document,
    `OAuthUsePkce`, redirect `/swagger/oauth2-redirect.html`).
- **HTTPS / port**: `Properties/launchSettings.json`, one profile `https`, `applicationUrl https://localhost:7243`
  (Kestrel's `localhost` = loopback IPv4 + IPv6 only). No HTTP listener, so no redirection or HSTS locally; M5's
  ingress terminates TLS. The dev certificate is trusted by the user (`dotnet dev-certs https --trust`).
- **Logging** (Program mirrors the Monitor's: bootstrap logger, `RateLimitedSelfLog`,
  `SplunkSinkSettings.FromConfiguration`, `AddSerilog` + masking enricher + `TxnWatchSplunk(…, "txnwatch-api", env)`;
  `appsettings.Development.json` points Splunk at `https://127.0.0.1:8088` with the dev CA, like the Monitor):
  - `UseSerilogRequestLogging`: method, path, status, elapsed, plus `UserOid`. No headers, no bodies, no query
    string. `/health/*` at Verbose (M6's probes mustn't eat the Splunk licence). TraceId comes from ASP.NET Core's
    request Activity.
  - Events 4000–4099 (`ApiLog`): `AlertClosed` 4001 (AlertId, Outcome, ReviewerOid, `AlertTraceId` = the
    transaction's trace, so one Splunk search shows the journey and its review, and ReasonLength: never the reason
    text, which can hold customer details). `AlertAlreadyClosed` 4002, `TokenRejected` 4003, `TokenWithoutObjectId`
    4004, `DatabaseSchemaBehind` 4005, `DatabaseSchemaReady` 4006.
  - **Observability, defence in depth**: the central masking (`AccountIdMasking.cs`; the HEC formatter uses the same
    function) also replaces JWT-shaped strings (`eyJ….eyJ….…`) with `[jwt redacted]` and email-shaped strings with
    `[email redacted]` in every string property, message and exception text, for all three apps. Names can't be
    pattern-matched: they are kept out by design (`NameClaimType = oid`, `name` read only for the database) and by
    the log-capture test.
  - Simplification: the close span isn't linked to the alert's trace with an OTel span link (no exporter yet). The
    `AlertTraceId` property is the visible link.
- **Configuration**:
  - `appsettings.json`: `Entra` placeholders; `Alerts` (`DefaultPageSize` 25, `MaxPageSize` 100, no
    `SplunkWebUrl`); Serilog as in the Monitor; no connection string (a test checks).
  - `appsettings.Development.json`: connection string as the Monitor's with `Application Name=txnwatch-api`;
    `SplunkWebUrl`; Splunk sink settings.
  - Tenant and client IDs: user-secrets in Development (`Entra:TenantId`, `Entra:ApiClientId`,
    `Entra:DocsClientId`), env vars (`Entra__…`) elsewhere.
- **M5 SQLite plan** (BUILD_NOTES lists each PostgreSQL-only feature):
  - `uuid[]` → EF primitive collection stored as JSON text (automatic).
  - `DateTimeOffset` compare/order → the converter added now.
  - `numeric(18,2)` → TEXT in SQLite, so the API never orders or sums by amount.
  - Migrations are provider-specific → M5 adds a SQLite migrations assembly (or a demo-only `EnsureCreated`).
    `DatabaseReadyCheck`'s pending-migrations test follows the provider.
  - The conditional UPDATE works (single writer).
  - The check constraint SQL is portable.
  - `char(n)`/`IsFixedLength` is ignored.
  - String equality is case-sensitive in both (BINARY collation).

### Packages (Directory.Packages.props, pinned, with a comment each)
Runtime: `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.15; `Microsoft.IdentityModel.Protocols.OpenIdConnect`
and `Microsoft.IdentityModel.JsonWebTokens` 8.25.0 (explicit: security fixes land in IdentityModel, and JwtBearer's
minimum may be older); `Microsoft.AspNetCore.OpenApi` 10.0.15; `Scalar.AspNetCore` 3.4.3; `FluentValidation` 12.2.0;
`Serilog.AspNetCore` (latest 10.x). Tests: `Microsoft.AspNetCore.Mvc.Testing` 10.0.15;
`Microsoft.EntityFrameworkCore.Sqlite` 10.0.15.

## Tests
- **Unit (`TxnWatch.UnitTests`)**
  - Handlers on **SQLite in-memory**: an open connection kept for the test; schema from `TxnWatchDbContext` via
    `EnsureCreated`.
    - Close: an open alert closes with the reviewer's oid and name and the fake clock's time (µs).
    - Already closed: returns the stored who and when, and the row is unchanged.
    - Unknown → NotFound.
    - List: default Open, newest first, the status/rule/from/to filters, paging and totalCount.
    - Get: details plus the transaction; the Splunk link set or null.
  - Validators (each rule, with its field name). The decorator: invalid → `ValidationException`, inner handler not
    called.
  - `Reviewer.FromPrincipal`: oid and name come from claims; missing or invalid oid → null.
  - Policy → role matrix (roles × scope × authenticated) through a real `IAuthorizationService` built from
    `AddTxnWatchAuthorization`.
  - `EntraOptions` validation. Splunk link builder. JWT and email masking.
  - **Drift test**: the manifest equals the API's constants (scope, roles). Every manifest value appears verbatim in
    the guide. The redirect URI's port equals launchSettings' port. The script contains no hard-coded role or scope
    names (it reads the manifest).
  - Existing model tests updated: snake_case names (new columns, constraint, index) and "no pending model changes"
    (proves the SQLite converter doesn't touch the Npgsql model).
- **Integration (`TxnWatch.IntegrationTests`, folder `Api/`)**: `ApiFactory : WebApplicationFactory<Program>`,
  environment `Testing`. That means no user-secrets and no Splunk sink: an assertion checks the sink is off (G10).
  - Each class gets its own database in `InfrastructureFixture.SharedPostgres`. The test applies migrations (it
    plays the Monitor) and seeds alerts and transactions.
  - **Fake Entra (test project only)**:
    - Fixed fake tenant and API client GUIDs in the factory's in-memory config.
    - An RSA key generated in memory per run, never on disk.
    - A token builder with v2 claims (`aud`, `iss`, `tid`, `oid`, `name`, `preferred_username`, `scp`, `roles`,
      `ver`, `iat`/`nbf`/`exp`) and a knob for each failure.
    - The host override replaces only `JwtBearerOptions.ConfigurationManager` with a
      `StaticConfigurationManager<OpenIdConnectConfiguration>` holding that issuer and key. Audience, issuer,
      lifetime and algorithm rules stay the production ones.
  - Cases:
    - 401 (each with `WWW-Authenticate: Bearer` and a problem+json body): no token; wrong audience; wrong issuer
      (other tenant); expired; not yet valid; signed by another key; HS256 or `alg: none`; v1-style issuer.
    - 403: Reader close; scope missing (app-only style); no role.
    - 200: Reader list and get. Reviewer close → 200, and the row has status Closed, closed_at inside the request
      window, closed_by_oid/name from the token, outcome and reason.
    - 409: a second close, with closedBy and closedAt.
    - 20 simultaneous close pairs (two clients, started together) → exactly one 200 and one 409 per pair, and the
      row holds the winner's oid.
    - 404: unknown alert.
    - 400: missing reason or outcome (fields listed); `closedBy` in the body; `pageSize=1000`; `status=Foo`.
    - Health: live and ready anonymous 200; ready 503 with a bad connection string, body without details.
    - Fallback: every endpoint in `EndpointDataSource` outside the anonymous allowlist returns 401 without a token.
    - Registration: every `ICommandHandler<,>`/`IQueryHandler<,>` the endpoints use resolves from the container, and
      it resolves as the validating decorator.
    - Docs: Development → `/openapi/v1.json` 200 anonymous, with the Entra scheme; Testing/Production → 404.
    - **Production can't accept the test key**: a Production-environment host, configured with
      `Authentication:Schemes:Bearer:SigningKeys` (the user-jwts mechanism) holding the test key. Its resolved
      `JwtBearerOptions` have no static signing keys, a `ConfigurationManager` whose metadata address is the
      tenant's v2 OpenID metadata, `RequireHttpsMetadata` on, and `IncludeErrorDetails` off.
    - Logs: a capturing `ILogEventSink` registered in DI (Program uses `ReadFrom.Services`). No event contains the
      raw token, the user's name or email; the request log carries `UserOid`.
  - **Optional real-token test** `RealEntraTokenTests`, against the running API at `TXNWATCH_API_URL` (default
    `https://localhost:7243`):
    - Reads `TXNWATCH_ENTRA_READER_TOKEN` / `TXNWATCH_ENTRA_REVIEWER_TOKEN`. It reports itself skipped when either is
      missing (same pattern as the Splunk e2e tests).
    - Asserts: no token 401; reader `GET /alerts` 200; reader close → 403; reviewer `GET /alerts` 200; reviewer
      close of a random id → 404 (passed authorization, no data changed).
    - Decodes (without validating) to give readable failures on `aud`/`iss`/`scp`/`roles`. Never prints a token.

## Docs
- **BUILD_NOTES**: update line 4 ("Milestones 1–4 are built") and "Monitor: persistence" (moved to
  TxnWatch.Persistence; new columns).
  - New section **"Entra ID for a JWT + RBAC developer"**, one entry per concept: tenant/directory; app
    registration vs enterprise application (service principal); scope (delegated permission) vs app role; delegated
    vs app-only tokens; auth code + PKCE and why no secret; v2 tokens and what the API validates (signature via
    OpenID metadata, aud, iss, exp, roles, scp); "Assignment required" (with the G4 result); consent: admin consent
    vs pre-authorization, scope type "Admins only"; MFA and security defaults; groups need P1; Entra ID (workforce)
    vs Entra External ID (customers); token lifetime 60–90 min, revocation and CAE (not built); MapInboundClaims and
    claim names.
  - New section **"API"**:
    - **"How one request flows through the API"** (user's note 2): the pipeline order from Design → Pipeline order,
      in plain words, marking where 401, 403, 400, 404 and 409 come from, and comparing each step with the user's
      own JWT + RBAC setup.
    - The MediatR licence (confirmed terms, date) and the handler choice.
    - Plain JwtBearer vs Microsoft.Identity.Web (table).
    - Fallback policy. NameClaimType = oid. IncludeErrorDetails. User-jwts keys ignored.
    - Concurrency (conditional update vs row version vs ETag). Audit fields and the check constraint.
    - Problem Details. Live vs ready health (schema in ready).
    - Offset paging (Simplification). Same DB user (Simplification). No CORS/CSRF.
    - Logging rules and masking. Port 7243. The M5 SQLite plan.
  - Update "Tests and CI", "Verified on this machine" and "Not built yet". M4 leftovers: app-only tokens,
    groups/P1, Conditional Access, OBO, keyset paging, API versioning, rate limiting, reopening alerts, an
    append-only review history table, span links, a least-privilege DB role.
  - Every simplification is marked "Simplification: …".
- **README**: "M4: the alerts API".
  - Prerequisites: Azure CLI (`winget install --exact --id Microsoft.AzureCLI` if missing); `dotnet dev-certs https
    --trust`; `az login --tenant <id> --allow-no-subscriptions` (browser sign-in).
  - Follow the guide or run the script; `-Check`; `-WriteUserSecrets`.
  - Run the API; open `https://localhost:7243/scalar/v1`; sign in.
  - The 401/403/200/409 demo. Inspect a token at jwt.ms; get a token for the optional test (browser DevTools →
    Network → the token response).
  - The AADSTS troubleshooting table.
- **CLAUDE.md**:
  - Commands: run the API; its URL; the docs page; `-Check` / `-WriteUserSecrets`; `dotnet ef migrations add` with
    Persistence + Monitor; the optional real-token test.
  - The user-secrets keys. Port 7243.
  - Standing rules: Entra changes only to TxnWatch* objects and txnwatch-* users; never directory-wide settings;
    never passwords; tokens never in chat or logs.
  - Status: M4 done on `m4-entra` (not pushed), M5 next.

## Commits on `m4-entra` (each builds and tests green)
0. `docs/plans/M4-plan.md` (planning session).
1. Extract TxnWatch.Persistence (moves and renames, no schema change), Monitor and tests updated (G1).
2. `AlertOutcome`, migration `AddAlertReview`, the SQLite converter, model tests (G12).
3. Entra manifest, portal guide and Setup-Entra.ps1 (sub-agent A, in parallel with 4–5), drift test.
4. TxnWatch.Api skeleton: hosting, Serilog, masking additions in Observability, JwtBearer, policies, fallback,
   Problem Details, health, docs page, `GET /alerts`. Then **G2: the user signs in through the docs page.**
5. `GET /alerts/{id}`, the close command, the decorators, validators, the 409.
6. Unit and integration tests, plus the optional real-token test (sub-agent B).
7. BUILD_NOTES, README, CLAUDE.md.
8. Fixes from the final check (sub-agent C).

## Sub-agents (brief)
- **Facts**: done in planning (table above). The build only re-checks pins at restore, plus G8.
- **A, Sonnet: guide + script + manifest**, in parallel with the API code. Inputs: the Entra sections of this plan.
  - It may not run `az login` or anything against the tenant.
  - It verifies the script with the PS 5.1 parser
    (`[System.Management.Automation.Language.Parser]::ParseFile`) under `powershell.exe`, and a run without a login
    (preflight exits 2 with a clear message).
- **B, Sonnet: tests**, once the API surface is settled (after commit 5).
- **C, Sonnet, fresh, built nothing: final check.** It checks every rule in Appendix A and this plan, runs the build
  and tests and the checks under Verification, greps for tokens, names and emails in logs and code, and for
  `Migrate` in the API. It reports gaps; it fixes nothing.
- All of them build with `--artifacts-path .artifacts/<agent>`; `.artifacts/` is deleted at the end.

## Gates (verify early; an implementation fallback is fine if recorded in BUILD_NOTES; anything that would change a picked variation stops the build for a question)
- **G1** Persistence move:
  - `dotnet ef migrations has-pending-model-changes` (Persistence + Monitor) reports none.
  - `dotnet ef migrations list` shows the same two IDs.
  - The Monitor starts on the existing dev database and applies nothing.
- **G2** Docs-page sign-in.
  - (a) Me, without signing in: open the docs page in the browser pane, click Authorize, and read `redirect_uri` and
    `code_challenge_method` from the login.microsoftonline.com URL. Put the redirect URI into the manifest, guide and
    script together.
  - (b) **The user**: follows the guide (or runs the script), runs `-Check` and `-WriteUserSecrets`, starts the API,
    and signs in as the reader through the docs page → `GET /alerts` 200.
  - If Scalar can't complete PKCE with Entra (it sends a secret, has no PKCE, or hits CORS), switch to the Swagger UI
    fallback and record it. **The build stops here until the user reports back.**
  - The stop message (user's note 1) is a short numbered list: exactly what to do (guide sections or script command,
    `-Check`, `-WriteUserSecrets`, start the API, sign in as the reader, call `GET /alerts`, sign in as the
    unassigned admin, open jwt.ms) and exactly what to report back. Report: the `-Check` exit code and any non-OK
    lines; the status code of `GET /alerts`; the AADSTS error code shown for the admin; whether the decoded token has
    `aud`, `iss`, `scp`, `roles`, `oid`, `name` (yes/no, plus the `scp` and `roles` values). **Never tokens or
    passwords.** Then wait.
- **G3** Claims in the user's real token: `oid`, `name` (with `profile`), `scp`, `roles`. If `name` is missing,
  `closed_by_name` stays null (the constraint allows it); record it.
- **G4** Assignment required: what signing in as the unassigned admin actually does (expected AADSTS50105). The
  API's role policy is the backstop either way. Record it.
- **G5** The OpenAPI security scheme with Microsoft.OpenApi 2.x types (.NET 10). Don't copy .NET 11 samples.
- **G6** Serilog's bootstrap logger can be frozen only once, and several WebApplicationFactory hosts share
  `Log.Logger`. Pick one fix (`preserveStaticLogger`, or serialising the API test classes) and record it.
- **G7** Binding failures → 400 listing the field. Fallback: string-typed request fields validated by FluentValidation.
- **G8** MediatR terms from the official Lucky Penny licence/FAQ page: version, tiers, threshold, date read.
- **G9** IntegrationTests references both Api and Monitor, and both ship `appsettings*.json`. No copy conflicts or
  warnings (TreatWarningsAsErrors), and each host reads its own content root.
- **G10** Test hosts never send logs to Splunk (asserted).
- **G11** The script runs under `powershell.exe` 5.1; JSON bodies go through UTF-8-without-BOM temp files.
- **G12** Before the migration: `SELECT count(*) FROM alerts WHERE status <> 'Open' OR closed_at IS NOT NULL OR
  closed_by IS NOT NULL` returns 0 on the dev database, so the check constraint can be added.

## Verification (I run all of these before handing over)
1. `dotnet build` and `dotnet test` green; record the case and method counts. The optional real-token test reports
   itself skipped.
2. Monitor in Development applies `AddAlertReview`. `\d alerts` (via `docker exec txnwatch-postgres psql`) shows the
   columns, the constraint and the index.
3. API starts on `https://localhost:7243`. `/health/live` and `/health/ready` return 200 without a token.
   `/alerts` without a token returns 401 problem+json.
4. `scripts/Setup-Entra.ps1 -Check` without `az login` → exit 2, clear message. The PS 5.1 parser reports no errors.
5. If Splunk is up (short check, then stop the traffic): API requests carry a TraceId and `UserOid`. A search for
   `eyJ` and for `@` in `service=txnwatch-api` returns 0. Report today's licence use.
6. The user's checks (Appendix A "How to verify" 1–10), handed over as a numbered list with exact commands.
7. End: `docker system df`, free space on S:, `.artifacts/` deleted. Summary: what was built, simplifications,
   anything that didn't work.

## Appendix A: the brief (verbatim, 2026-12-07)

Be ambitious.

# TxnWatch — Milestone 4: TxnWatch.Api protected by Microsoft Entra ID

## The job
Add TxnWatch.Api, a small ASP.NET Core API that lets a signed-in human reviewer list AML alerts and close them, protected by Microsoft Entra ID with two app roles. Also write (1) a by-hand Azure portal guide that I follow myself, and (2) a re-runnable Azure CLI script that creates the same setup and has a check mode that verifies an existing setup. Done = no token → 401; a Reader closing an alert → 403; a Reviewer closing an alert → 200, with who/when/outcome/reason recorded.

## Why
I'm preparing for a senior .NET interview with a bank's Fraud/AML platform team. Entra ID SSO is one of my gaps: I've built JWT + role-based auth with my own tokens, but never used Entra ID, OIDC or app registrations. I need to understand every piece, not just run a script. Explain every Entra concept by comparing it with my own JWT + RBAC setup, in plain words.

## Starting point — read only what you need
M1–M3 are merged on main. Read CLAUDE.md and docs/plans/M3-plan.md's "Design" section. Then open only the files M4 touches: the Monitor's persistence (DbContext, entities, migrations folder), TxnWatch.Observability (logging setup), docker-compose.yml, and the integration-test fixture. Don't read test files or the whole BUILD_NOTES. Why: last milestone's planning spent 150k tokens reading.

## Workflow
1. Plan first (plan mode). Present the variations below and wait for my picks.
2. After I approve, save the plan word for word, including my picks and notes, to docs/plans/M4-plan.md. Commit it on a new branch `m4-entra` from main, then STOP. I'll build from that file in a fresh session.

## My decisions (from my interview answers)
1. Directory: the default Entra directory of my personal Azure account (Entra ID Free; I'm its only admin). M4 creates no billable Azure resources: no resource groups, no subscriptions changes, nothing that costs money.
2. Entra setup: a by-hand portal guide first (I do it myself to learn), then scripts/Setup-Entra.ps1 (Azure CLI) that creates the same objects re-runnably, with a `-Check` mode that changes nothing and reports whether an existing setup (made by hand or by script) matches.
3. Two app roles on the API: `Alerts.Reader` (list and view alerts) and `Alerts.Reviewer` (list, view and close). Assigned to individual users (group assignment needs a paid Entra plan; note it).
4. User sign-in (delegated tokens) for the demo: two test users, a reader and a reviewer, signing in through the API's docs page with authorization code + PKCE (no client secret). Closing an alert records the real person. App-only tokens (client credentials) are the documented alternative for service-to-service, not built.
5. API style: commands/queries + handlers + FluentValidation, without MediatR (MediatR v13+ needs a commercial licence for large companies since July 2025; confirm the current terms and record them in BUILD_NOTES). See variation 1.
6. Closing an alert: POST with an outcome (FalsePositive or Escalated) and a required reason. "Who" and "when" come from the token and the clock, never from the request body. If two reviewers close the same alert at once, exactly one succeeds and the other gets 409 Conflict (with who closed it and when).
7. Tests: CI tests use test tokens signed with a locally generated key, so 401/403/200 are checked without contacting Entra. Real Entra can't be signed into automatically because my test users will have MFA (security defaults), so real-Entra verification = the script's -Check mode + my manual browser demo + an optional test that takes tokens I paste into env vars (skipped in CI).

## Rules (each with its reason)

Entra objects
- Two app registrations, both named starting with "TxnWatch":
  - "TxnWatch API": exposes one delegated scope (e.g. `Alerts.Access`), defines the two app roles (allowed member type: users), accepts v2 tokens, and its enterprise application has "Assignment required" = Yes. Why: only users assigned a role may get tokens for this API at all.
  - "TxnWatch API Docs": a public client (SPA platform) with localhost redirect URIs for the docs page, permission to `Alerts.Access` with admin consent, no client secret. Why: a browser page can't keep a secret, so PKCE replaces it.
- Two test users (e.g. txnwatch-reader@…, txnwatch-reviewer@… in my onmicrosoft.com domain). I set their passwords myself in the portal; passwords never appear in the repo, scripts, logs or chat output. They'll be asked to set up MFA on first sign-in; document it, don't work around it.
- Never change directory-wide settings (security defaults, conditional access, user settings) and never touch objects that don't start with "TxnWatch". The script only creates or checks TxnWatch objects, and never deletes anything without an explicit -Force. Why: it's my real directory.
- Tenant ID and client IDs aren't secrets, but keep them out of the public repo: user-secrets in Development (same txnwatch-dev id as M3), placeholders in appsettings. The script can write them into user-secrets.
- I run `az login` and the script myself. Don't install software or run `dotnet dev-certs https --trust` yourself: tell me the command. Why: they change my machine.

The guide (docs/entra/setup-by-hand.md)
- Numbered steps in the Microsoft Entra admin center. For each: what to click, the value to enter, what it does, and how it maps to my JWT world. Include a "check your work" step after each section, and a final step: decode a real token at jwt.ms and find aud, iss, scp, roles, oid, tid.
- Keep it in sync with what the script creates (same names and values). A drift test or a script -Check run proves it.

API behaviour
- Minimal APIs. Endpoints:
  - GET /alerts: filters (status, rule, from/to), newest first, paged; default status Open.
  - GET /alerts/{id}: includes trace_id and a Splunk search link built from configuration (M3).
  - POST /alerts/{id}/close: body { outcome, reason }; requires Alerts.Reviewer.
  - GET /health/live (no dependencies) and GET /health/ready (PostgreSQL check), anonymous, returning no details. Why: M6's Kubernetes readiness probe uses /health/ready.
- Every other endpoint requires authentication by default (a fallback policy), so a new endpoint can't be accidentally public. Read endpoints need Alerts.Reader or Alerts.Reviewer; close needs Alerts.Reviewer.
- Token validation: single tenant, audience = the API, issuer = my tenant, lifetime checked. Never log tokens. See variation 2.
- Errors as RFC 9457 Problem Details. Validation errors list the fields.
- The docs page (OpenAPI + an interactive UI with an Authorize button) runs in Development only. Verify early that a real Entra sign-in with PKCE works through it.
- HTTPS on localhost with the ASP.NET Core dev certificate. Ports bound to localhost; pick a free one and record it.
- Logging through TxnWatch.Observability (so logs reach Splunk when it runs). Log the user's object id (oid), never names, emails or tokens. The database stores closed_by (name + oid) for audit.

Data
- The Monitor stays the owner of the schema. The API never runs migrations. New columns (outcome, close reason, concurrency token if needed) come through a migration in the same migrations project. See variation 3 for how the API shares the model.
- Concurrency: the mechanism is your choice (conditional update or a row version), proven by a test with two simultaneous closes.
- M5 will run the API against SQLite in Azure. Keep the API's queries provider-neutral, and list any PostgreSQL-only feature you use with its SQLite plan in BUILD_NOTES.

Tests
- Unit: handlers (close rules, already-closed, who/when from claims), validators, the policy → role mapping.
- Integration (CI): WebApplicationFactory + Testcontainers PostgreSQL. JwtBearer trusts a locally generated test key, only in the test host (prove production config can't accept it). Cases: no token 401; wrong audience 401; wrong issuer 401; expired 401; Reader list 200; Reader close 403; Reviewer close 200 and DB fields set; second close 409; two simultaneous closes → one 200, one 409; health endpoints anonymous.
- Optional real-token test: reads TXNWATCH_ENTRA_READER_TOKEN / TXNWATCH_ENTRA_REVIEWER_TOKEN from env vars and asserts 401/403/200 against the running API; skipped when they're missing.

Docs
- BUILD_NOTES entries, in plain words, compared with my JWT + RBAC: tenant/directory; app registration vs enterprise application (service principal); scope (delegated permission) vs app role; delegated vs app-only tokens; auth code + PKCE and why no secret; v2 tokens and what the API validates (signature via OpenID metadata, aud, iss, exp, roles); "Assignment required"; MFA and security defaults; groups need P1; Entra ID (workforce) vs Entra External ID (customers); MediatR licence and the handler choice; concurrency; audit fields; Problem Details; live vs ready health; the M5 SQLite plan. Simplifications marked "Simplification: …".
- README: install Azure CLI, follow the guide or run the script, run the API, sign in, the 401/403/200 demo, inspect a token at jwt.ms.
- CLAUDE.md: API run commands, port, user-secrets keys, status (M4 done, M5 next).
- Commit locally in logical steps on m4-entra. Never push or open PRs.

## Variations: present these first, with trade-offs and your recommendation, then wait for my pick
1. Handler style: (a) concrete handler classes injected straight into endpoints, (b) a common ICommandHandler/IQueryHandler interface with explicit registration, (c) a free, source-generated mediator library that keeps the Send() style (check its licence).
2. Token validation: (a) Microsoft.Identity.Web, (b) plain AddJwtBearer with explicit validation settings. Say which teaches more and which a bank team would use.
3. Sharing the database model between Monitor and Api: (a) extract a TxnWatch.Persistence project both reference, with migrations staying in one place, (b) the API references the Monitor's persistence code directly, (c) your better idea.

## Effort and sub-agents
High effort: Entra is new to me.
- Haiku sub-agent: verify current facts — Microsoft.Identity.Web and Scalar/Swagger UI versions and their OAuth PKCE support, the az CLI commands for app roles, scopes, admin consent and role assignments, security defaults and MFA for new users, FluentValidation's licence, MediatR's current terms, the source-generated mediator's licence.
- Sonnet sub-agent: the portal guide and Setup-Entra.ps1 (with -Check), in parallel with the API code.
- Sonnet sub-agent: unit and integration tests once the API surface is settled.
- A fresh Sonnet sub-agent at the end, one that built nothing: check every rule in this brief and run the checks below; report gaps.
- Sub-agents build with --artifacts-path under .artifacts/ and it's deleted at the end (CLAUDE.md).

## Done looks like
All checks pass. Finish with: what was built, simplifications, anything that didn't work, `docker system df`, and free space on S:.

## How to verify (I'll run these myself)
1. I follow the portal guide by hand; `scripts/Setup-Entra.ps1 -Check` reports everything matches.
2. With the stack up and the Monitor having raised alerts, the API starts; /health/live and /health/ready return 200 without signing in.
3. Docs page, not signed in: GET /alerts → 401.
4. Signed in as the reader: GET /alerts → 200; GET /alerts/{id} shows the trace id and Splunk link; POST close → 403.
5. Signed in as the reviewer: close with an outcome and reason → 200; the database row shows closed_by, closed_at, outcome and reason.
6. Closing the same alert again → 409 saying who closed it and when.
7. The reviewer's token decoded at jwt.ms shows aud, iss, scp and roles as BUILD_NOTES explains.
8. If Splunk is running: the API's requests appear with a TraceId; no tokens, names or emails in the logs.
9. `dotnet test` green; the optional real-token test passes when I paste tokens and is skipped otherwise.
10. BUILD_NOTES covers every entry under "Docs"; CLAUDE.md Status says M4 done.
