<#
.SYNOPSIS
Shows the claims of an access token on the clipboard, and what TxnWatch.Api will make of them. Never prints the token.

.DESCRIPTION
Decodes the token locally: nothing is sent anywhere (jwt.ms, the decoder many Microsoft pages link to, is gone). The token is
read from the clipboard, so it never appears in a command line or in PowerShell's history; -Path reads it from a file
instead.

What you can copy: the access_token value, "Bearer <token>", or the whole JSON response of the token request (browser
DevTools > Network > the POST to .../oauth2/v2.0/token > Response). From a response, only access_token is read: the
id_token and refresh_token are ignored.

It prints the header (alg, typ, kid), every claim (times also in UTC and local time), then the checks the API makes:
version, issuer, audience, scope, roles, object id, expiry, name. The signature is NOT checked here: only the API
can check it, against Entra's published keys. A token that reads well here can still be refused there.

What is never printed: the token, its signature, or the clipboard's content when it isn't a token (it could be
anything, a password included).

Exit codes: 0 = decoded (whatever the checks say); 1 = no token found.

A token is a bearer credential until it expires (60-90 minutes): decode test users' tokens only. If Windows clipboard
history is on (Win+V), it keeps a copy: -ClearClipboard overwrites the clipboard, and Win+V > Clear all empties the
history.

Runs on Windows PowerShell 5.1 and PowerShell 7. Tested by tests/TxnWatch.UnitTests/Entra/ShowTokenClaimsScriptTests.cs.

.PARAMETER Path
Read the token from this file instead of the clipboard.

.PARAMETER ClearClipboard
After reading, overwrite the clipboard with a space.

.EXAMPLE
.\scripts\Show-TokenClaims.ps1
Decode the token you just copied.
#>
[CmdletBinding()]
param(
    [string] $Path,
    [switch] $ClearClipboard
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-Line([string] $Status, [string] $Message) {
    Write-Host ('{0,-8} {1}' -f $Status, $Message)
}

function Get-Claim($Object, [string] $Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function ConvertFrom-Base64Url([string] $Segment) {
    $base64 = $Segment.Replace('-', '+').Replace('_', '/')
    switch ($base64.Length % 4) {
        2 { $base64 += '==' }
        3 { $base64 += '=' }
        1 { throw (New-Object System.FormatException 'not base64url') }
    }
    return [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($base64))
}

function Format-Time([long] $Seconds) {
    $utc = [DateTimeOffset]::FromUnixTimeSeconds($Seconds)
    return '{0} = {1:yyyy-MM-dd HH:mm:ss}Z ({2:HH:mm:ss} local)' -f $Seconds, $utc.UtcDateTime, $utc.LocalDateTime
}

function Format-Value($Value) {
    if ($null -eq $Value) { return '(null)' }
    if ($Value -is [string]) { return $Value }
    if ($Value -is [System.Collections.IEnumerable]) { return (@($Value) | ForEach-Object { [string]$_ }) -join ', ' }
    if ($Value -is [System.Management.Automation.PSCustomObject]) { return ($Value | ConvertTo-Json -Compress -Depth 5) }
    return [string]$Value
}

function Stop-NoToken([string] $Why) {
    Write-Line 'FAIL' $Why
    Write-Host 'Nothing from it is shown, so whatever it holds stays private.'
    exit 1
}

# --- Read: the clipboard (default) or a file. Nothing read here is ever echoed. ---
if ($Path) {
    $raw = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).ProviderPath)
    $source = 'the file'
}
else {
    $raw = Get-Clipboard -Raw
    $source = 'the clipboard'
    if ($ClearClipboard) { Set-Clipboard -Value ' ' }
}

if ($null -eq $raw) { $raw = '' }
$text = ([string]$raw).Trim()

# A whole token response: take access_token only.
if ($text.StartsWith('{')) {
    $response = $null
    try { $response = $text | ConvertFrom-Json } catch { $response = $null }
    $accessToken = $null
    if ($null -ne $response) { $accessToken = Get-Claim $response 'access_token' }
    if (-not ($accessToken -is [string])) {
        Stop-NoToken ("{0} holds JSON without an access_token." -f $source)
    }
    $text = $accessToken.Trim()
}

if ($text -match '^(?i)bearer\s+') { $text = $text -replace '^(?i)bearer\s+', '' }

$parts = $text.Split('.')
if ($parts.Length -eq 5) {
    Stop-NoToken ("{0} holds an encrypted token (JWE): its claims can't be read without the key." -f $source)
}
if ($parts.Length -ne 3 -or $text -notmatch '^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*$') {
    Stop-NoToken ("{0} doesn't hold a JWT (three base64url parts separated by dots)." -f $source)
}

try {
    $header = ConvertFrom-Base64Url $parts[0] | ConvertFrom-Json
    $claims = ConvertFrom-Base64Url $parts[1] | ConvertFrom-Json
}
catch {
    # The exception text could quote the decoded part: never show it.
    Stop-NoToken ("{0} holds something JWT-shaped whose header or claims aren't JSON." -f $source)
}

# --- Show: header, then every claim. ---
Write-Host ''
Write-Host ('Header: alg {0}, typ {1}, kid {2}' -f (Format-Value (Get-Claim $header 'alg')), (Format-Value (Get-Claim $header 'typ')), (Format-Value (Get-Claim $header 'kid')))
Write-Host 'Claims (the signature is NOT checked here; the API checks it):'
$timeClaims = @('iat', 'nbf', 'exp', 'auth_time')
foreach ($property in $claims.PSObject.Properties) {
    $value = $property.Value
    if ($timeClaims -contains $property.Name -and $null -ne $value) {
        $shown = Format-Time ([long]$value)
    }
    else {
        $shown = Format-Value $value
    }
    Write-Host ('  {0,-20} {1}' -f $property.Name, $shown)
}

# --- Check: what TxnWatch.Api will decide (names from the manifest, the API's client id from your user-secrets). ---
$manifest = Get-Content -Raw -LiteralPath ([System.IO.Path]::Combine($PSScriptRoot, 'entra', 'txnwatch-entra.json')) | ConvertFrom-Json
$scope = $manifest.api.scope.value
$roleDescriptions = @{}
foreach ($role in @($manifest.api.appRoles)) { $roleDescriptions[[string]$role.value] = [string]$role.description }

Write-Host ''
Write-Host 'What TxnWatch.Api will make of it:'

$ver = Get-Claim $claims 'ver'
$tid = Get-Claim $claims 'tid'
$iss = Get-Claim $claims 'iss'
$aud = Get-Claim $claims 'aud'
$scp = Get-Claim $claims 'scp'
$roles = @()
$rolesClaim = Get-Claim $claims 'roles'
if ($null -ne $rolesClaim) { $roles = @($rolesClaim) }
$oid = Get-Claim $claims 'oid'
$exp = Get-Claim $claims 'exp'
$name = Get-Claim $claims 'name'
$guid = '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'

if ($ver -eq '2.0') { Write-Line 'OK' 'ver is 2.0 (a v2 token)' }
else { Write-Line 'FAIL' ("ver is '{0}': a v1 token fails the issuer check (401). Guide step 5: requestedAccessTokenVersion 2." -f (Format-Value $ver)) }

if ($null -ne $tid -and $iss -eq ('https://login.microsoftonline.com/{0}/v2.0' -f $tid)) { Write-Line 'OK' 'iss is your tenant''s v2 issuer' }
else { Write-Line 'FAIL' ("iss '{0}' isn't https://login.microsoftonline.com/<tid>/v2.0: 401" -f (Format-Value $iss)) }

# Only this one value is read from the secrets file (it also holds the Splunk HEC token), and only compared.
$apiClientId = $null
if ($env:APPDATA) {
    $secretsFile = [System.IO.Path]::Combine($env:APPDATA, 'Microsoft', 'UserSecrets', [string]$manifest.userSecretsId, 'secrets.json')
    if (Test-Path -LiteralPath $secretsFile) {
        try { $apiClientId = Get-Claim (Get-Content -Raw -LiteralPath $secretsFile | ConvertFrom-Json) 'Entra:ApiClientId' } catch { $apiClientId = $null }
    }
}
if (-not ($aud -is [string]) -or $aud -notmatch $guid) {
    Write-Line 'FAIL' ("aud '{0}' isn't a client id GUID (a v1 token says api://...): 401" -f (Format-Value $aud))
}
elseif ($apiClientId -is [string] -and $apiClientId -match $guid) {
    if ($aud -eq $apiClientId) { Write-Line 'OK' 'aud is the API''s client id (Entra:ApiClientId in your user-secrets)' }
    else { Write-Line 'FAIL' 'aud is not Entra:ApiClientId from your user-secrets: a token for another app (401)' }
}
else {
    Write-Line 'OK' 'aud is a client id GUID (not compared: no Entra:ApiClientId in your user-secrets)'
}

if ($null -eq $scp) {
    Write-Line 'FAIL' 'no scp: an app-only token (client credentials). The API needs a user''s delegated scope: 403'
}
elseif (@(([string]$scp).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) -contains $scope) {
    Write-Line 'OK' ("scp contains {0}" -f $scope)
}
else {
    Write-Line 'FAIL' ("scp '{0}' doesn't contain {1}: 403 (guide step 9)" -f $scp, $scope)
}

# Role names are compared case-sensitively, as the API's policies do.
$ours = @($roles | Where-Object { @($roleDescriptions.Keys) -ccontains [string]$_ })
if ($ours.Count -eq 0) { Write-Line 'FAIL' 'no TxnWatch role in roles: 403 on every /alerts endpoint (guide step 7: assign one)' }
foreach ($role in $ours) { Write-Line 'OK' ("role {0}: {1}" -f $role, $roleDescriptions[[string]$role]) }

if ($oid -is [string] -and $oid -match $guid) { Write-Line 'OK' 'oid present: the audit key a close records' }
else { Write-Line 'FAIL' 'no oid: the close endpoint refuses (403): it can''t record who' }

if ($null -eq $exp) {
    Write-Line 'FAIL' 'no exp: the API requires an expiry (401)'
}
else {
    $minutes = [Math]::Floor(([DateTimeOffset]::FromUnixTimeSeconds([long]$exp) - [DateTimeOffset]::UtcNow).TotalMinutes)
    if ($minutes -ge 0) { Write-Line 'OK' ("expires in {0} min" -f $minutes) }
    else { Write-Line 'FAIL' ("expired {0} min ago: 401 (the API allows 2 minutes of clock skew)" -f (-$minutes)) }
}

if ($name -is [string] -and $name.Trim().Length -gt 0) { Write-Line 'OK' 'name present: stored as closed_by_name on a close (never logged)' }
else { Write-Line 'EXTRA' 'no name: closes are recorded with the oid only (the client didn''t ask for the profile scope)' }

Write-Host ''
if ($Path -or $ClearClipboard) { Write-Host 'The token itself was not printed.' }
else { Write-Host 'The token itself was not printed. It is still on the clipboard (add -ClearClipboard to overwrite it after reading).' }
exit 0
