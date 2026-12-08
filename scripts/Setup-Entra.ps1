<#
.SYNOPSIS
Creates or checks TxnWatch's Microsoft Entra objects (two app registrations, their service principals,
admin consent and two role assignments) with the Azure CLI.

.DESCRIPTION
Every name and value comes from scripts/entra/txnwatch-entra.json (the single source of truth). The script
contains no hard-coded role, scope, permission or app names.

Create mode (default) is idempotent: it finds each object by exact display name, creates what is missing,
and reports what already matches. -Check changes nothing in Entra and reports whether an existing setup
(made by hand or by this script) matches the manifest.

Order: API app, API service principal (assignment required), docs app, docs service principal, admin consent,
users (looked up only), role assignments.

Safety rules:
  - Never runs 'az login'. You sign in first:  az login --tenant <tenant id> --allow-no-subscriptions
  - Never creates users, never touches passwords, never touches directory-wide settings.
  - Never deletes an app registration or a service principal.
  - Only touches objects whose display name starts with 'TxnWatch' and users whose name starts with 'txnwatch-'.
  - Changing a scope or role that already exists, and removing anything extra, happen only with -Force.
    Without it they are reported as DIFFERS / EXTRA.
  - Every property is checked as it is read (present, and the right shape: a GUID where an id belongs, text
    where a name belongs, a list where a list belongs). If Graph's answer can't be read, that step reports FAIL
    and the rest of the run is read-only, -Force or not: nothing is created, changed or removed on the strength
    of an answer the script didn't understand.

Each check prints one line: OK, CREATED, UPDATED, MISSING, DIFFERS, EXTRA or FAIL.
EXTRA is a warning, except security findings (a secret or certificate on the docs app, implicit grant on,
assignment required off), which are FAIL.

Exit codes: 0 everything matches, 1 drift (MISSING, DIFFERS or FAIL), 2 preflight failed
(az missing, not signed in, wrong tenant).

Runs on Windows PowerShell 5.1 and PowerShell 7. tests/TxnWatch.UnitTests/Entra/SetupEntraScriptTests.cs runs it
against recorded Graph answers (fake IDs) under every PowerShell it finds.

.PARAMETER Check
Read-only. Every write helper throws if this is set. Reports one line per check, then the tenant ID and the
two client IDs (not secrets).

.PARAMETER TenantId
The tenant you expect to be signed in to. Default: the tenant of the current az login. If it differs from the
signed-in tenant the script stops with exit code 2.

.PARAMETER ReaderUpn
The reader test user's sign-in name. Default: the manifest's reader prefix plus @ plus the tenant's initial
domain (found through Graph /organization). Must start with 'txnwatch-'.

.PARAMETER ReviewerUpn
The reviewer test user's sign-in name. Default as for -ReaderUpn. Must start with 'txnwatch-'.

.PARAMETER ApiPort
The port of the API's HTTPS address, used for the docs app's redirect URI. Default: apiPort in the manifest.

.PARAMETER WriteUserSecrets
After the run, store the tenant ID and the two client IDs with 'dotnet user-secrets set --id <userSecretsId>'.
Allowed together with -Check: it writes only your local user-secrets, not Entra.

.PARAMETER Force
Allow changes to scopes or roles that already exist (disable, save, change) and removal of anything extra
(redirect URIs, scopes, roles, permissions, grants, role assignments). Never acts on an answer it couldn't read.

.EXAMPLE
.\scripts\Setup-Entra.ps1 -Check
Read-only comparison of your tenant with the manifest. Exit code 0 means everything matches.

.EXAMPLE
.\scripts\Setup-Entra.ps1
Creates whatever is missing, then reports. Users must already exist (create them in the portal first).

.EXAMPLE
.\scripts\Setup-Entra.ps1 -Check -WriteUserSecrets
Checks, then writes the three IDs into the local user-secrets store.

.EXAMPLE
.\scripts\Setup-Entra.ps1 -TenantId 00000000-0000-0000-0000-000000000000 -ApiPort 7243 -Force
Stops with exit code 2 unless that tenant is the signed-in one; with -Force it also corrects drifted scopes and roles.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Check,
    [string]$TenantId,
    [string]$ReaderUpn,
    [string]$ReviewerUpn,
    [ValidateRange(0, 65535)]
    [int]$ApiPort,
    [switch]$WriteUserSecrets,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:GraphAppId = '00000003-0000-0000-c000-000000000000'   # Microsoft Graph, the same in every tenant
$script:Cmdlet = $PSCmdlet
$script:UpnOverride = @($ReaderUpn, $ReviewerUpn)
$script:ReadOnly = ($Check.IsPresent -or [bool]$WhatIfPreference)
$script:ReadFailed = $false
$script:Results = New-Object System.Collections.ArrayList

# ---------------------------------------------------------------------------------------------- small helpers

function Add-Result {
    param(
        [ValidateSet('OK', 'CREATED', 'UPDATED', 'MISSING', 'DIFFERS', 'EXTRA', 'FAIL')]
        [string]$Status,
        [string]$Message
    )
    [void]$script:Results.Add([pscustomobject]@{ Status = $Status; Message = $Message })
    $color = 'Gray'
    switch ($Status) {
        'OK' { $color = 'Green' }
        'CREATED' { $color = 'Cyan' }
        'UPDATED' { $color = 'Cyan' }
        'EXTRA' { $color = 'Yellow' }
        default { $color = 'Red' }
    }
    Write-Host ('{0,-8} {1}' -f $Status, $Message) -ForegroundColor $color
}

function Write-Note {
    param([string]$Message)
    Write-Host ('         ' + $Message) -ForegroundColor DarkGray
}

function Stop-Preflight {
    param([string]$Message)
    Write-Host ('PREFLIGHT FAILED: ' + $Message) -ForegroundColor Red
    exit 2
}

function Assert-Writable {
    param([string]$What)
    if ($script:ReadOnly) {
        throw ('Read-only run (-Check, -WhatIf, or an answer that could not be read): refusing to write: ' + $What)
    }
}

function Test-CanChange {
    # True when the run may change something it found different or extra: -Force, and nothing made it read-only.
    return ($Force.IsPresent -and -not $script:ReadOnly)
}

function Test-SameText {
    param($A, $B)
    return ([string]$A -ceq [string]$B)
}

function Test-SameList {
    # Same items in any order. Lists are passed as arrays, never as $null.
    param([object[]]$A, [object[]]$B)
    if ($null -eq $A) { $A = @() }
    if ($null -eq $B) { $B = @() }
    $x = (@($A | ForEach-Object { [string]$_ }) | Sort-Object -CaseSensitive) -join "`n"
    $y = (@($B | ForEach-Object { [string]$_ }) | Sort-Object -CaseSensitive) -join "`n"
    return ($x -ceq $y)
}

# ---------------------------------------------------------------------------------------------- reading Graph's answers
#
# Windows PowerShell 5.1 unrolls a function's array output: an empty array arrives as $null and a one-item array as
# that item. The first version of this script answered with "return , @(...)" and also wrapped its calls in
# "@(...)", which nests the list instead. Its first -Check against a real tenant (2026-12-07) showed the damage: an
# empty list counted 1 (three "redirect URIs", two "credentials"), a one-item list didn't -contain its item (the
# identifier URI "missing"), and each "item" was the whole list, with no 'value' ("scope ''", and Graph's openid
# "not found"). Rules since then:
#   - A function that yields a list emits its items one by one, and every caller wraps the call in @(...).
#   - No function returns ", $array".
#   - Every property is read through Read-*: present, and the right shape. Anything else throws
#     InvalidDataException; Invoke-Step reports FAIL and the rest of the run is read-only, -Force or not.

function Stop-Unreadable {
    param([string]$Message)
    throw (New-Object System.IO.InvalidDataException $Message)
}

function Test-Unreadable {
    # True when the error, or an error it wraps, is a failed read.
    param([System.Exception]$Exception)
    $e = $Exception
    while ($null -ne $e) {
        if ($e -is [System.IO.InvalidDataException]) { return $true }
        if (($null -eq $e.InnerException) -and ($e -is [System.Management.Automation.IContainsErrorRecord]) -and
            ($null -ne $e.ErrorRecord) -and ($e.ErrorRecord.Exception -ne $e)) {
            $e = $e.ErrorRecord.Exception
        }
        else {
            $e = $e.InnerException
        }
    }
    return $false
}

function Get-Prop {
    # A scalar property, or $null when it is absent. Never for a list (it would be unrolled): use Read-Items.
    param($Obj, [string]$Name)
    if ($null -eq $Obj) { return $null }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

function Get-Field {
    # The property itself, not its value, so a list can't be unrolled on the way out. Absent → unreadable.
    param($Obj, [string]$Name, [string]$What)
    if ($null -eq $Obj) { Stop-Unreadable ("{0}: there is no object to read '{1}' from" -f $What, $Name) }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -eq $p) { Stop-Unreadable ("{0}: '{1}' is missing from Graph's answer" -f $What, $Name) }
    return $p
}

function Read-Text {
    # Text. Empty only with -AllowEmpty; $null only with -AllowNull; absent (→ $null) only with -Optional.
    param($Obj, [string]$Name, [string]$What, [switch]$AllowEmpty, [switch]$AllowNull, [switch]$Optional)
    if ($Optional -and ($null -ne $Obj) -and ($null -eq $Obj.PSObject.Properties[$Name])) { return $null }
    $v = (Get-Field $Obj $Name $What).Value
    if ($null -eq $v) {
        if ($AllowNull) { return $null }
        Stop-Unreadable ("{0}: '{1}' is null" -f $What, $Name)
    }
    if ($v -isnot [string]) { Stop-Unreadable ("{0}: '{1}' is not text" -f $What, $Name) }
    if (($v.Length -eq 0) -and -not $AllowEmpty) { Stop-Unreadable ("{0}: '{1}' is empty" -f $What, $Name) }
    return $v
}

function Read-Id {
    # A GUID, as text.
    param($Obj, [string]$Name, [string]$What)
    $v = Read-Text $Obj $Name $What
    $g = [guid]::Empty
    if (-not [guid]::TryParse($v, [ref]$g)) { Stop-Unreadable ("{0}: '{1}' is not a GUID" -f $What, $Name) }
    return $v
}

function Read-Flag {
    param($Obj, [string]$Name, [string]$What)
    $v = (Get-Field $Obj $Name $What).Value
    if ($v -isnot [bool]) { Stop-Unreadable ("{0}: '{1}' is not true or false" -f $What, $Name) }
    return $v
}

function Read-Object {
    # A nested object such as web, spa or api.
    param($Obj, [string]$Name, [string]$What)
    $v = (Get-Field $Obj $Name $What).Value
    if (($null -eq $v) -or ($v -is [string]) -or ($v -is [System.ValueType]) -or ($v -is [System.Collections.IEnumerable])) {
        Stop-Unreadable ("{0}: '{1}' is not an object" -f $What, $Name)
    }
    return $v
}

function Read-Items {
    # A list's items, emitted one by one: call it as @(Read-Items ...). An empty list emits nothing.
    param($Obj, [string]$Name, [string]$What)
    $v = (Get-Field $Obj $Name $What).Value
    if (($null -eq $v) -or ($v -is [string]) -or ($v -isnot [System.Collections.IList])) {
        Stop-Unreadable ("{0}: '{1}' is not a list" -f $What, $Name)
    }
    foreach ($item in $v) { $item }
}

function Read-TextItems {
    # A list of non-empty texts, emitted one by one.
    param($Obj, [string]$Name, [string]$What)
    foreach ($item in @(Read-Items $Obj $Name $What)) {
        if (($item -isnot [string]) -or ($item.Length -eq 0)) {
            Stop-Unreadable ("{0}: '{1}' holds an item that is not text" -f $What, $Name)
        }
        $item
    }
}

function Read-Page {
    # A Graph collection answer ({ "value": [ ... ] }), its items emitted one by one. A paged answer is part of a
    # list, and "missing" or "extra" decided from part of a list would be wrong: unreadable.
    param($Response, [string]$What)
    if ($null -ne (Get-Prop $Response '@odata.nextLink')) {
        Stop-Unreadable ("{0}: Graph's answer has more than one page" -f $What)
    }
    Read-Items $Response 'value' $What
}

function Get-One {
    param($Response, [string]$What)
    $items = @(Read-Page $Response $What)
    if ($items.Count -gt 1) { throw ("ambiguous: {0} objects match {1}; remove the duplicates in the portal and run again" -f $items.Count, $What) }
    if ($items.Count -eq 0) { return $null }
    return $items[0]
}

# ---------------------------------------------------------------------------------------------- az and Graph

function Invoke-Az {
    # The only place that starts az. Adds -o json --only-show-errors, checks the exit code, parses the JSON.
    param([Parameter(Mandatory)][string[]]$AzArgs)
    $all = @($AzArgs) + @('-o', 'json', '--only-show-errors')

    # On Windows az is az.cmd, a batch file: cmd.exe reinterprets & | < > ^ ( ) and quotes in an argument, cutting it
    # short or running part of it as a command. URLs reach this point percent-encoded and JSON bodies go through a
    # file, so such a character means something is wrong: stop rather than send a mangled request. (Percent signs are
    # left alone: the encoded URLs need them, and cmd.exe keeps them when no environment variable of that name exists.)
    foreach ($arg in $all) {
        if ($arg -match '[&|<>^()"\r\n]') {
            throw ("refusing to pass an argument with a character cmd.exe would reinterpret to az: " + $arg)
        }
    }

    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # PS 5.1 turns native stderr into ErrorRecords; we read them ourselves
    try {
        $raw = @(& az @all 2>&1)
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prev
    }
    $errText = (@($raw | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } |
            ForEach-Object { $_.ToString() }) -join "`n").Trim()
    $outText = (@($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } |
            ForEach-Object { [string]$_ }) -join "`n").Trim()
    if ($code -ne 0) {
        $shown = (@($AzArgs | Where-Object { $_ -notlike '@*' }) | Select-Object -First 6) -join ' '
        if ($errText.Length -gt 600) { $errText = $errText.Substring(0, 600) + '...' }
        throw ("az failed (exit $code): az $shown`n$errText")
    }
    if ([string]::IsNullOrWhiteSpace($outText)) { return $null }
    try {
        $parsed = $outText | ConvertFrom-Json
    }
    catch {
        throw ('az returned output that is not JSON: ' + $outText.Substring(0, [Math]::Min(200, $outText.Length)))
    }
    # Graph's answers are objects; returning one can't unroll anything.
    return $parsed
}

function Invoke-Graph {
    # Microsoft Graph through 'az rest'. Bodies go through a UTF-8 (no BOM) temp file, deleted in finally.
    param(
        [ValidateSet('GET', 'POST', 'PATCH', 'DELETE')][string]$Method,
        [Parameter(Mandatory)][string]$Path,
        $Body
    )
    if ($Method -ne 'GET') { Assert-Writable ($Method + ' ' + $Path) }
    $azArgs = @('rest', '--method', $Method, '--url', ('https://graph.microsoft.com/v1.0' + $Path))
    $tmp = $null
    try {
        if ($null -ne $Body) {
            $json = ConvertTo-Json -InputObject $Body -Depth 10
            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('txnwatch-entra-' + [guid]::NewGuid().ToString('N') + '.json')
            [IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding $false))
            $azArgs += @('--headers', 'Content-Type=application/json', '--body', ('@' + $tmp))
        }
        return (Invoke-Az -AzArgs $azArgs)
    }
    finally {
        if (($null -ne $tmp) -and (Test-Path -LiteralPath $tmp)) { Remove-Item -LiteralPath $tmp -Force }
    }
}

function Invoke-WithRetry {
    # A new app or service principal can take a few seconds to be visible to the next Graph call.
    param([scriptblock]$Action, [int]$Attempts = 6)
    for ($i = 1; $i -le $Attempts; $i++) {
        try { return (& $Action) }
        catch {
            if ($i -eq $Attempts) { throw }
            Start-Sleep -Seconds 5
        }
    }
}

function Get-FilterQuery {
    param([string]$Collection, [string]$Property, [string]$Value)
    $f = $Property + " eq '" + $Value.Replace("'", "''") + "'"
    return ($Collection + '?$filter=' + [uri]::EscapeDataString($f))
}

function Invoke-Step {
    # Runs one step. If Graph's answer can't be read, the step reports FAIL and returns $null, and the rest of the run
    # is read-only: nothing is created, changed or removed on the strength of an answer the script didn't understand.
    param([string]$StepName, [scriptblock]$Body)
    try {
        return (& $Body)
    }
    catch {
        if (-not (Test-Unreadable $_.Exception)) { throw }
        Add-Result FAIL ("{0}: could not read Graph's answer ({1}); nothing was changed" -f $StepName, $_.Exception.Message)
        if (-not $script:ReadOnly) { Write-Note 'From here on the run is read-only: an answer it could not read must not lead to a change.' }
        $script:ReadOnly = $true
        $script:ReadFailed = $true
        return $null
    }
}

# ---------------------------------------------------------------------------------------------- manifest

$manifestPath = Join-Path (Join-Path $PSScriptRoot 'entra') 'txnwatch-entra.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { Stop-Preflight ("manifest not found: $manifestPath") }
$M = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

if (-not $M.api.displayName.StartsWith('TxnWatch') -or -not $M.docs.displayName.StartsWith('TxnWatch')) {
    Stop-Preflight 'the manifest names an app that does not start with TxnWatch; this script refuses to touch it'
}
foreach ($u in @($M.users)) {
    if (-not ([string]$u.upnPrefix).StartsWith('txnwatch-')) { Stop-Preflight 'the manifest names a user that does not start with txnwatch-' }
}
if (-not $PSBoundParameters.ContainsKey('ApiPort') -or $ApiPort -eq 0) { $ApiPort = [int]$M.apiPort }
$redirectUri = 'https://localhost:' + $ApiPort + $M.docs.redirectPath

# ---------------------------------------------------------------------------------------------- views: Graph objects, read and checked

function Read-Scopes {
    param($Api, [string]$What)
    foreach ($s in @(Read-Items $Api 'oauth2PermissionScopes' $What)) {
        $w = $What + ', a scope'
        [pscustomobject]@{
            id                      = Read-Id $s 'id' $w
            value                   = Read-Text $s 'value' $w
            isEnabled               = Read-Flag $s 'isEnabled' $w
            type                    = Read-Text $s 'type' $w
            adminConsentDisplayName = Read-Text $s 'adminConsentDisplayName' $w -AllowEmpty -AllowNull
            adminConsentDescription = Read-Text $s 'adminConsentDescription' $w -AllowEmpty -AllowNull
            userConsentDisplayName  = Read-Text $s 'userConsentDisplayName' $w -AllowEmpty -AllowNull -Optional
            userConsentDescription  = Read-Text $s 'userConsentDescription' $w -AllowEmpty -AllowNull -Optional
        }
    }
}

function Read-Roles {
    param($App, [string]$What)
    foreach ($r in @(Read-Items $App 'appRoles' $What)) {
        $w = $What + ', an app role'
        [pscustomobject]@{
            id                 = Read-Id $r 'id' $w
            value              = Read-Text $r 'value' $w
            isEnabled          = Read-Flag $r 'isEnabled' $w
            displayName        = Read-Text $r 'displayName' $w -AllowEmpty -AllowNull
            description        = Read-Text $r 'description' $w -AllowEmpty -AllowNull
            allowedMemberTypes = @(Read-TextItems $r 'allowedMemberTypes' $w)
        }
    }
}

function Read-Permissions {
    # requiredResourceAccess as 'resourceAppId|permissionId|type' keys, emitted one by one.
    param($App, [string]$What)
    foreach ($r in @(Read-Items $App 'requiredResourceAccess' $What)) {
        $w = $What + ', a requested permission'
        $resource = Read-Id $r 'resourceAppId' $w
        foreach ($ra in @(Read-Items $r 'resourceAccess' $w)) {
            $id = Read-Id $ra 'id' $w
            $type = Read-Text $ra 'type' $w
            if (@('Scope', 'Role') -cnotcontains $type) { Stop-Unreadable ("{0}: type '{1}' is neither Scope nor Role" -f $w, $type) }
            $resource + '|' + $id + '|' + $type
        }
    }
}

function Read-AppView {
    # An app registration: every property the script compares or writes back, read and checked.
    param($App, [string]$Label)
    $what = "app registration '$Label'"
    $api = Read-Object $App 'api' $what
    $web = Read-Object $App 'web' $what
    $implicit = Read-Object $web 'implicitGrantSettings' ($what + ', web')
    $version = (Get-Field $api 'requestedAccessTokenVersion' ($what + ', api')).Value
    if ($null -eq $version) { $version = 1 }   # null means version 1 tokens
    elseif (($version -isnot [int]) -and ($version -isnot [long])) {
        Stop-Unreadable ("{0}: 'requestedAccessTokenVersion' is not a number" -f $what)
    }
    return [pscustomobject]@{
        Id                   = Read-Id $App 'id' $what
        AppId                = Read-Id $App 'appId' $what
        SignInAudience       = Read-Text $App 'signInAudience' $what
        IdentifierUris       = @(Read-TextItems $App 'identifierUris' $what)
        TokenVersion         = [int]$version
        Scopes               = @(Read-Scopes $api ($what + ', api'))
        Roles                = @(Read-Roles $App $what)
        Permissions          = @(Read-Permissions $App $what)
        WebRedirectUris      = @(Read-TextItems $web 'redirectUris' ($what + ', web'))
        SpaRedirectUris      = @(Read-TextItems (Read-Object $App 'spa' $what) 'redirectUris' ($what + ', spa'))
        PublicRedirectUris   = @(Read-TextItems (Read-Object $App 'publicClient' $what) 'redirectUris' ($what + ', publicClient'))
        ImplicitAccessTokens = Read-Flag $implicit 'enableAccessTokenIssuance' ($what + ', implicit grant')
        ImplicitIdTokens     = Read-Flag $implicit 'enableIdTokenIssuance' ($what + ', implicit grant')
        Secrets              = @(Read-Items $App 'passwordCredentials' $what).Count
        Certificates         = @(Read-Items $App 'keyCredentials' $what).Count
    }
}

function Read-SpView {
    param($Sp, [string]$Label)
    $what = "service principal for '$Label'"
    return [pscustomobject]@{
        Id                 = Read-Id $Sp 'id' $what
        AppId              = Read-Id $Sp 'appId' $what
        AssignmentRequired = Read-Flag $Sp 'appRoleAssignmentRequired' $what
    }
}

function Read-GraphView {
    # Microsoft Graph's service principal: its object id (consent is granted on it) and the ids of the delegated
    # permissions the docs app requests, looked up by value.
    $what = 'the Microsoft Graph service principal'
    $sp = Get-One (Invoke-Graph -Method GET -Path (Get-FilterQuery '/servicePrincipals' 'appId' $script:GraphAppId)) $what
    if ($null -eq $sp) { throw ($what + ' was not found in this tenant') }
    $scopes = @(Read-Items $sp 'oauth2PermissionScopes' $what)
    $ids = @{}
    foreach ($perm in @($M.docs.graphDelegatedPermissions)) {
        $found = @($scopes | Where-Object { (Get-Prop $_ 'value') -ceq $perm })
        if ($found.Count -ne 1) { throw ("{0} has {1} delegated permission(s) named '{2}', expected 1" -f $what, $found.Count, $perm) }
        $ids[$perm] = Read-Id $found[0] 'id' ($what + ", permission '$perm'")
    }
    return [pscustomobject]@{ Id = Read-Id $sp 'id' $what; ScopeIds = $ids }
}

function Read-Grants {
    param($Response, [string]$What)
    foreach ($g in @(Read-Page $Response $What)) {
        $w = $What + ', a grant'
        $scope = [string](Read-Text $g 'scope' $w -AllowEmpty -AllowNull)
        [pscustomobject]@{
            id          = Read-Text $g 'id' $w
            resourceId  = Read-Id $g 'resourceId' $w
            consentType = Read-Text $g 'consentType' $w
            scopes      = @($scope -split '\s+' | Where-Object { $_ -ne '' })
        }
    }
}

function Read-Assignments {
    param($Response, [string]$What)
    foreach ($x in @(Read-Page $Response $What)) {
        $w = $What + ', an assignment'
        [pscustomobject]@{
            id                   = Read-Text $x 'id' $w
            principalId          = Read-Id $x 'principalId' $w
            appRoleId            = Read-Id $x 'appRoleId' $w
            principalDisplayName = Read-Text $x 'principalDisplayName' $w -AllowEmpty -AllowNull -Optional
        }
    }
}

function Find-App {
    param([string]$DisplayName)
    return (Get-One (Invoke-Graph -Method GET -Path (Get-FilterQuery '/applications' 'displayName' $DisplayName)) "app registration '$DisplayName'")
}

# ---------------------------------------------------------------------------------------------- API app

function New-ScopeBody {
    # The manifest's scope with the given id. User-consent texts are kept from the existing scope: the manifest has none.
    param([string]$Id, $Current)
    $s = $M.api.scope
    $b = [ordered]@{
        id                      = $Id
        isEnabled               = $true
        value                   = $s.value
        type                    = $s.type
        adminConsentDisplayName = $s.adminConsentDisplayName
        adminConsentDescription = $s.adminConsentDescription
        userConsentDisplayName  = $null
        userConsentDescription  = $null
    }
    if ($null -ne $Current) {
        $b['userConsentDisplayName'] = $Current.userConsentDisplayName
        $b['userConsentDescription'] = $Current.userConsentDescription
    }
    return $b
}

function New-RoleBody {
    param($Role, [string]$Id)
    return [ordered]@{
        id                 = $Id
        isEnabled          = $true
        value              = $Role.value
        displayName        = $Role.displayName
        description        = $Role.description
        allowedMemberTypes = [object[]]@($Role.allowedMemberTypes)
    }
}

function ConvertTo-ItemBody {
    # An existing scope or role (as read), written back as it is, enabled or not.
    param($Item, [string]$Kind, [bool]$Enabled)
    if ($Kind -eq 'scope') {
        return [ordered]@{
            id                      = $Item.id
            isEnabled               = $Enabled
            value                   = $Item.value
            type                    = $Item.type
            adminConsentDisplayName = $Item.adminConsentDisplayName
            adminConsentDescription = $Item.adminConsentDescription
            userConsentDisplayName  = $Item.userConsentDisplayName
            userConsentDescription  = $Item.userConsentDescription
        }
    }
    return [ordered]@{
        id                 = $Item.id
        isEnabled          = $Enabled
        value              = $Item.value
        displayName        = $Item.displayName
        description        = $Item.description
        allowedMemberTypes = [object[]]@($Item.allowedMemberTypes)
    }
}

function Sync-ApiCollection {
    # Scopes or app roles: add what is missing; report differences and extras; fix or remove them only with -Force.
    # Graph replaces the whole list on PATCH, so the list sent back holds every item, each as it was read.
    param($App, [ValidateSet('scope', 'role')][string]$Kind)
    $isScope = ($Kind -eq 'scope')
    if ($isScope) {
        $existing = @($App.Scopes)
        $wanted = @($M.api.scope)
        $compare = @('value', 'isEnabled', 'type', 'adminConsentDisplayName', 'adminConsentDescription')
    }
    else {
        $existing = @($App.Roles)
        $wanted = @($M.api.appRoles)
        $compare = @('value', 'isEnabled', 'displayName', 'description', 'allowedMemberTypes')
    }
    $wantedValues = @($wanted | ForEach-Object { [string]$_.value })
    $final = New-Object System.Collections.ArrayList     # the list after the change
    $phase1 = New-Object System.Collections.ArrayList    # the same list, items to change or remove disabled first
    $changed = $false
    $needDisable = $false

    foreach ($w in $wanted) {
        # Matched case-insensitively, as Graph keeps values unique; a difference in case is reported as DIFFERS.
        $matching = @($existing | Where-Object { $_.value -eq $w.value })
        if ($matching.Count -eq 0) {
            if ($script:ReadOnly) {
                Add-Result MISSING ("{0} '{1}' is not defined on the API app" -f $Kind, $w.value)
            }
            else {
                $id = [guid]::NewGuid().ToString()
                if ($isScope) { $body = New-ScopeBody -Id $id -Current $null } else { $body = New-RoleBody -Role $w -Id $id }
                [void]$final.Add($body); [void]$phase1.Add($body); $changed = $true
                Add-Result CREATED ("{0} '{1}'" -f $Kind, $w.value)
            }
            continue
        }
        $cur = $matching[0]
        if ($isScope) { $want = New-ScopeBody -Id $cur.id -Current $cur } else { $want = New-RoleBody -Role $w -Id $cur.id }
        $diff = @()
        foreach ($k in $compare) {
            if ($k -eq 'allowedMemberTypes') {
                if (-not (Test-SameList @($cur.allowedMemberTypes) @($want[$k]))) { $diff += $k }
            }
            elseif (-not (Test-SameText $cur.$k $want[$k])) { $diff += $k }
        }
        if ($diff.Count -eq 0) {
            $keep = ConvertTo-ItemBody -Item $cur -Kind $Kind -Enabled $cur.isEnabled
            [void]$final.Add($keep); [void]$phase1.Add($keep)
            Add-Result OK ("{0} '{1}' matches" -f $Kind, $w.value)
        }
        elseif (Test-CanChange) {
            [void]$final.Add($want)
            [void]$phase1.Add((ConvertTo-ItemBody -Item $cur -Kind $Kind -Enabled $false))
            $changed = $true; $needDisable = $true
            Add-Result UPDATED ("{0} '{1}': fixing {2} (disabled, saved, then changed)" -f $Kind, $w.value, ($diff -join ', '))
        }
        else {
            $keep = ConvertTo-ItemBody -Item $cur -Kind $Kind -Enabled $cur.isEnabled
            [void]$final.Add($keep); [void]$phase1.Add($keep)
            Add-Result DIFFERS ("{0} '{1}' differs in {2}; run with -Force to fix it" -f $Kind, $w.value, ($diff -join ', '))
        }
    }

    foreach ($e in $existing) {
        if (@($wantedValues | Where-Object { $_ -eq $e.value }).Count -gt 0) { continue }
        if (Test-CanChange) {
            [void]$phase1.Add((ConvertTo-ItemBody -Item $e -Kind $Kind -Enabled $false))
            $changed = $true; $needDisable = $true
            Add-Result UPDATED ("{0} '{1}' is not in the manifest: removing it (disabled, saved, then removed)" -f $Kind, $e.value)
        }
        else {
            $keep = ConvertTo-ItemBody -Item $e -Kind $Kind -Enabled $e.isEnabled
            [void]$final.Add($keep); [void]$phase1.Add($keep)
            Add-Result EXTRA ("{0} '{1}' is not in the manifest; run with -Force to remove it" -f $Kind, $e.value)
        }
    }

    if ($changed) {
        $path = '/applications/' + $App.Id
        if ($needDisable) {
            if ($isScope) { $b1 = @{ api = @{ oauth2PermissionScopes = $phase1.ToArray() } } } else { $b1 = @{ appRoles = $phase1.ToArray() } }
            [void](Invoke-Graph -Method PATCH -Path $path -Body $b1)
        }
        if ($isScope) { $b2 = @{ api = @{ oauth2PermissionScopes = $final.ToArray() } } } else { $b2 = @{ appRoles = $final.ToArray() } }
        [void](Invoke-Graph -Method PATCH -Path $path -Body $b2)
    }
    return $changed
}

function Sync-ApiApp {
    $a = $M.api
    $label = $a.displayName
    $raw = Find-App $label
    if ($null -eq $raw) {
        if ($script:ReadOnly) {
            Add-Result MISSING "app registration '$label' (guide steps 2 to 6)"
            return $null
        }
        $roles = New-Object System.Collections.ArrayList
        foreach ($r in @($a.appRoles)) { [void]$roles.Add((New-RoleBody -Role $r -Id ([guid]::NewGuid().ToString()))) }
        $body = [ordered]@{
            displayName    = $label
            signInAudience = $a.signInAudience
            api            = [ordered]@{
                requestedAccessTokenVersion = [int]$a.requestedAccessTokenVersion
                oauth2PermissionScopes      = [object[]]@((New-ScopeBody -Id ([guid]::NewGuid().ToString()) -Current $null))
            }
            appRoles       = $roles.ToArray()
        }
        $created = Invoke-Graph -Method POST -Path '/applications' -Body $body
        $createdId = Read-Id $created 'id' "the new app registration '$label'"
        $createdAppId = Read-Id $created 'appId' "the new app registration '$label'"
        $uri = $a.identifierUri.Replace('{appId}', $createdAppId)
        Invoke-WithRetry { [void](Invoke-Graph -Method PATCH -Path ('/applications/' + $createdId) -Body @{ identifierUris = [object[]]@($uri) }) } | Out-Null
        Add-Result CREATED "app registration '$label'"
        $raw = Invoke-WithRetry { Invoke-Graph -Method GET -Path ('/applications/' + $createdId) }
    }
    else {
        Add-Result OK "app registration '$label' found"
    }

    # Everything is read and checked before anything is written.
    $app = Read-AppView $raw $label
    $path = '/applications/' + $app.Id
    $dirty = $false

    if (Test-SameText $app.SignInAudience $a.signInAudience) { Add-Result OK "sign-in audience is $($a.signInAudience)" }
    else { Add-Result DIFFERS "sign-in audience is '$($app.SignInAudience)', expected $($a.signInAudience); change it in the portal (Authentication, Supported account types)" }

    $wantUri = $a.identifierUri.Replace('{appId}', $app.AppId)
    $uris = @($app.IdentifierUris)
    $extraUris = @($uris | Where-Object { $_ -cne $wantUri })
    $target = $null
    if ($uris -ccontains $wantUri) { Add-Result OK "identifier URI $wantUri" }
    elseif ($script:ReadOnly) { Add-Result MISSING "identifier URI $wantUri" }
    else { $target = @($uris + $wantUri); Add-Result UPDATED "identifier URI $wantUri added" }
    foreach ($x in $extraUris) {
        if (Test-CanChange) { $target = @($wantUri); Add-Result UPDATED "removed extra identifier URI $x" }
        else { Add-Result EXTRA "identifier URI $x is not in the manifest; run with -Force to remove it" }
    }
    if ($null -ne $target) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ identifierUris = [object[]]$target }); $dirty = $true
    }

    if ($app.TokenVersion -eq [int]$a.requestedAccessTokenVersion) { Add-Result OK "access token version is $($app.TokenVersion)" }
    elseif ($script:ReadOnly) { Add-Result DIFFERS "access token version is $($app.TokenVersion), expected $($a.requestedAccessTokenVersion) (guide step 5)" }
    else {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ api = @{ requestedAccessTokenVersion = [int]$a.requestedAccessTokenVersion } })
        Add-Result UPDATED "access token version set to $($a.requestedAccessTokenVersion)"; $dirty = $true
    }

    if (Sync-ApiCollection -App $app -Kind 'scope') { $dirty = $true }
    if (Sync-ApiCollection -App $app -Kind 'role') { $dirty = $true }

    if ($app.Permissions.Count -eq 0) { Add-Result OK 'no API permissions requested (the API calls nothing)' }
    elseif (Test-CanChange) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ requiredResourceAccess = [object[]]@() })
        Add-Result UPDATED 'removed the API permissions from the API app'; $dirty = $true
    }
    else { Add-Result EXTRA 'the API app requests API permissions (for example the default Graph User.Read); run with -Force to remove them (guide step 6)' }

    $uriCount = $app.WebRedirectUris.Count + $app.SpaRedirectUris.Count + $app.PublicRedirectUris.Count
    if ($uriCount -eq 0) { Add-Result OK 'API app has no redirect URIs' }
    elseif (Test-CanChange) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ web = @{ redirectUris = [object[]]@() }; spa = @{ redirectUris = [object[]]@() }; publicClient = @{ redirectUris = [object[]]@() } })
        Add-Result UPDATED 'removed the redirect URIs from the API app'; $dirty = $true
    }
    else { Add-Result EXTRA "the API app has $uriCount redirect URI(s); it needs none; run with -Force to remove them" }

    $credCount = $app.Secrets + $app.Certificates
    if ($credCount -eq 0) { Add-Result OK 'API app has no secrets or certificates' }
    else { Add-Result EXTRA "the API app has $credCount secret or certificate credential(s); it needs none, remove them in the portal" }

    if ($dirty) { $app = Read-AppView (Invoke-Graph -Method GET -Path $path) $label }
    return $app
}

# ---------------------------------------------------------------------------------------------- service principals

function Sync-ServicePrincipal {
    param($App, [string]$Label, [bool]$AssignmentRequired)
    if ($null -eq $App) {
        Add-Result MISSING "service principal (enterprise application) for '$Label' (its app registration is missing or could not be read)"
        return $null
    }
    $raw = Get-One (Invoke-Graph -Method GET -Path (Get-FilterQuery '/servicePrincipals' 'appId' $App.AppId)) "service principal for '$Label'"
    if ($null -eq $raw) {
        if ($script:ReadOnly) {
            Add-Result MISSING "service principal (enterprise application) for '$Label'"
            return $null
        }
        $body = @{ appId = $App.AppId }
        if ($AssignmentRequired) { $body['appRoleAssignmentRequired'] = $true }
        $raw = Invoke-WithRetry { Invoke-Graph -Method POST -Path '/servicePrincipals' -Body $body }
        Add-Result CREATED "service principal (enterprise application) for '$Label'"
    }
    else {
        Add-Result OK "service principal (enterprise application) for '$Label' found"
    }
    $sp = Read-SpView $raw $Label
    if ($AssignmentRequired) {
        if ($sp.AssignmentRequired) { Add-Result OK "'$Label': assignment required is on" }
        elseif ($script:ReadOnly) { Add-Result FAIL "'$Label': assignment required is OFF: any user of the tenant could get a token (guide step 7)" }
        else {
            [void](Invoke-Graph -Method PATCH -Path ('/servicePrincipals/' + $sp.Id) -Body @{ appRoleAssignmentRequired = $true })
            Add-Result UPDATED "'$Label': assignment required switched on"
            $sp.AssignmentRequired = $true
        }
    }
    return $sp
}

# ---------------------------------------------------------------------------------------------- docs app

function ConvertTo-Rra {
    # 'resourceAppId|permissionId|type' keys → requiredResourceAccess.
    param([string[]]$Keys)
    $byRes = [ordered]@{}
    foreach ($k in @($Keys)) {
        $p = $k.Split('|')
        if (-not $byRes.Contains($p[0])) { $byRes[$p[0]] = New-Object System.Collections.ArrayList }
        [void]$byRes[$p[0]].Add([ordered]@{ id = $p[1]; type = $p[2] })
    }
    $out = New-Object System.Collections.ArrayList
    foreach ($res in $byRes.Keys) { [void]$out.Add([ordered]@{ resourceAppId = $res; resourceAccess = $byRes[$res].ToArray() }) }
    # A dictionary in an array: returned as the only item of a one-item array would be unrolled, so the caller wraps.
    foreach ($item in $out) { $item }
}

function Sync-DocsApp {
    param($ApiApp, $Graph)
    $d = $M.docs
    $label = $d.displayName
    $scopeValue = $M.api.scope.value

    # The permissions the docs app must request: the API's scope and Graph's delegated permissions, by their ids in
    # this tenant. Unknown (and then neither added nor removed) unless both were read.
    $wantKeys = $null
    $why = $null
    if ($null -eq $ApiApp) { $why = 'the API app is missing or could not be read' }
    elseif ($null -eq $Graph) { $why = "Microsoft Graph's permissions could not be read" }
    else {
        $apiScope = @($ApiApp.Scopes | Where-Object { $_.value -ceq $scopeValue })
        if ($apiScope.Count -eq 0) { $why = "the API app has no scope '$scopeValue'" }
        else {
            $wantKeys = @($ApiApp.AppId + '|' + $apiScope[0].id + '|Scope')
            foreach ($perm in @($d.graphDelegatedPermissions)) { $wantKeys += ($script:GraphAppId + '|' + $Graph.ScopeIds[$perm] + '|Scope') }
        }
    }

    $raw = Find-App $label
    if ($null -eq $raw) {
        if ($script:ReadOnly) {
            Add-Result MISSING "app registration '$label' (guide steps 8 and 9)"
            return $null
        }
        if ($null -eq $wantKeys) {
            Add-Result FAIL "cannot create '$label': $why"
            return $null
        }
        $body = [ordered]@{
            displayName            = $label
            signInAudience         = $d.signInAudience
            spa                    = [ordered]@{ redirectUris = [object[]]@($redirectUri) }
            requiredResourceAccess = [object[]]@(ConvertTo-Rra -Keys $wantKeys)
        }
        $created = Invoke-Graph -Method POST -Path '/applications' -Body $body
        $createdId = Read-Id $created 'id' "the new app registration '$label'"
        Add-Result CREATED "app registration '$label' (SPA redirect URI $redirectUri)"
        $raw = Invoke-WithRetry { Invoke-Graph -Method GET -Path ('/applications/' + $createdId) }
    }
    else {
        Add-Result OK "app registration '$label' found"
    }

    # Everything is read and checked before anything is written.
    $app = Read-AppView $raw $label
    $path = '/applications/' + $app.Id
    $dirty = $false

    if (Test-SameText $app.SignInAudience $d.signInAudience) { Add-Result OK "sign-in audience is $($d.signInAudience)" }
    else { Add-Result DIFFERS "'$label': sign-in audience is '$($app.SignInAudience)', expected $($d.signInAudience); change it in the portal" }

    # SPA redirect URI
    $spa = @($app.SpaRedirectUris)
    $target = $null
    if ($spa -ccontains $redirectUri) { Add-Result OK "SPA redirect URI $redirectUri" }
    elseif ($script:ReadOnly) { Add-Result MISSING "SPA redirect URI $redirectUri (guide step 8)" }
    else { $target = @($spa + $redirectUri); Add-Result UPDATED "SPA redirect URI $redirectUri added" }
    foreach ($x in @($spa | Where-Object { $_ -cne $redirectUri })) {
        if (Test-CanChange) { $target = @($redirectUri); Add-Result UPDATED "removed extra SPA redirect URI $x" }
        else { Add-Result EXTRA "extra SPA redirect URI $x; run with -Force to remove it" }
    }
    if ($null -ne $target) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ spa = @{ redirectUris = [object[]]$target } }); $dirty = $true
    }
    foreach ($platform in @(@{ Name = 'web'; Uris = @($app.WebRedirectUris) }, @{ Name = 'publicClient'; Uris = @($app.PublicRedirectUris) })) {
        $count = $platform.Uris.Count
        if ($count -eq 0) { continue }
        if (Test-CanChange) {
            [void](Invoke-Graph -Method PATCH -Path $path -Body @{ $platform.Name = @{ redirectUris = [object[]]@() } }); $dirty = $true
            Add-Result UPDATED "removed $count redirect URI(s) from the '$($platform.Name)' platform (the docs page must use the SPA platform)"
        }
        else { Add-Result EXTRA "$count redirect URI(s) on the '$($platform.Name)' platform; the docs page must use the SPA platform; run with -Force to remove them" }
    }

    # Security findings
    if ($app.ImplicitAccessTokens -or $app.ImplicitIdTokens) {
        if (Test-CanChange) {
            [void](Invoke-Graph -Method PATCH -Path $path -Body @{ web = @{ implicitGrantSettings = @{ enableAccessTokenIssuance = $false; enableIdTokenIssuance = $false } } }); $dirty = $true
            Add-Result UPDATED "'$label': implicit grant switched off"
        }
        else { Add-Result FAIL "'$label': implicit grant is ON (access or ID token issuance); the docs page uses code + PKCE; run with -Force (guide step 8)" }
    }
    else { Add-Result OK "'$label': implicit grant is off" }
    if (($app.Secrets + $app.Certificates) -gt 0) {
        Add-Result FAIL "'$label' has $($app.Secrets) secret(s) and $($app.Certificates) certificate(s): a browser app cannot keep one; remove them in the portal (guide step 8, Certificates and secrets)"
    }
    else { Add-Result OK "'$label' has no secrets or certificates" }

    # Requested permissions
    if ($null -eq $wantKeys) {
        Add-Result FAIL "'$label': requested permissions not compared, and not changed: $why"
    }
    else {
        $haveKeys = @($app.Permissions)
        $missing = @($wantKeys | Where-Object { $haveKeys -notcontains $_ })
        $extra = @($haveKeys | Where-Object { $wantKeys -notcontains $_ })
        if (($missing.Count -eq 0) -and ($extra.Count -eq 0)) {
            Add-Result OK ("'{0}' requests exactly: {1}, {2}" -f $label, $scopeValue, (@($d.graphDelegatedPermissions) -join ', '))
        }
        else {
            $target = $null
            if ($missing.Count -gt 0) {
                if ($script:ReadOnly) { Add-Result MISSING "'$label' does not request $($missing.Count) required permission(s) (guide step 9)" }
                else { $target = @($haveKeys + $missing); Add-Result UPDATED "'$label': added $($missing.Count) required permission(s)" }
            }
            if ($extra.Count -gt 0) {
                if (Test-CanChange) { $target = @($wantKeys); Add-Result UPDATED "'$label': removed $($extra.Count) extra permission(s)" }
                else { Add-Result EXTRA "'$label' requests $($extra.Count) extra permission(s) (for example the default Graph User.Read); run with -Force to remove them (guide step 9)" }
            }
            if ($null -ne $target) {
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ requiredResourceAccess = [object[]]@(ConvertTo-Rra -Keys $target) }); $dirty = $true
            }
        }
    }
    if ($dirty) { $app = Read-AppView (Invoke-Graph -Method GET -Path $path) $label }
    return $app
}

# ---------------------------------------------------------------------------------------------- admin consent

function Sync-Consent {
    param($DocsSp, $ApiSp, $Graph)
    $apiResource = $null; if ($null -ne $ApiSp) { $apiResource = $ApiSp.Id }
    $graphResource = $null; if ($null -ne $Graph) { $graphResource = $Graph.Id }
    $wants = @(
        @{ Name = $M.api.displayName; ResourceId = $apiResource; Scopes = @($M.api.scope.value) },
        @{ Name = 'Microsoft Graph'; ResourceId = $graphResource; Scopes = @($M.docs.graphDelegatedPermissions) }
    )
    if ($null -eq $DocsSp) {
        foreach ($w in $wants) { Add-Result MISSING "admin consent for $($w.Scopes -join ' ') on $($w.Name) (the docs service principal is missing or could not be read)" }
        return
    }
    $grants = @(Read-Grants (Invoke-Graph -Method GET -Path (Get-FilterQuery '/oauth2PermissionGrants' 'clientId' $DocsSp.Id)) "admin consent for '$($M.docs.displayName)'")
    foreach ($w in $wants) {
        $text = @($w.Scopes) -join ' '
        if ($null -eq $w.ResourceId) {
            Add-Result MISSING "admin consent for '$text' on $($w.Name) (its service principal is missing or could not be read)"
            continue
        }
        $found = @($grants | Where-Object { ($_.resourceId -eq $w.ResourceId) -and ($_.consentType -eq 'AllPrincipals') })
        if ($found.Count -eq 0) {
            if ($script:ReadOnly) { Add-Result MISSING "admin consent for '$text' on $($w.Name) (guide step 9, Grant admin consent)" }
            else {
                $body = [ordered]@{ clientId = $DocsSp.Id; consentType = 'AllPrincipals'; resourceId = $w.ResourceId; scope = $text }
                [void](Invoke-WithRetry { Invoke-Graph -Method POST -Path '/oauth2PermissionGrants' -Body $body })
                Add-Result CREATED "admin consent for '$text' on $($w.Name)"
            }
            continue
        }
        $g = $found[0]
        $have = @($g.scopes)
        $lack = @(@($w.Scopes) | Where-Object { $have -cnotcontains $_ })
        $more = @($have | Where-Object { @($w.Scopes) -cnotcontains $_ })
        if (($lack.Count -eq 0) -and ($more.Count -eq 0)) { Add-Result OK "admin consent for '$text' on $($w.Name)"; continue }
        $new = $null
        if ($lack.Count -gt 0) {
            if ($script:ReadOnly) { Add-Result MISSING "admin consent on $($w.Name) lacks: $($lack -join ' ')" }
            else { $new = (@($have + $lack) -join ' '); Add-Result UPDATED "admin consent on $($w.Name) now includes: $($lack -join ' ')" }
        }
        if ($more.Count -gt 0) {
            if (Test-CanChange) { $new = $text; Add-Result UPDATED "admin consent on $($w.Name): removed extra '$($more -join ' ')'" }
            else { Add-Result EXTRA "admin consent on $($w.Name) also grants: $($more -join ' '); run with -Force to remove it" }
        }
        if ($null -ne $new) {
            [void](Invoke-Graph -Method PATCH -Path ('/oauth2PermissionGrants/' + $g.id) -Body @{ scope = $new })
        }
    }
}

# ---------------------------------------------------------------------------------------------- users and role assignments

function Get-InitialDomain {
    $what = 'Graph /organization'
    $orgs = @(Read-Page (Invoke-Graph -Method GET -Path '/organization') $what)
    if ($orgs.Count -ne 1) { throw ("{0} returned {1} organizations, expected 1; pass -ReaderUpn and -ReviewerUpn" -f $what, $orgs.Count) }
    foreach ($dom in @(Read-Items $orgs[0] 'verifiedDomains' $what)) {
        if (Read-Flag $dom 'isInitial' ($what + ', a domain')) { return (Read-Text $dom 'name' ($what + ', a domain')) }
    }
    throw 'could not find the tenant initial domain through Graph /organization; pass -ReaderUpn and -ReviewerUpn'
}

function Sync-Users {
    param($ApiApp, $ApiSp)
    $apiLabel = $M.api.displayName

    # Read first: the API's role assignments, then each test user. Writes come after.
    $assignments = @()
    if ($null -ne $ApiSp) {
        $assignments = @(Read-Assignments (Invoke-Graph -Method GET -Path ('/servicePrincipals/' + $ApiSp.Id + '/appRoleAssignedTo')) "role assignments of '$apiLabel'")
    }
    $domain = $null
    $people = New-Object System.Collections.ArrayList
    $allUsers = @($M.users)
    for ($i = 0; $i -lt $allUsers.Count; $i++) {
        $u = $allUsers[$i]
        $upn = $null
        if ($i -lt $script:UpnOverride.Count) { $upn = $script:UpnOverride[$i] }   # -ReaderUpn, -ReviewerUpn: manifest order
        if ([string]::IsNullOrEmpty($upn)) {
            if ($null -eq $domain) { $domain = Get-InitialDomain }
            $upn = $u.upnPrefix + '@' + $domain
        }
        if (-not $upn.StartsWith('txnwatch-')) { throw "refusing to touch user '$upn': the name must start with txnwatch-" }
        $user = Get-One (Invoke-Graph -Method GET -Path (Get-FilterQuery '/users' 'userPrincipalName' $upn)) "user '$upn'"
        $userId = $null
        if ($null -ne $user) { $userId = Read-Id $user 'id' "user '$upn'" }
        [void]$people.Add([pscustomobject]@{ Upn = $upn; Role = [string]$u.role; Id = $userId })
    }
    $ourIds = @($people | Where-Object { $null -ne $_.Id } | ForEach-Object { $_.Id })
    $allFound = (@($people | Where-Object { $null -eq $_.Id }).Count -eq 0)

    foreach ($p in $people) {
        if ($null -eq $p.Id) {
            Add-Result MISSING "user '$($p.Upn)' not found: create it in the portal (guide step 1); its role assignment is skipped"
            continue
        }
        Add-Result OK "user '$($p.Upn)' exists"
        if (($null -eq $ApiSp) -or ($null -eq $ApiApp)) {
            Write-Note "role assignment for '$($p.Upn)' skipped: the API app or its service principal is missing or could not be read"
            continue
        }
        $role = @($ApiApp.Roles | Where-Object { $_.value -ceq $p.Role })
        if ($role.Count -eq 0) {
            Write-Note "role assignment for '$($p.Upn)' skipped: role '$($p.Role)' is not defined"
            continue
        }
        $mine = @($assignments | Where-Object { $_.principalId -eq $p.Id })
        $right = @($mine | Where-Object { $_.appRoleId -eq $role[0].id })
        $wrong = @($mine | Where-Object { $_.appRoleId -ne $role[0].id })
        if ($right.Count -gt 0) { Add-Result OK "'$($p.Upn)' has role '$($p.Role)'" }
        elseif ($script:ReadOnly) { Add-Result MISSING "'$($p.Upn)' is not assigned role '$($p.Role)' (guide step 7)" }
        else {
            $body = [ordered]@{ principalId = $p.Id; resourceId = $ApiSp.Id; appRoleId = $role[0].id }
            [void](Invoke-WithRetry { Invoke-Graph -Method POST -Path ('/servicePrincipals/' + $ApiSp.Id + '/appRoleAssignedTo') -Body $body })
            Add-Result CREATED "'$($p.Upn)' assigned role '$($p.Role)'"
        }
        foreach ($x in $wrong) {
            if (Test-CanChange) {
                [void](Invoke-Graph -Method DELETE -Path ('/servicePrincipals/' + $ApiSp.Id + '/appRoleAssignedTo/' + $x.id))
                Add-Result UPDATED "removed a different role assignment from '$($p.Upn)'"
            }
            else { Add-Result EXTRA "'$($p.Upn)' also has a different role assignment; run with -Force to remove it" }
        }
    }

    # Anyone else assigned to the API: matched by object id, never by display name. Removed only with -Force, and
    # only when every test user was found: a missing one might be the same person under another name.
    foreach ($x in @($assignments | Where-Object { $ourIds -notcontains $_.principalId })) {
        $who = [string]$x.principalDisplayName
        if ((Test-CanChange) -and $allFound) {
            [void](Invoke-Graph -Method DELETE -Path ('/servicePrincipals/' + $ApiSp.Id + '/appRoleAssignedTo/' + $x.id))
            Add-Result UPDATED "removed role assignment of '$who'"
        }
        elseif (-not $allFound) { Add-Result EXTRA "'$who' is also assigned to the API; not removed, even with -Force, while a test user is missing" }
        else { Add-Result EXTRA "'$who' is also assigned to the API; run with -Force to remove it" }
    }
}

# ---------------------------------------------------------------------------------------------- user-secrets

function Write-UserSecretValues {
    param([hashtable]$Values)
    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Add-Result FAIL 'dotnet was not found on PATH, so the user-secrets were not written'
        return
    }
    foreach ($key in @($M.userSecrets)) {
        $name = ([string]$key).Split(':')[-1]
        $value = $null
        if ($Values.ContainsKey($name)) { $value = $Values[$name] }
        if ([string]::IsNullOrEmpty($value)) {
            Add-Result FAIL "user-secret '$key' not written: its value is unknown (the object is missing or could not be read)"
            continue
        }
        if (-not $script:Cmdlet.ShouldProcess("user-secrets '$($M.userSecretsId)'", "set $key")) { continue }
        $prev = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $out = @(& dotnet user-secrets set --id $M.userSecretsId $key $value 2>&1)
            $code = $LASTEXITCODE
        }
        finally { $ErrorActionPreference = $prev }
        if ($code -eq 0) { Add-Result OK "user-secret '$key' written to id '$($M.userSecretsId)'" }
        else { Add-Result FAIL "dotnet user-secrets set failed for '$key' (exit $code): $((($out | ForEach-Object { [string]$_ }) -join ' ').Trim())" }
    }
}

# ---------------------------------------------------------------------------------------------- preflight

if ($null -eq (Get-Command az -ErrorAction SilentlyContinue)) {
    Stop-Preflight "the Azure CLI (az) was not found on PATH. Install it:  winget install --exact --id Microsoft.AzureCLI  (then open a new terminal)"
}
try {
    $acct = Invoke-Az -AzArgs @('account', 'show')
}
catch {
    Stop-Preflight "not logged in to the Azure CLI (az account show failed). Sign in first:  az login --tenant <tenant id> --allow-no-subscriptions"
}
$signedInTenant = [string](Get-Prop $acct 'tenantId')
if ([string]::IsNullOrEmpty($signedInTenant)) {
    Stop-Preflight "az account show gave no tenant ID. Sign in again:  az login --tenant <tenant id> --allow-no-subscriptions"
}
if ($PSBoundParameters.ContainsKey('TenantId') -and ($TenantId -ne $signedInTenant)) {
    Stop-Preflight "you are signed in to tenant $signedInTenant but -TenantId is $TenantId. Run:  az login --tenant $TenantId --allow-no-subscriptions"
}

# ---------------------------------------------------------------------------------------------- run

$mode = 'CREATE (creates what is missing, reports the rest)'
if ($script:ReadOnly) { $mode = 'READ-ONLY (nothing in Entra is changed)' }
Write-Host "TxnWatch Entra setup, tenant $signedInTenant, mode: $mode" -ForegroundColor White
if ($WhatIfPreference -and -not $Check) { Write-Note '-WhatIf runs read-only: MISSING lines are what a real run would create.' }
if ($Force) { Write-Note '-Force is set: drifted scopes and roles are fixed and extras are removed (never on an answer it could not read).' }

$graph = $null; $apiApp = $null; $apiSp = $null; $docsApp = $null; $docsSp = $null
try {
    $graph = Invoke-Step 'Microsoft Graph' { Read-GraphView }
    $apiApp = Invoke-Step ("app registration '{0}'" -f $M.api.displayName) { Sync-ApiApp }
    $apiSp = Invoke-Step ("service principal for '{0}'" -f $M.api.displayName) {
        Sync-ServicePrincipal -App $apiApp -Label $M.api.displayName -AssignmentRequired ([bool]$M.api.appRoleAssignmentRequired)
    }
    $docsApp = Invoke-Step ("app registration '{0}'" -f $M.docs.displayName) { Sync-DocsApp -ApiApp $apiApp -Graph $graph }
    $docsSp = Invoke-Step ("service principal for '{0}'" -f $M.docs.displayName) {
        Sync-ServicePrincipal -App $docsApp -Label $M.docs.displayName -AssignmentRequired $false
    }
    [void](Invoke-Step 'admin consent' { Sync-Consent -DocsSp $docsSp -ApiSp $apiSp -Graph $graph })
    [void](Invoke-Step 'users and role assignments' { Sync-Users -ApiApp $apiApp -ApiSp $apiSp })
}
catch {
    Add-Result FAIL ($_.Exception.Message -replace "`r?`n", ' | ')
}

Write-Host ''
Write-Host "Tenant ID:        $signedInTenant"
$apiClientId = ''; if ($null -ne $apiApp) { $apiClientId = [string]$apiApp.AppId }
$docsClientId = ''; if ($null -ne $docsApp) { $docsClientId = [string]$docsApp.AppId }
Write-Host "API client ID:    $apiClientId"
Write-Host "Docs client ID:   $docsClientId"
if ($script:ReadFailed) { Write-Note 'Some of Graph''s answers could not be read (FAIL above): the run changed nothing after the first of them.' }

if ($WriteUserSecrets) {
    Write-Host ''
    Write-UserSecretValues -Values @{ TenantId = $signedInTenant; ApiClientId = $apiClientId; DocsClientId = $docsClientId }
}

$drift = @($script:Results | Where-Object { @('MISSING', 'DIFFERS', 'FAIL') -contains $_.Status }).Count
$extras = @($script:Results | Where-Object { $_.Status -eq 'EXTRA' }).Count
Write-Host ''
if ($drift -gt 0) {
    Write-Host "Result: $drift problem(s) (MISSING, DIFFERS or FAIL), $extras warning(s). Exit code 1." -ForegroundColor Red
    exit 1
}
Write-Host "Result: everything matches the manifest ($extras warning(s)). Exit code 0." -ForegroundColor Green
exit 0
