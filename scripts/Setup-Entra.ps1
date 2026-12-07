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

Each check prints one line: OK, CREATED, UPDATED, MISSING, DIFFERS, EXTRA or FAIL.
EXTRA is a warning, except security findings (a secret or certificate on the docs app, implicit grant on,
assignment required off), which are FAIL.

Exit codes: 0 everything matches, 1 drift (MISSING, DIFFERS or FAIL), 2 preflight failed
(az missing, not signed in, wrong tenant).

Runs on Windows PowerShell 5.1 and PowerShell 7.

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
(redirect URIs, scopes, roles, permissions, grants, role assignments).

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
$script:ReadOnly = ($Check.IsPresent -or $WhatIfPreference)
$script:Results = New-Object System.Collections.ArrayList

# ---------------------------------------------------------------------------------------------- small helpers

function Get-Prop {
    # Property read that returns $null instead of throwing under strict mode (Graph omits null properties).
    param($Obj, [string]$Name)
    if ($null -eq $Obj) { return $null }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

function ConvertTo-Array {
    param($Value)
    if ($null -eq $Value) { return , @() }
    return , @($Value)
}

function Test-SameText {
    param($A, $B)
    return ([string]$A -ceq [string]$B)
}

function Test-SameList {
    param($A, $B)
    $x = (@(ConvertTo-Array $A) | ForEach-Object { [string]$_ } | Sort-Object) -join ','
    $y = (@(ConvertTo-Array $B) | ForEach-Object { [string]$_ } | Sort-Object) -join ','
    return ($x -ceq $y)
}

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
        throw ('Read-only run (-Check or -WhatIf): refusing to write: ' + $What)
    }
}

# ---------------------------------------------------------------------------------------------- az and Graph

function Invoke-Az {
    # The only place that starts az. Adds -o json --only-show-errors, checks the exit code, parses the JSON.
    param([Parameter(Mandatory)][string[]]$AzArgs)
    $all = @($AzArgs) + @('-o', 'json', '--only-show-errors')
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
        $shown = ($AzArgs | Where-Object { $_ -notlike '@*' } | Select-Object -First 6) -join ' '
        if ($errText.Length -gt 600) { $errText = $errText.Substring(0, 600) + '...' }
        throw ("az failed (exit $code): az $shown`n$errText")
    }
    if ([string]::IsNullOrWhiteSpace($outText)) { return $null }
    try {
        return ($outText | ConvertFrom-Json)
    }
    catch {
        throw ('az returned output that is not JSON: ' + $outText.Substring(0, [Math]::Min(200, $outText.Length)))
    }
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

function Get-One {
    param($Response, [string]$What)
    $items = @(ConvertTo-Array (Get-Prop $Response 'value'))
    if ($items.Count -gt 1) { throw ("ambiguous: $($items.Count) objects match $What; remove the duplicates in the portal and run again") }
    if ($items.Count -eq 0) { return $null }
    return $items[0]
}

# ---------------------------------------------------------------------------------------------- manifest

$manifestPath = Join-Path (Join-Path $PSScriptRoot 'entra') 'txnwatch-entra.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { Stop-Preflight ("manifest not found: $manifestPath") }
$M = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

if (-not $M.api.displayName.StartsWith('TxnWatch') -or -not $M.docs.displayName.StartsWith('TxnWatch')) {
    Stop-Preflight 'the manifest names an app that does not start with TxnWatch; this script refuses to touch it'
}
foreach ($u in $M.users) {
    if (-not ([string]$u.upnPrefix).StartsWith('txnwatch-')) { Stop-Preflight 'the manifest names a user that does not start with txnwatch-' }
}
if (-not $PSBoundParameters.ContainsKey('ApiPort') -or $ApiPort -eq 0) { $ApiPort = [int]$M.apiPort }
$redirectUri = 'https://localhost:' + $ApiPort + $M.docs.redirectPath

# ---------------------------------------------------------------------------------------------- API app

function New-ScopeBody {
    param([string]$Id)
    $s = $M.api.scope
    return [ordered]@{
        id                      = $Id
        isEnabled               = $true
        value                   = $s.value
        type                    = $s.type
        adminConsentDisplayName = $s.adminConsentDisplayName
        adminConsentDescription = $s.adminConsentDescription
    }
}

function New-RoleBody {
    param($Role, [string]$Id)
    return [ordered]@{
        id                 = $Id
        isEnabled          = $true
        value              = $Role.value
        displayName        = $Role.displayName
        description        = $Role.description
        allowedMemberTypes = @($Role.allowedMemberTypes)
    }
}

function Copy-AppItem {
    # Keeps only the properties Graph accepts back, from an existing scope or role.
    param($Item, [string]$Kind, [bool]$Enabled)
    $names = @('id', 'value', 'displayName', 'description', 'allowedMemberTypes')
    if ($Kind -eq 'scope') { $names = @('id', 'value', 'type', 'adminConsentDisplayName', 'adminConsentDescription', 'userConsentDisplayName', 'userConsentDescription') }
    $copy = [ordered]@{}
    foreach ($n in $names) {
        $v = Get-Prop $Item $n
        if ($null -ne $v) { $copy[$n] = $v }
    }
    $copy['isEnabled'] = $Enabled
    return $copy
}

function Sync-ApiCollection {
    # Scopes and roles: add what is missing; report differences and extras; fix or remove them only with -Force.
    param($App, [ValidateSet('scope', 'role')][string]$Kind)
    $isScope = ($Kind -eq 'scope')
    if ($isScope) {
        $existing = @(ConvertTo-Array (Get-Prop (Get-Prop $App 'api') 'oauth2PermissionScopes'))
        $wanted = @($M.api.scope)
        $compare = @('isEnabled', 'type', 'adminConsentDisplayName', 'adminConsentDescription')
    }
    else {
        $existing = @(ConvertTo-Array (Get-Prop $App 'appRoles'))
        $wanted = @($M.api.appRoles)
        $compare = @('isEnabled', 'displayName', 'description', 'allowedMemberTypes')
    }
    $final = New-Object System.Collections.ArrayList     # the list after the change
    $phase1 = New-Object System.Collections.ArrayList    # same list, with items to change or remove disabled first
    $changed = $false
    $needDisable = $false
    $known = @{}

    foreach ($w in $wanted) {
        $known[[string]$w.value] = $true
        $cur = $existing | Where-Object { (Get-Prop $_ 'value') -ceq $w.value } | Select-Object -First 1
        if ($null -eq $cur) {
            if ($script:ReadOnly) {
                Add-Result MISSING "$Kind '$($w.value)' is not defined on the API app"
            }
            else {
                $id = [guid]::NewGuid().ToString()
                if ($isScope) { $body = New-ScopeBody -Id $id } else { $body = New-RoleBody -Role $w -Id $id }
                [void]$final.Add($body); [void]$phase1.Add($body); $changed = $true
                Add-Result CREATED "$Kind '$($w.value)'"
            }
            continue
        }
        if ($isScope) { $want = New-ScopeBody -Id (Get-Prop $cur 'id') } else { $want = New-RoleBody -Role $w -Id (Get-Prop $cur 'id') }
        $diff = @()
        foreach ($k in $compare) {
            if ($k -eq 'allowedMemberTypes') {
                if (-not (Test-SameList (Get-Prop $cur $k) $want[$k])) { $diff += $k }
            }
            elseif (-not (Test-SameText (Get-Prop $cur $k) $want[$k])) { $diff += $k }
        }
        if ($diff.Count -eq 0) {
            [void]$final.Add($want); [void]$phase1.Add($want)
            Add-Result OK "$Kind '$($w.value)' matches"
        }
        elseif ($Force -and -not $script:ReadOnly) {
            [void]$final.Add($want)
            $off = Copy-AppItem -Item $want -Kind $Kind -Enabled $false
            [void]$phase1.Add($off)
            $changed = $true; $needDisable = $true
            Add-Result UPDATED "$Kind '$($w.value)': fixing $($diff -join ', ') (disabled, saved, then changed)"
        }
        else {
            $keep = Copy-AppItem -Item $cur -Kind $Kind -Enabled ([bool](Get-Prop $cur 'isEnabled'))
            [void]$final.Add($keep); [void]$phase1.Add($keep)
            Add-Result DIFFERS "$Kind '$($w.value)' differs in $($diff -join ', '); run with -Force to fix it"
        }
    }

    foreach ($e in $existing) {
        $v = [string](Get-Prop $e 'value')
        if ($known.ContainsKey($v)) { continue }
        if ($Force -and -not $script:ReadOnly) {
            [void]$phase1.Add((Copy-AppItem -Item $e -Kind $Kind -Enabled $false))
            $changed = $true; $needDisable = $true
            Add-Result UPDATED "$Kind '$v' is not in the manifest: removing it (disabled, saved, then removed)"
        }
        else {
            $keep = Copy-AppItem -Item $e -Kind $Kind -Enabled ([bool](Get-Prop $e 'isEnabled'))
            [void]$final.Add($keep); [void]$phase1.Add($keep)
            Add-Result EXTRA "$Kind '$v' is not in the manifest; run with -Force to remove it"
        }
    }

    if ($changed) {
        $path = '/applications/' + $App.id
        if ($needDisable) {
            if ($isScope) { $b1 = @{ api = @{ oauth2PermissionScopes = @($phase1) } } } else { $b1 = @{ appRoles = @($phase1) } }
            [void](Invoke-Graph -Method PATCH -Path $path -Body $b1)
        }
        if ($isScope) { $b2 = @{ api = @{ oauth2PermissionScopes = @($final) } } } else { $b2 = @{ appRoles = @($final) } }
        [void](Invoke-Graph -Method PATCH -Path $path -Body $b2)
    }
}

function Find-App {
    param([string]$DisplayName)
    $r = Invoke-Graph -Method GET -Path (Get-FilterQuery '/applications' 'displayName' $DisplayName)
    return (Get-One $r "app registration '$DisplayName'")
}

function Sync-ApiApp {
    $a = $M.api
    $app = Find-App $a.displayName
    if ($null -eq $app) {
        if ($script:ReadOnly) {
            Add-Result MISSING "app registration '$($a.displayName)' (guide steps 2 to 6)"
            return $null
        }
        $roles = @()
        foreach ($r in $a.appRoles) { $roles += , (New-RoleBody -Role $r -Id ([guid]::NewGuid().ToString())) }
        $body = [ordered]@{
            displayName    = $a.displayName
            signInAudience = $a.signInAudience
            api            = [ordered]@{
                requestedAccessTokenVersion = [int]$a.requestedAccessTokenVersion
                oauth2PermissionScopes      = @((New-ScopeBody -Id ([guid]::NewGuid().ToString())))
            }
            appRoles       = $roles
        }
        $created = Invoke-Graph -Method POST -Path '/applications' -Body $body
        $uri = $a.identifierUri.Replace('{appId}', $created.appId)
        Invoke-WithRetry { [void](Invoke-Graph -Method PATCH -Path ('/applications/' + $created.id) -Body @{ identifierUris = @($uri) }) }
        Add-Result CREATED "app registration '$($a.displayName)'"
        $app = Invoke-WithRetry { Invoke-Graph -Method GET -Path ('/applications/' + $created.id) }
    }
    else {
        Add-Result OK "app registration '$($a.displayName)' found"
    }
    $path = '/applications/' + $app.id
    $dirty = $false

    if (Test-SameText (Get-Prop $app 'signInAudience') $a.signInAudience) { Add-Result OK "sign-in audience is $($a.signInAudience)" }
    else { Add-Result DIFFERS "sign-in audience is '$(Get-Prop $app 'signInAudience')', expected $($a.signInAudience); change it in the portal (Authentication, Supported account types)" }

    $wantUri = $a.identifierUri.Replace('{appId}', $app.appId)
    $uris = @(ConvertTo-Array (Get-Prop $app 'identifierUris'))
    if ($uris -contains $wantUri) { Add-Result OK "identifier URI $wantUri" }
    elseif ($script:ReadOnly) { Add-Result MISSING "identifier URI $wantUri" }
    else {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ identifierUris = @($uris + $wantUri) })
        Add-Result UPDATED "identifier URI $wantUri"; $dirty = $true
    }
    foreach ($x in $uris) {
        if ($x -cne $wantUri) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ identifierUris = @($wantUri) })
                Add-Result UPDATED "removed extra identifier URI $x"; $dirty = $true
            }
            else { Add-Result EXTRA "identifier URI $x is not in the manifest; run with -Force to remove it" }
        }
    }

    $ver = Get-Prop (Get-Prop $app 'api') 'requestedAccessTokenVersion'
    if ($null -eq $ver) { $ver = 1 }
    if ([int]$ver -eq [int]$a.requestedAccessTokenVersion) { Add-Result OK "access token version is $ver" }
    elseif ($script:ReadOnly) { Add-Result DIFFERS "access token version is $ver, expected $($a.requestedAccessTokenVersion) (guide step 5)" }
    else {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ api = @{ requestedAccessTokenVersion = [int]$a.requestedAccessTokenVersion } })
        Add-Result UPDATED "access token version set to $($a.requestedAccessTokenVersion)"; $dirty = $true
    }

    Sync-ApiCollection -App $app -Kind 'scope'
    Sync-ApiCollection -App $app -Kind 'role'

    $rra = @(ConvertTo-Array (Get-Prop $app 'requiredResourceAccess'))
    if ($rra.Count -eq 0) { Add-Result OK 'no API permissions requested (the API calls nothing)' }
    elseif ($Force -and -not $script:ReadOnly) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ requiredResourceAccess = @() })
        Add-Result UPDATED 'removed the API permissions from the API app'; $dirty = $true
    }
    else { Add-Result EXTRA 'the API app requests API permissions (for example the default Graph User.Read); run with -Force to remove them (guide step 6)' }

    $uriCount = 0
    foreach ($section in @('web', 'spa', 'publicClient')) {
        $uriCount += @(ConvertTo-Array (Get-Prop (Get-Prop $app $section) 'redirectUris')).Count
    }
    if ($uriCount -eq 0) { Add-Result OK 'API app has no redirect URIs' }
    elseif ($Force -and -not $script:ReadOnly) {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ web = @{ redirectUris = @() }; spa = @{ redirectUris = @() }; publicClient = @{ redirectUris = @() } })
        Add-Result UPDATED 'removed the redirect URIs from the API app'; $dirty = $true
    }
    else { Add-Result EXTRA "the API app has $uriCount redirect URI(s); it needs none; run with -Force to remove them" }

    $credCount = @(ConvertTo-Array (Get-Prop $app 'passwordCredentials')).Count + @(ConvertTo-Array (Get-Prop $app 'keyCredentials')).Count
    if ($credCount -eq 0) { Add-Result OK 'API app has no secrets or certificates' }
    else { Add-Result EXTRA "the API app has $credCount secret or certificate credential(s); it needs none, remove them in the portal" }

    if ($dirty) { $app = Invoke-Graph -Method GET -Path $path }
    elseif (-not $script:ReadOnly) { $app = Invoke-Graph -Method GET -Path $path }
    return $app
}

# ---------------------------------------------------------------------------------------------- service principals

function Find-ServicePrincipal {
    param([string]$AppId)
    $r = Invoke-Graph -Method GET -Path (Get-FilterQuery '/servicePrincipals' 'appId' $AppId)
    return (Get-One $r "service principal for app $AppId")
}

function Sync-ServicePrincipal {
    param($App, [string]$Label, [bool]$AssignmentRequired)
    if ($null -eq $App) {
        Add-Result MISSING "service principal (enterprise application) for $Label (its app registration is missing)"
        return $null
    }
    $sp = Find-ServicePrincipal -AppId $App.appId
    if ($null -eq $sp) {
        if ($script:ReadOnly) {
            Add-Result MISSING "service principal (enterprise application) for '$Label'"
            return $null
        }
        $body = @{ appId = $App.appId }
        if ($AssignmentRequired) { $body['appRoleAssignmentRequired'] = $true }
        $sp = Invoke-WithRetry { Invoke-Graph -Method POST -Path '/servicePrincipals' -Body $body }
        Add-Result CREATED "service principal (enterprise application) for '$Label'"
    }
    else {
        Add-Result OK "service principal (enterprise application) for '$Label' found"
    }
    if ($AssignmentRequired) {
        $req = Get-Prop $sp 'appRoleAssignmentRequired'
        if ($req -eq $true) { Add-Result OK "'$Label': assignment required is on" }
        elseif ($script:ReadOnly) { Add-Result FAIL "'$Label': assignment required is OFF: any user of the tenant could get a token (guide step 7)" }
        else {
            [void](Invoke-Graph -Method PATCH -Path ('/servicePrincipals/' + $sp.id) -Body @{ appRoleAssignmentRequired = $true })
            Add-Result UPDATED "'$Label': assignment required switched on"
        }
    }
    return $sp
}

# ---------------------------------------------------------------------------------------------- docs app

function Get-RraKeys {
    # Flattens requiredResourceAccess into 'resourceAppId|permissionId|type' strings.
    param($Rra)
    $keys = @()
    foreach ($r in @(ConvertTo-Array $Rra)) {
        foreach ($ra in @(ConvertTo-Array (Get-Prop $r 'resourceAccess'))) {
            $keys += ([string](Get-Prop $r 'resourceAppId') + '|' + [string](Get-Prop $ra 'id') + '|' + [string](Get-Prop $ra 'type'))
        }
    }
    return , @($keys)
}

function ConvertTo-Rra {
    param([string[]]$Keys)
    $byRes = [ordered]@{}
    foreach ($k in $Keys) {
        $p = $k.Split('|')
        if (-not $byRes.Contains($p[0])) { $byRes[$p[0]] = New-Object System.Collections.ArrayList }
        [void]$byRes[$p[0]].Add([ordered]@{ id = $p[1]; type = $p[2] })
    }
    $out = @()
    foreach ($res in $byRes.Keys) { $out += , ([ordered]@{ resourceAppId = $res; resourceAccess = @($byRes[$res]) }) }
    return , @($out)
}

function Sync-DocsApp {
    param($ApiApp, $GraphSp)
    $d = $M.docs
    $label = $d.displayName
    $scopeValue = $M.api.scope.value

    # The permissions the docs app must request: the API's scope plus Graph openid and profile, found by value.
    $wantKeys = @()
    $apiScopeId = $null
    if ($null -ne $ApiApp) {
        $sc = @(ConvertTo-Array (Get-Prop (Get-Prop $ApiApp 'api') 'oauth2PermissionScopes')) |
            Where-Object { (Get-Prop $_ 'value') -ceq $scopeValue } | Select-Object -First 1
        if ($null -ne $sc) { $apiScopeId = $sc.id; $wantKeys += ($ApiApp.appId + '|' + $apiScopeId + '|Scope') }
    }
    foreach ($perm in $d.graphDelegatedPermissions) {
        $gs = @(ConvertTo-Array (Get-Prop $GraphSp 'oauth2PermissionScopes')) |
            Where-Object { (Get-Prop $_ 'value') -ceq $perm } | Select-Object -First 1
        if ($null -eq $gs) { throw "Microsoft Graph has no delegated permission '$perm'" }
        $wantKeys += ($script:GraphAppId + '|' + $gs.id + '|Scope')
    }

    $app = Find-App $label
    if ($null -eq $app) {
        if ($script:ReadOnly) {
            Add-Result MISSING "app registration '$label' (guide steps 8 and 9)"
            return $null
        }
        if ($null -eq $apiScopeId) { throw "cannot create '$label': the API app's scope '$scopeValue' does not exist" }
        $body = [ordered]@{
            displayName            = $label
            signInAudience         = $d.signInAudience
            spa                    = [ordered]@{ redirectUris = @($redirectUri) }
            requiredResourceAccess = (ConvertTo-Rra -Keys $wantKeys)
        }
        $created = Invoke-Graph -Method POST -Path '/applications' -Body $body
        Add-Result CREATED "app registration '$label' (SPA redirect URI $redirectUri)"
        $app = Invoke-WithRetry { Invoke-Graph -Method GET -Path ('/applications/' + $created.id) }
    }
    else {
        Add-Result OK "app registration '$label' found"
    }
    $path = '/applications/' + $app.id

    if (Test-SameText (Get-Prop $app 'signInAudience') $d.signInAudience) { Add-Result OK "sign-in audience is $($d.signInAudience)" }
    else { Add-Result DIFFERS "'$label': sign-in audience is '$(Get-Prop $app 'signInAudience')', expected $($d.signInAudience); change it in the portal" }

    # SPA redirect URI
    $spa = @(ConvertTo-Array (Get-Prop (Get-Prop $app 'spa') 'redirectUris'))
    if ($spa -contains $redirectUri) { Add-Result OK "SPA redirect URI $redirectUri" }
    elseif ($script:ReadOnly) { Add-Result MISSING "SPA redirect URI $redirectUri (guide step 8)" }
    else {
        [void](Invoke-Graph -Method PATCH -Path $path -Body @{ spa = @{ redirectUris = @($spa + $redirectUri) } })
        Add-Result UPDATED "SPA redirect URI $redirectUri added"
    }
    foreach ($x in $spa) {
        if ($x -cne $redirectUri) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ spa = @{ redirectUris = @($redirectUri) } })
                Add-Result UPDATED "removed extra SPA redirect URI $x"
            }
            else { Add-Result EXTRA "extra SPA redirect URI $x; run with -Force to remove it" }
        }
    }
    foreach ($section in @('web', 'publicClient')) {
        $other = @(ConvertTo-Array (Get-Prop (Get-Prop $app $section) 'redirectUris'))
        if ($other.Count -gt 0) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ $section = @{ redirectUris = @() } })
                Add-Result UPDATED "removed $($other.Count) redirect URI(s) from the '$section' platform (the docs page must use the SPA platform)"
            }
            else { Add-Result EXTRA "$($other.Count) redirect URI(s) on the '$section' platform; the docs page must use the SPA platform; run with -Force to remove them" }
        }
    }

    # Security findings
    $ig = Get-Prop (Get-Prop $app 'web') 'implicitGrantSettings'
    if (($true -eq (Get-Prop $ig 'enableAccessTokenIssuance')) -or ($true -eq (Get-Prop $ig 'enableIdTokenIssuance'))) {
        if ($Force -and -not $script:ReadOnly) {
            [void](Invoke-Graph -Method PATCH -Path $path -Body @{ web = @{ implicitGrantSettings = @{ enableAccessTokenIssuance = $false; enableIdTokenIssuance = $false } } })
            Add-Result UPDATED "'$label': implicit grant switched off"
        }
        else { Add-Result FAIL "'$label': implicit grant is ON (access or ID token issuance); the docs page uses code + PKCE; run with -Force (guide step 8)" }
    }
    else { Add-Result OK "'$label': implicit grant is off" }
    $pw = @(ConvertTo-Array (Get-Prop $app 'passwordCredentials')).Count
    $kc = @(ConvertTo-Array (Get-Prop $app 'keyCredentials')).Count
    if (($pw + $kc) -gt 0) { Add-Result FAIL "'$label' has $pw secret(s) and $kc certificate(s): a browser app cannot keep one; remove them in the portal (guide step 8, Certificates and secrets)" }
    else { Add-Result OK "'$label' has no secrets or certificates" }

    # Requested permissions
    $haveKeys = @(Get-RraKeys (Get-Prop $app 'requiredResourceAccess'))
    $missing = @($wantKeys | Where-Object { $haveKeys -notcontains $_ })
    $extra = @($haveKeys | Where-Object { $wantKeys -notcontains $_ })
    if (($missing.Count -eq 0) -and ($extra.Count -eq 0)) { Add-Result OK "'$label' requests exactly: $scopeValue, $($d.graphDelegatedPermissions -join ', ')" }
    else {
        if ($missing.Count -gt 0) {
            if ($script:ReadOnly) { Add-Result MISSING "'$label' does not request $($missing.Count) required permission(s) (guide step 9)" }
            else {
                if ($Force) { $target = $wantKeys } else { $target = @($haveKeys + $missing) }
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ requiredResourceAccess = (ConvertTo-Rra -Keys $target) })
                Add-Result UPDATED "'$label': added $($missing.Count) required permission(s)"
                $haveKeys = @($target)
                $extra = @($haveKeys | Where-Object { $wantKeys -notcontains $_ })
            }
        }
        if ($extra.Count -gt 0) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method PATCH -Path $path -Body @{ requiredResourceAccess = (ConvertTo-Rra -Keys $wantKeys) })
                Add-Result UPDATED "'$label': removed $($extra.Count) extra permission(s)"
            }
            else { Add-Result EXTRA "'$label' requests $($extra.Count) extra permission(s) (for example the default Graph User.Read); run with -Force to remove them (guide step 9)" }
        }
    }
    if (-not $script:ReadOnly) { $app = Invoke-Graph -Method GET -Path $path }
    return $app
}

# ---------------------------------------------------------------------------------------------- admin consent

function Get-ScopeSet {
    param($Text)
    return , @(([string]$Text) -split '\s+' | Where-Object { $_ -ne '' })
}

function Sync-Consent {
    param($DocsSp, $ApiSp, $GraphSp)
    $wants = @(
        @{ Name = $M.api.displayName; Sp = $ApiSp; Scopes = @($M.api.scope.value) },
        @{ Name = 'Microsoft Graph'; Sp = $GraphSp; Scopes = @($M.docs.graphDelegatedPermissions) }
    )
    if ($null -eq $DocsSp) {
        foreach ($w in $wants) { Add-Result MISSING "admin consent for $($w.Scopes -join ' ') on $($w.Name) (the docs service principal is missing)" }
        return
    }
    $r = Invoke-Graph -Method GET -Path (Get-FilterQuery '/oauth2PermissionGrants' 'clientId' $DocsSp.id)
    $grants = @(ConvertTo-Array (Get-Prop $r 'value'))
    foreach ($w in $wants) {
        if ($null -eq $w.Sp) {
            Add-Result MISSING "admin consent for $($w.Scopes -join ' ') on $($w.Name) (its service principal is missing)"
            continue
        }
        $g = $grants | Where-Object { ((Get-Prop $_ 'resourceId') -eq $w.Sp.id) -and ((Get-Prop $_ 'consentType') -eq 'AllPrincipals') } | Select-Object -First 1
        $text = $w.Scopes -join ' '
        if ($null -eq $g) {
            if ($script:ReadOnly) { Add-Result MISSING "admin consent for '$text' on $($w.Name) (guide step 9, Grant admin consent)" }
            else {
                $body = [ordered]@{ clientId = $DocsSp.id; consentType = 'AllPrincipals'; resourceId = $w.Sp.id; scope = $text }
                [void](Invoke-WithRetry { Invoke-Graph -Method POST -Path '/oauth2PermissionGrants' -Body $body })
                Add-Result CREATED "admin consent for '$text' on $($w.Name)"
            }
            continue
        }
        $have = @(Get-ScopeSet (Get-Prop $g 'scope'))
        $lack = @($w.Scopes | Where-Object { $have -notcontains $_ })
        $more = @($have | Where-Object { $w.Scopes -notcontains $_ })
        if (($lack.Count -eq 0) -and ($more.Count -eq 0)) { Add-Result OK "admin consent for '$text' on $($w.Name)"; continue }
        if ($lack.Count -gt 0) {
            if ($script:ReadOnly) { Add-Result MISSING "admin consent on $($w.Name) lacks: $($lack -join ' ')" }
            else {
                if ($Force) { $new = $text } else { $new = (@($have + $lack) -join ' ') }
                [void](Invoke-Graph -Method PATCH -Path ('/oauth2PermissionGrants/' + $g.id) -Body @{ scope = $new })
                Add-Result UPDATED "admin consent on $($w.Name) now includes: $($lack -join ' ')"
                $have = @(Get-ScopeSet $new)
                $more = @($have | Where-Object { $w.Scopes -notcontains $_ })
            }
        }
        if ($more.Count -gt 0) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method PATCH -Path ('/oauth2PermissionGrants/' + $g.id) -Body @{ scope = $text })
                Add-Result UPDATED "admin consent on $($w.Name): removed extra '$($more -join ' ')'"
            }
            else { Add-Result EXTRA "admin consent on $($w.Name) also grants: $($more -join ' '); run with -Force to remove it" }
        }
    }
}

# ---------------------------------------------------------------------------------------------- users and role assignments

function Get-InitialDomain {
    $r = Invoke-Graph -Method GET -Path '/organization'
    $org = @(ConvertTo-Array (Get-Prop $r 'value')) | Select-Object -First 1
    foreach ($dom in @(ConvertTo-Array (Get-Prop $org 'verifiedDomains'))) {
        if ($true -eq (Get-Prop $dom 'isInitial')) { return [string](Get-Prop $dom 'name') }
    }
    throw 'could not find the tenant initial domain through Graph /organization; pass -ReaderUpn and -ReviewerUpn'
}

function Sync-Users {
    param($ApiApp, $ApiSp)
    $domain = $null
    $ourIds = @()   # object ids of the manifest's users that exist: anyone else assigned to the API is an extra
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

        $r = Invoke-Graph -Method GET -Path (Get-FilterQuery '/users' 'userPrincipalName' $upn)
        $user = Get-One $r "user '$upn'"
        if ($null -eq $user) {
            Add-Result MISSING "user '$upn' not found: create it in the portal (guide step 1); its role assignment is skipped"
            continue
        }
        Add-Result OK "user '$upn' exists"
        $ourIds += [string]$user.id
        if ($null -eq $ApiSp -or $null -eq $ApiApp) {
            Write-Note "role assignment for '$upn' skipped: the API service principal is missing"
            continue
        }
        $role = @(ConvertTo-Array (Get-Prop $ApiApp 'appRoles')) | Where-Object { (Get-Prop $_ 'value') -ceq $u.role } | Select-Object -First 1
        if ($null -eq $role) {
            Write-Note "role assignment for '$upn' skipped: role '$($u.role)' is not defined"
            continue
        }
        $ar = Invoke-Graph -Method GET -Path ('/servicePrincipals/' + $ApiSp.id + '/appRoleAssignedTo')
        $mine = @(@(ConvertTo-Array (Get-Prop $ar 'value')) | Where-Object { (Get-Prop $_ 'principalId') -eq $user.id })
        $right = @($mine | Where-Object { (Get-Prop $_ 'appRoleId') -eq $role.id })
        $wrong = @($mine | Where-Object { (Get-Prop $_ 'appRoleId') -ne $role.id })
        if ($right.Count -gt 0) { Add-Result OK "'$upn' has role '$($u.role)'" }
        elseif ($script:ReadOnly) { Add-Result MISSING "'$upn' is not assigned role '$($u.role)' (guide step 7)" }
        else {
            $body = [ordered]@{ principalId = $user.id; resourceId = $ApiSp.id; appRoleId = $role.id }
            [void](Invoke-WithRetry { Invoke-Graph -Method POST -Path ('/servicePrincipals/' + $ApiSp.id + '/appRoleAssignedTo') -Body $body })
            Add-Result CREATED "'$upn' assigned role '$($u.role)'"
        }
        foreach ($x in $wrong) {
            if ($Force -and -not $script:ReadOnly) {
                [void](Invoke-Graph -Method DELETE -Path ('/servicePrincipals/' + $ApiSp.id + '/appRoleAssignedTo/' + $x.id))
                Add-Result UPDATED "removed a different role assignment from '$upn'"
            }
            else { Add-Result EXTRA "'$upn' also has a different role assignment; run with -Force to remove it" }
        }
    }
    # Anyone else assigned to the API: reported, never changed without -Force. Matched by object id, never by display
    # name: a test user may be displayed as anything, and -Force must not remove its own assignment.
    if ($null -ne $ApiSp) {
        $ar = Invoke-Graph -Method GET -Path ('/servicePrincipals/' + $ApiSp.id + '/appRoleAssignedTo')
        foreach ($x in @(ConvertTo-Array (Get-Prop $ar 'value'))) {
            $who = [string](Get-Prop $x 'principalDisplayName')
            $isOurs = ($ourIds -contains [string](Get-Prop $x 'principalId'))
            if (-not $isOurs) {
                if ($Force -and -not $script:ReadOnly) {
                    [void](Invoke-Graph -Method DELETE -Path ('/servicePrincipals/' + $ApiSp.id + '/appRoleAssignedTo/' + $x.id))
                    Add-Result UPDATED "removed role assignment of '$who'"
                }
                else { Add-Result EXTRA "'$who' is also assigned to the API; run with -Force to remove it" }
            }
        }
    }
}

# ---------------------------------------------------------------------------------------------- user-secrets

function Write-UserSecretValues {
    param([hashtable]$Values)
    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Add-Result FAIL 'dotnet was not found on PATH, so the user-secrets were not written'
        return
    }
    foreach ($key in $M.userSecrets) {
        $name = ([string]$key).Split(':')[-1]
        $value = $null
        if ($Values.ContainsKey($name)) { $value = $Values[$name] }
        if ([string]::IsNullOrEmpty($value)) {
            Add-Result FAIL "user-secret '$key' not written: its value is unknown (the object is missing)"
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
if ($Force) { Write-Note '-Force is set: drifted scopes and roles are fixed and extras are removed.' }

$apiApp = $null; $apiSp = $null; $docsApp = $null; $docsSp = $null
try {
    $gr = Invoke-Graph -Method GET -Path (Get-FilterQuery '/servicePrincipals' 'appId' $script:GraphAppId)
    $graphSp = Get-One $gr 'the Microsoft Graph service principal'
    if ($null -eq $graphSp) { throw 'the Microsoft Graph service principal was not found in this tenant' }

    $apiApp = Sync-ApiApp
    $apiSp = Sync-ServicePrincipal -App $apiApp -Label $M.api.displayName -AssignmentRequired $M.api.appRoleAssignmentRequired
    $docsApp = Sync-DocsApp -ApiApp $apiApp -GraphSp $graphSp
    $docsSp = Sync-ServicePrincipal -App $docsApp -Label $M.docs.displayName -AssignmentRequired $false
    Sync-Consent -DocsSp $docsSp -ApiSp $apiSp -GraphSp $graphSp
    Sync-Users -ApiApp $apiApp -ApiSp $apiSp
}
catch {
    Add-Result FAIL ($_.Exception.Message -replace "`r?`n", ' | ')
}

Write-Host ''
Write-Host "Tenant ID:        $signedInTenant"
if ($null -ne $apiApp) { $apiClientId = [string]$apiApp.appId } else { $apiClientId = '' }
if ($null -ne $docsApp) { $docsClientId = [string]$docsApp.appId } else { $docsClientId = '' }
Write-Host "API client ID:    $apiClientId"
Write-Host "Docs client ID:   $docsClientId"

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
