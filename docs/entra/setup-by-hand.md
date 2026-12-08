# Set up TxnWatch in Microsoft Entra by hand

You do this yourself, in the Microsoft Entra admin center (https://entra.microsoft.com), to learn what each
piece is. Afterwards `scripts/Setup-Entra.ps1` can create the same objects again, and `-Check` proves your
setup matches.

**The manifest is the source of truth.** Every name and value below is quoted from
`scripts/entra/txnwatch-entra.json`. The script reads it, this guide quotes it, and the API's constants must
equal it. A unit test checks all three. If you change a value, change it in the manifest first.

You know JWT + role-based access control: your own token service signs tokens, and a Roles table says who may do
what. Entra plays the token service. Each step has an **In your JWT world** line that maps it to what you built.

Rules for this guide:

- Cost: none. Nothing here creates a subscription resource.
- Only create or change objects whose names start with `TxnWatch`, and users whose names start with `txnwatch-`.
- Never change directory-wide settings: security defaults, Conditional Access, user settings. They stay as they are.
- Passwords you set never go into the repo, a script, a log or a chat. Neither does a token.
- Tenant and client IDs are not secrets, but they stay out of the repo. They go into user-secrets (step 10).
- Blade names can move in the portal. If a name below isn't there, use the portal's search box for it.

---

## Step 0. Before you start

1. **Which directory?** Sign in at https://entra.microsoft.com with your admin account. Open **Entra ID >
   Overview** and copy the **Tenant ID** (a GUID) to a scratch note. Check that the directory name at the top
   right is the one you mean to use.
   *In your JWT world:* the tenant is your whole user store plus your token service, as one managed thing. Its ID
   goes into every token as `tid`, and into the issuer (`iss`).
2. **Your role.** You need **Global Administrator** in this directory (your personal directory: you are its only
   admin). Check: **Entra ID > Overview > Roles and administrators** (or search for "My role").
3. **Azure CLI.** In PowerShell run `az version`. If the command isn't found, install it:
   `winget install --exact --id Microsoft.AzureCLI`, then open a new terminal.
4. **Dev certificate.** The API will listen on https://localhost:`7243`. Trust the ASP.NET Core dev certificate once:
   `dotnet dev-certs https --trust` (you run it; Windows shows a confirmation dialog).
5. **Initial domain.** In **Entra ID > Overview** (or **Custom domain names**) find the domain ending in
   `.onmicrosoft.com`. It's your *initial domain*. Your test users are named `<name>@<initial domain>`.

**Check your work:** you have the Tenant ID, `az version` prints a version, and the dev-cert command finished
without an error.

---

## Step 1. Create the two test users

Go to **Entra ID > Users > All users > New user > Create new user**. Create two users:

| User principal name | Display name (suggested) |
|---|---|
| `txnwatch-reader@<initial domain>` | TxnWatch Reader |
| `txnwatch-reviewer@<initial domain>` | TxnWatch Reviewer |

The initial domain already ends in `.onmicrosoft.com` (step 0), so a full name reads like
`txnwatch-reader@contoso.onmicrosoft.com`.

The manifest holds the prefixes: `txnwatch-reader` and `txnwatch-reviewer`.

- Set the passwords yourself (the portal can generate one, or you type one). Keep them in your password manager.
  **Never write a password into the repo, a script or a log, and never paste one into chat.**
- Leave **Account enabled** on. Don't assign any admin roles.
- The script never creates users and never touches passwords. This step is always yours.

*In your JWT world:* two rows in your Users table. The password hashing is Entra's job, not yours.

**Check your work:** both users appear under **All users** and show **Account enabled = Yes**.

---

## Step 2. Register the API app: `TxnWatch API`

Go to **Entra ID > App registrations > New registration**.

- **Name:** `TxnWatch API`
- **Supported account types:** the first option, "Accounts in this organizational directory only (Single
  tenant)". In the manifest this is `AzureADMyOrg`.
- **Redirect URI:** leave it empty. A web API receives tokens; it never signs anyone in.
- Click **Register**.

On the new app's **Overview**, copy the **Application (client) ID** and the **Directory (tenant) ID** to your
scratch note. The client ID is the API's identity: tokens meant for the API carry it as `aud`.

*In your JWT world:* the app registration is the definition of your API as an audience: its name, its ID, who may
sign in to it. It is like the `aud` and the signing-key settings in your token service config, but held by Entra.

**Check your work:** `TxnWatch API` is listed under **App registrations > Owned applications**, and you have the
client ID and tenant ID.

---

## Step 3. Expose an API: the identifier and the scope

Open `TxnWatch API`, then **Expose an API**.

1. Next to **Application ID URI** click **Add** (or **Set**). The portal suggests `api://{appId}`, where `{appId}`
   is the client ID from step 2 (written out, it looks like `api://<client id>`). Accept it and **Save**.
2. Click **Add a scope** and enter:
   - **Scope name:** `Alerts.Access`
   - **Who can consent:** `Admin` in the manifest; the portal shows it as **Admins only**.
   - **Admin consent display name:** `Access TxnWatch alerts`
   - **Admin consent description:** `Lets the signed-in user call the TxnWatch alerts API. What they may do there depends on their app role.`
   - **State:** Enabled.
   - Click **Add scope**.

What it does: a *scope* (a delegated permission) says "this client app may call the API on behalf of a signed-in
user". The token carries it in the `scp` claim. The scope only opens the door; the user's app role (step 4)
decides what they may do inside.

*In your JWT world:* the scope is a coarse "may use this API at all" claim on the token. Your own tokens probably
had no equivalent, because your only client was your own front end.

**Check your work:** under **Expose an API** the scope `api://<client id>/Alerts.Access` shows **State: Enabled**
and **Who can consent: Admins only**.

---

## Step 4. Define the app roles

Open `TxnWatch API`, then **App roles > Create app role**. Create two roles.

| Field | Role 1 | Role 2 |
|---|---|---|
| Display name | `Alerts reader` | `Alerts reviewer` |
| Allowed member types | Users/Groups (`User` in the manifest) | Users/Groups (`User`) |
| Value | `Alerts.Reader` | `Alerts.Reviewer` |
| Description | `List and view AML alerts` | `List, view and close AML alerts` |
| Do you want to enable this app role? | checked | checked |

What it does: the **Value** is what appears in the token's `roles` claim and what the API's authorization policies
check, so spell it exactly.

*In your JWT world:* an app role is a row in your Roles table. The `roles` claim is what your token service wrote
from it.

**Check your work:** **App roles** lists both roles, both **Enabled**, with exactly the values `Alerts.Reader` and
`Alerts.Reviewer`.

---

## Step 5. Ask for v2 tokens (the manifest editor)

Open `TxnWatch API`, then **Manifest**. Find `requestedAccessTokenVersion` (inside `"api": { ... }`). It is
`null` by default, which means version 1 tokens. Change it to `2` and **Save**. (In the newer manifest editor the
property can be under **AAD Graph app manifest** or **Microsoft Graph app manifest**; use the one that has
`requestedAccessTokenVersion` under `api`.)

Why it matters: version 1 and version 2 tokens have a different issuer (`iss`) and audience (`aud`). The API
accepts only version 2: `iss` = `https://login.microsoftonline.com/<tenant id>/v2.0` and `aud` = the client ID GUID
(not `api://…`).

*In your JWT world:* a token format version. Your own tokens had one format; Entra has two, and a resource picks
which one it wants.

**Check your work:** the save message says it succeeded; reopen **Manifest** and `requestedAccessTokenVersion` reads `2`.

---

## Step 6. Remove the default Microsoft Graph permission from the API app

Open `TxnWatch API`, then **API permissions**. The portal adds **Microsoft Graph > User.Read** to new apps. The API
calls nothing, so remove it: click the `...` at the end of the row, then **Remove permission**.

*In your JWT world:* least privilege: your token service has no rights it doesn't use.

**Check your work:** the **API permissions** list is empty.

---

## Step 7. Require assignment, then assign the two users

This step is on the *enterprise application*, not the app registration. They are two views of one app.

*In your JWT world:* the app registration is the definition (like your config). The enterprise application
(service principal) is the instance in your tenant: it holds who may use it (like your Roles table's assignments).

1. Go to **Entra ID > Enterprise apps** and open `TxnWatch API`. (If it is not listed, remove any filter and search the name.)
2. **Properties**: set **Assignment required?** to **Yes**, then **Save**. Entra now refuses sign-in to this app
   (AADSTS50105) for users who have no assignment, **except Global Administrators**, whom the setting doesn't apply
   to ([Microsoft's AADSTS50105 article](https://learn.microsoft.com/en-us/troubleshoot/entra/entra-id/app-integration/error-code-aadsts50105-user-not-assigned-role)).
   It also applies when the user signs in through another client: the docs app's sign-in asks for a token for this
   API, and Entra refuses an unassigned user there (tested in step 12). Either way the API checks the `roles` claim
   itself, so an exempt admin gets no further than a 403.
3. **Users and groups > Add user/group**. Under **Users** select `txnwatch-reader`, then under **Select a role**
   choose `Alerts reader`. **Assign**. Repeat for `txnwatch-reviewer` with `Alerts reviewer`.

Assign users directly. **Group assignment needs Entra ID P1 or P2** (a paid plan). On the Free tier the picker
greys groups out. The exact wording the portal shows was not verified when this guide was written: note what you
see and write it into your notes.

*In your JWT world:* a row in your UserRoles join table: this user has this role.

**Check your work:** **Users and groups** has two rows, and each shows the right role (reader with
`Alerts reader`, reviewer with `Alerts reviewer`). **Properties** shows **Assignment required? = Yes**.

---

## Step 8. Register the docs app: `TxnWatch API Docs`

This is the client: the browser page (Scalar, at `/scalar/v1`) that signs a user in and calls the API.

Go to **Entra ID > App registrations > New registration**.

- **Name:** `TxnWatch API Docs`
- **Supported account types:** single tenant (`AzureADMyOrg`), as in step 2.
- **Redirect URI:** you can leave it empty here and add it below.
- Click **Register**.

Then open **Authentication > Add a platform > Single-page application** and enter this redirect URI:

`https://localhost:7243/scalar/v1`

That is `https://localhost:{apiPort}` + `/scalar/v1`, with port `7243` and `redirectPath` `/scalar/v1` from the manifest.
(Confirmed at the build's sign-in gate: Scalar's authorize request carries exactly this `redirect_uri`, because the
API pins it to `/scalar/v1`. If it ever changes, the manifest and this guide change together.)

Rules:

- It must be on the **Single-page application** platform, not **Web**. A browser exchanging a code with PKCE only
  works from the SPA platform; otherwise sign-in fails with AADSTS9002326.
- Leave both **Implicit grant** boxes (access tokens, ID tokens) **unchecked**.
- Open **Certificates & secrets** and add nothing. A browser can't keep a secret, so PKCE replaces it.

*In your JWT world:* the redirect URI is the allow-list of places Entra may send the user back to after sign-in.
Your own login endpoint had no such list; here it stops someone else's page from receiving your tokens. PKCE is a
one-time proof the same browser that started the sign-in is the one finishing it.

**Check your work:** **Authentication** shows the platform **Single-page application** with that one URI and no
implicit grant boxes ticked; **Certificates & secrets** has no secrets and no certificates.

---

## Step 9. Give the docs app its permissions and grant consent

Open `TxnWatch API Docs`, then **API permissions**.

1. Remove **Microsoft Graph > User.Read** (the `...` menu, **Remove permission**).
2. **Add a permission > APIs my organization uses > TxnWatch API > Delegated permissions** > tick `Alerts.Access` >
   **Add permissions**.
3. **Add a permission > Microsoft Graph > Delegated permissions** > tick `openid` and `profile` >
   **Add permissions**. (`profile` is what puts the user's `name` in the token; `openid` makes it a sign-in.)
4. Click **Grant admin consent for <tenant>** and confirm.

What it does: consent is the "yes, this client may ask for these permissions" record. Admin consent is given once
for all users, so users never see a consent screen.

*In your JWT world:* a grant table: client X may use API Y with scope Z. Your own setup had no such table because you
trusted your own front end.

**Check your work:** three rows (`Alerts.Access`, `openid`, `profile`), all with **Status: Granted for <tenant>**.

---

## Step 10. Run the script's check, then write the user-secrets

Prerequisite: sign in with the Azure CLI. You run it; it opens a browser, and you sign in as your admin account:

```powershell
az login --tenant <tenant id> --allow-no-subscriptions
```

`--allow-no-subscriptions` is needed because your directory has no Azure subscription.

Then, from the repo root:

```powershell
.\scripts\Setup-Entra.ps1 -Check
```

Expect every line `OK` and exit code 0 (`$LASTEXITCODE`). If a line says `MISSING` or `DIFFERS`, it names the guide
step to revisit. `-Check` changes nothing in Entra.

Then store the three IDs in your local user-secrets (secret store id `txnwatch-dev`, shared with the Splunk setup).
Keep `-Check` on: without it the script runs in create mode.

```powershell
.\scripts\Setup-Entra.ps1 -Check -WriteUserSecrets
```

or by hand, with the values from your scratch note:

```powershell
dotnet user-secrets set --id txnwatch-dev "Entra:TenantId" "<tenant id>"
dotnet user-secrets set --id txnwatch-dev "Entra:ApiClientId" "<API client id>"
dotnet user-secrets set --id txnwatch-dev "Entra:DocsClientId" "<docs client id>"
```

The three keys are `Entra:TenantId`, `Entra:ApiClientId` and `Entra:DocsClientId`.

*In your JWT world:* the signing-key secret in your config. Here the IDs aren't secrets, but they stay out of the
repo; the API reads them at startup and refuses to start with placeholders.

**Check your work:** `-Check` exits 0 with all lines `OK`, and this shows the three `Entra:` keys:

```powershell
dotnet user-secrets list --id txnwatch-dev | Select-String '^Entra:'
```

(Filtered on purpose: the same store holds M3's Splunk HEC token, which a plain `list` prints.)

---

## Step 11. First sign-in for each test user

Do this once per test user, in a **private (InPrivate/Incognito) window**, so your admin session isn't reused. Go
to https://myaccount.microsoft.com and sign in as `txnwatch-reader@<initial domain>`.

1. If the portal says the password must change, set a new one (keep it in your password manager, never in the repo or chat).
2. Then it asks you to set up **Microsoft Authenticator**. This is **security defaults**: every new user must
   register multifactor authentication at first sign-in. There is no skip button and, since 2024-07-29, no
   14-day grace period. Follow the prompts. This guide documents it; it doesn't work around it.
3. Both test users can live in one Authenticator app (two accounts).

Don't turn security defaults off, and don't add exceptions. They are directory-wide settings, and they stay as they are.

Repeat for `txnwatch-reviewer`.

*In your JWT world:* your own login was a password check. Entra adds a second factor before it signs the token, so a
stolen password alone isn't enough.

**Check your work:** each user can sign in at https://myaccount.microsoft.com, using Authenticator.

---

## Step 12. Sign in through the docs page

Start the API from the repo root (PostgreSQL must be up: `docker compose up -d`):

```powershell
dotnet run --project src/TxnWatch.Api
```

Then open `https://localhost:7243/scalar/v1` in a normal browser window.

1. Click **Authorize**. Scalar opens the Microsoft sign-in in a popup: allow popups for `localhost` if the browser
   blocks it. Sign in as `txnwatch-reader` and approve the Authenticator prompt.
2. Call `GET /alerts`. A signed-in reader gets a response.
3. Optional: see both layers refuse an unassigned user.
   - **Your admin account** (in a new private window). It isn't refused at sign-in: "Assignment required" doesn't
     apply to Global Administrators. It gets a token without `roles`, and the API answers `GET /alerts` with
     **403**: the API's own role check at work.
   - **A non-admin.** Temporarily remove the reader's assignment (step 7, **Users and groups**), then sign in as the
     reader in a new private window. Entra refuses the sign-in with **AADSTS50105**, naming `TxnWatch API`: the
     setting on the API is enforced even though the user signs in through the docs app. Then assign `Alerts reader`
     again and re-run `-Check` (step 10): exit code 0.

   Both were seen on 2026-12-07 (BUILD_NOTES, "Assignment required"). The docs app itself doesn't need
   "Assignment required": the API's setting already refuses non-admins, and admins would be exempt there too.

*In your JWT world:* the token endpoint is your login endpoint. Refusing an unassigned user *there* is like your
login rejecting a user who has no row in UserRoles, before any token is ever issued. The API's role policy is the
check that holds whatever the token service does: your API checking roles itself.

**Check your work:** the reader gets a token and `GET /alerts` returns 200. If you tried the optional tests: your
admin account gets 403 from the API, an unassigned reader gets AADSTS50105, and `-Check` is back to exit code 0.

---

## Step 13. Decode a real token on your machine

Get the reader's access token: before clicking **Authorize**, open the browser's DevTools (F12) > **Network**. After
sign-in, select the `POST` request to `.../oauth2/v2.0/token`. In its **Response**, copy either the `access_token`
value or the whole response (the script reads only `access_token` from it, never `id_token` or `refresh_token`).
Then, from the repo root:

```powershell
.\scripts\Show-TokenClaims.ps1 -ClearClipboard
```

It reads the token from the clipboard, so the token never appears in a command line or in PowerShell's history. It
decodes it locally (nothing is sent anywhere), prints the header and every claim, never the token itself, then the
checks TxnWatch.Api makes: version, issuer, audience (compared with `Entra:ApiClientId` in your user-secrets), scope,
roles, `oid`, expiry, `name`. `-ClearClipboard` overwrites the clipboard after reading. If Windows clipboard history
is on (Win+V), it keeps its own copy: **Win+V > Clear all** removes it. The signature is not checked there: only the
API can check it, against Entra's published keys.

(jwt.ms, the decoder many Microsoft pages link to, is no longer running. https://jwt.io also decodes tokens in the
browser. If you use it,
paste only a test user's token, and remember that the page, not you, decides where the text goes.)

Look for these claims:

| Claim | What to expect | Your own JWT world |
|---|---|---|
| `aud` | the API's client ID GUID, not `api://…` | your audience |
| `iss` | `https://login.microsoftonline.com/<tenant id>/v2.0` | your issuer |
| `scp` | `Alerts.Access` | (no equivalent) |
| `roles` | `Alerts.Reader` (or `Alerts.Reviewer` for the reviewer) | your role claims |
| `oid` | the user's object ID in this directory | your user ID (`sub`) |
| `tid` | your tenant ID | (no equivalent) |
| `ver` | `2.0` | your token version, if any |
| `exp` | expiry time (Unix seconds) | your `exp` |
| `name` | the display name (comes from the `profile` permission) | your name claim |

Compare it with one of your own JWTs side by side. Then decode the reviewer's token: `roles` reads `Alerts.Reviewer`.

**A token is a bearer credential: whoever holds it can act as that user until it expires.**

- Decode only the test users' tokens, never your admin account's.
- They expire in 60 to 90 minutes.
- Never paste a token into chat, an issue, a commit or a log.

**Check your work:** you found `aud`, `iss`, `scp`, `roles`, `oid`, `tid`, `ver`, `exp` and `name`, and `aud` is the API's client ID.

---

## Troubleshooting

| Error | Meaning | Fix |
|---|---|---|
| **AADSTS50105** | The user isn't assigned to the app, and "Assignment required" is Yes. (Never for a Global Administrator: the setting doesn't apply to that role.) | Step 7: add the user under **Users and groups** with a role. |
| **403 from the API** with a valid sign-in | The token has no TxnWatch role (`roles` missing), or no `Alerts.Access` in `scp`. | `.\scripts\Show-TokenClaims.ps1` names the missing claim. Step 7 (assignment) or step 9 (consent). |
| **AADSTS65001** | No consent: the client hasn't been granted the permission. | Step 9: **Grant admin consent for <tenant>**. |
| **AADSTS9002326** | Cross-origin token redemption is allowed only for the "Single-page application" client type. | Step 8: put the redirect URI on the **Single-page application** platform, not Web. |
| **AADSTS50011** | The redirect URI in the request doesn't match one registered. | Step 8: compare the URI in the browser address bar with `https://localhost:7243/scalar/v1`, character for character, scheme and port included. |
| **AADSTS500011** | The resource (the API) wasn't found in the tenant. | Wrong tenant, or the scope uses the wrong `api://` identifier. Check step 3 and your tenant ID. |

---

## Which steps the script covers

`scripts/Setup-Entra.ps1` creates steps 2 to 9 (both apps, the scope, the roles, assignment required, the redirect
URI, the permissions and the admin consent) and the role assignments of step 7. It never creates users (step 1),
never sets passwords, never changes directory-wide settings, and never deletes an app. `-Check` reads everything
and changes nothing.
