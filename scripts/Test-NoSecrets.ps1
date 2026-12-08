<#
.SYNOPSIS
Looks for this machine's real secrets and identifiers in the repo: the working tree, untracked files and the
branch's commits. Prints where it found them, never what.

.DESCRIPTION
Reads the real values into memory from three places, then searches for each one:
  - user-secrets (store txnwatch-dev): the Entra IDs and the Splunk HEC token the apps read.
  - .env (git-ignored): the local Splunk's admin password and HEC token.
  - az, if you're signed in (read-only: 'az account show' and Microsoft Graph GETs through 'az rest'): the tenant,
    the signed-in account, the txnwatch-* users' object IDs and their domain, the TxnWatch* app registrations'
    client and object IDs, and their enterprise apps' object IDs.
Every value in $Values below, plus every other key in the user-secrets store. For a GUID it also looks for the
form without dashes and for its first 8 hex digits (the way an ID gets quoted in passing, "1234abcd-...").

Where it looks:
  - tracked files as they are in the working tree, and untracked files git doesn't ignore (the next 'git add .');
  - staged changes;
  - every commit in -Range (default main..HEAD: what a push of this branch would publish), or with -AllHistory
    every commit reachable from any ref: its message and its patch.

It prints labels (where a value came from: a key name or what az said it is), file names, line numbers and commit
hashes. Never a value, never part of one, never a matching line.

POSTGRES_PASSWORD is left out on purpose. A value is either a published development default, documented as one
and used for nothing real, or a secret that never appears in the repo; never both. POSTGRES_PASSWORD is the first
kind: it's in .env.example and appsettings.Development.json on purpose, for a PostgreSQL on 127.0.0.1 that holds
generated data, and production has no password at all (managed identity, M5). Searching for it would only find
the places that document it. The Splunk values used to be both kinds at once (a "development value" in
.env.example that was also the live token): that is what BUILD_NOTES' follow-up of 2026-12-08 is about.

Exit codes: 0 nothing found, 1 something found, 2 can't run (no git, not a repository, a bad -Range).
A source it can't read (az not signed in, no .env) is reported as SKIPPED and doesn't change the exit code.

Runs on Windows PowerShell 5.1 and PowerShell 7. tests/TxnWatch.UnitTests/Scripts/TestNoSecretsScriptTests.cs runs
it against a throwaway repository, fake user-secrets, a fake .env and a fake az, all with fake values.

.PARAMETER Repo
The repository to search. Default: the folder above this script.

.PARAMETER Range
The commits to search, as git log takes them. Default: main..HEAD.

.PARAMETER AllHistory
Search every commit reachable from any ref (branches, tags, remote-tracking branches, the stash) instead of -Range.

.PARAMETER SkipAz
Don't ask az: user-secrets and .env only (offline, or faster).

.PARAMETER UserSecretsId
The user-secrets store to read. Default: txnwatch-dev (all three apps share it).

.PARAMETER EnvFile
The .env to read. Default: .env in -Repo.

.EXAMPLE
./scripts/Test-NoSecrets.ps1
Before a push: the working tree and main..HEAD.

.EXAMPLE
./scripts/Test-NoSecrets.ps1 -AllHistory
Every commit on every ref.
#>
[CmdletBinding()]
param(
    [string]$Repo,
    [string]$Range = 'main..HEAD',
    [switch]$AllHistory,
    [switch]$SkipAz,
    [string]$UserSecretsId = 'txnwatch-dev',
    [string]$EnvFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------------------------------------------------------
# The values to look for. One line each; M5's Azure IDs go here the same way.
#   user-secrets  Key: a key in the store (every other key in the store is searched too, marked "not listed").
#   .env          Key: a key in .env. Not POSTGRES_PASSWORD (see the header).
#   az            Key: 'account' (az account show), a Microsoft Graph path ('/users'), or an https:// URL for az rest
#                 (an Azure Resource Manager URL with its ?api-version=, for M5). Filter: a Graph $filter, encoded
#                 here. A list answer ({"value": [...]}) is read item by item. Pick turns one object into
#                 name = value pairs: the names are printed, the values never.
# ------------------------------------------------------------------------------------------------------------------
$Values = @(
    @{ From = 'user-secrets'; Key = 'Entra:TenantId' }
    @{ From = 'user-secrets'; Key = 'Entra:ApiClientId' }
    @{ From = 'user-secrets'; Key = 'Entra:DocsClientId' }
    @{ From = 'user-secrets'; Key = 'Splunk:Token' }
    @{ From = '.env'; Key = 'SPLUNK_HEC_TOKEN' }
    @{ From = '.env'; Key = 'SPLUNK_PASSWORD' }
    @{ From = 'az'; Key = 'account'; Pick = { param($o) @{ 'tenant ID' = $o.tenantId; 'subscription ID' = $o.id; 'signed-in account name' = $o.user.name } } }
    @{ From = 'az'; Key = '/me'; Pick = { param($o) @{ 'object ID of the signed-in user' = $o.id } } }
    @{ From = 'az'; Key = '/users'; Filter = "startswith(userPrincipalName,'txnwatch-')"; Pick = { param($o) $n = ([string]$o.userPrincipalName).Split('@'); @{ ('object ID of user ' + $n[0]) = $o.id; 'tenant domain (from the txnwatch-* sign-in names)' = $n[-1] } } }
    @{ From = 'az'; Key = '/applications'; Filter = "startswith(displayName,'TxnWatch')"; Pick = { param($o) @{ ("client ID of app '" + $o.displayName + "'") = $o.appId; ("object ID of app '" + $o.displayName + "'") = $o.id } } }
    @{ From = 'az'; Key = '/servicePrincipals'; Filter = "startswith(displayName,'TxnWatch')"; Pick = { param($o) @{ ("object ID of enterprise app '" + $o.displayName + "'") = $o.id } } }
)

if (-not $Repo) {
    # Not in the param default: Windows PowerShell 5.1 leaves $PSScriptRoot empty there.
    $Repo = Split-Path -Parent $PSScriptRoot
}
if (-not $EnvFile) {
    $EnvFile = Join-Path $Repo '.env'
}

function Write-Result([string]$Status, [string]$Label) {
    Write-Host ('{0,-8} {1}' -f $Status, $Label)
}

# ---- git, with UTF-8 output whatever the console's code page ------------------------------------------------------

function ConvertTo-ProcessArgument([string]$Value) {
    if (($Value.Length -gt 0) -and ($Value -notmatch '[\s"]')) { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Invoke-Git([string[]]$GitArgs) {
    $utf8 = New-Object System.Text.UTF8Encoding $false
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'git'
    $psi.Arguments = ((@('-C', $Repo, '-c', 'core.quotepath=off') + $GitArgs) | ForEach-Object { ConvertTo-ProcessArgument $_ }) -join ' '
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderr = $process.StandardError.ReadToEndAsync()
    $stdout = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    return [pscustomobject]@{ Code = $process.ExitCode; Out = $stdout; Err = $stderr.Result.Trim() }
}

function Stop-CantRun([string]$Message) {
    Write-Host ('CANNOT RUN: ' + $Message)
    exit 2
}

try { $probe = Invoke-Git @('rev-parse', '--is-inside-work-tree') }
catch { Stop-CantRun 'git is not on PATH.' }
if (($probe.Code -ne 0) -or ($probe.Out.Trim() -ne 'true')) { Stop-CantRun ("not a git working tree: " + $Repo) }

if ($AllHistory) {
    $logArgs = @('--all')
    $rangeText = 'every ref (-AllHistory)'
}
else {
    $logArgs = @($Range)
    $rangeText = $Range
}
$count = Invoke-Git (@('rev-list', '--count') + $logArgs)
if ($count.Code -ne 0) { Stop-CantRun ("git can't read the range '" + $rangeText + "': " + $count.Err) }

# ---- the values: read into memory, never printed ------------------------------------------------------------------

$found = New-Object System.Collections.Generic.List[object]   # Label, Value
$skipped = 0

function Add-Value([string]$Label, $Value) {
    $text = if ($null -eq $Value) { '' } else { ([string]$Value).Trim() }
    if ($text.Length -eq 0) {
        Write-Result 'SKIPPED' ($Label + ': no value')
        $script:skipped++
        return
    }
    if ($text.Length -lt 8) {
        Write-Result 'SKIPPED' ($Label + ': shorter than 8 characters, too short to search for')
        $script:skipped++
        return
    }
    $found.Add([pscustomobject]@{ Label = $Label; Value = $text })
}

# user-secrets: the file dotnet user-secrets writes (%APPDATA% on Windows, ~/.microsoft/usersecrets elsewhere).
$secretsRoot = if ($env:APPDATA) { Join-Path $env:APPDATA (Join-Path 'Microsoft' 'UserSecrets') } else { Join-Path $HOME (Join-Path '.microsoft' 'usersecrets') }
$secretsFile = Join-Path (Join-Path $secretsRoot $UserSecretsId) 'secrets.json'
$secrets = @{}
if (Test-Path -LiteralPath $secretsFile) {
    function Add-Flattened($Node, [string]$Prefix) {
        foreach ($p in $Node.PSObject.Properties) {
            $key = if ($Prefix) { $Prefix + ':' + $p.Name } else { $p.Name }
            if ($p.Value -is [System.Management.Automation.PSCustomObject]) { Add-Flattened $p.Value $key }
            else { $secrets[$key] = [string]$p.Value }
        }
    }
    try { Add-Flattened ([IO.File]::ReadAllText($secretsFile) | ConvertFrom-Json) '' }
    catch { Write-Result 'SKIPPED' ("user-secrets '" + $UserSecretsId + "': secrets.json isn't readable JSON"); $skipped++ }
}
else {
    Write-Result 'SKIPPED' ("user-secrets '" + $UserSecretsId + "': no secrets.json")
    $skipped++
}

$envValues = @{}
$haveEnv = Test-Path -LiteralPath $EnvFile
if ($haveEnv) {
    foreach ($line in [IO.File]::ReadAllLines($EnvFile)) {
        if (($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$')) { $envValues[$Matches[1]] = $Matches[2].Trim().Trim('"').Trim("'") }
    }
}

# az: the only place that starts it. On Windows az is az.cmd, a batch file, and cmd.exe would reinterpret
# & | < > ^ ( ) and quotes, so URLs go percent-encoded (Windows PowerShell's EscapeDataString leaves ( ) ' alone).
$azState = 'not asked'
function Invoke-AzJson([string[]]$AzArgs) {
    $all = @($AzArgs) + @('-o', 'json', '--only-show-errors')
    foreach ($arg in $all) {
        if ($arg -match '[&|<>^()"\r\n]') { throw 'an argument has a character cmd.exe would reinterpret' }
    }
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # Windows PowerShell turns native stderr into ErrorRecords
    try { $raw = @(& az @all 2>&1); $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $prev }
    if ($code -ne 0) { throw ('az exit code ' + $code) }
    $text = (@($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { [string]$_ }) -join "`n").Trim()
    if ($text.Length -eq 0) { return $null }
    return ($text | ConvertFrom-Json)
}

function ConvertTo-UrlPart([string]$Text) {
    return [uri]::EscapeDataString($Text).Replace('(', '%28').Replace(')', '%29').Replace("'", '%27').Replace('!', '%21').Replace('*', '%2A')
}

if ($SkipAz) {
    $azState = 'skipped'
    Write-Result 'SKIPPED' 'az (-SkipAz): object IDs, the tenant domain and the signed-in account weren''t checked'
    $skipped++
}
elseif (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    $azState = 'skipped'
    Write-Result 'SKIPPED' 'az is not installed: object IDs, the tenant domain and the signed-in account weren''t checked'
    $skipped++
}
else {
    try { $null = Invoke-AzJson @('account', 'show'); $azState = 'signed in' }
    catch {
        $azState = 'skipped'
        Write-Result 'SKIPPED' 'az is not signed in (az login): object IDs, the tenant domain and the signed-in account weren''t checked'
        $skipped++
    }
}

foreach ($v in $Values) {
    switch ($v.From) {
        'user-secrets' {
            Add-Value ('user-secrets ' + $v.Key) $(if ($secrets.ContainsKey($v.Key)) { $secrets[$v.Key] } else { $null })
        }
        '.env' {
            if (-not $haveEnv) { Write-Result 'SKIPPED' ('.env ' + $v.Key + ': no .env'); $skipped++ }
            else { Add-Value ('.env ' + $v.Key) $(if ($envValues.ContainsKey($v.Key)) { $envValues[$v.Key] } else { $null }) }
        }
        'az' {
            if ($azState -ne 'signed in') { continue }
            try {
                if ($v.Key -eq 'account') { $answer = Invoke-AzJson @('account', 'show') }
                else {
                    $url = if ($v.Key.StartsWith('https://')) { $v.Key } else { 'https://graph.microsoft.com/v1.0' + $v.Key }
                    if ($v.ContainsKey('Filter')) { $url += '?$filter=' + (ConvertTo-UrlPart $v.Filter) }
                    $answer = Invoke-AzJson @('rest', '--method', 'GET', '--url', $url)
                }
            }
            catch {
                Write-Result 'SKIPPED' ('az ' + $v.Key + ': ' + $_.Exception.Message)
                $skipped++
                continue
            }
            $items = if (($null -ne $answer) -and ($answer.PSObject.Properties['value']) -and ($answer.value -is [array])) { @($answer.value) } else { @($answer) }
            if (($null -ne $answer) -and ($answer.PSObject.Properties['@odata.nextLink'])) {
                # The next page's URL carries &$skiptoken=, which az.cmd can't take: say so rather than look complete.
                Write-Result 'SKIPPED' ('az ' + $v.Key + ': more answers than one page; only the first page was searched')
                $skipped++
            }
            foreach ($item in $items) {
                if ($null -eq $item) { continue }
                try { $pairs = & $v.Pick $item }
                catch { Write-Result 'SKIPPED' ('az ' + $v.Key + ': an answer without the expected properties'); $skipped++; continue }
                foreach ($name in @($pairs.Keys | Sort-Object)) { Add-Value ('az ' + $name) $pairs[$name] }
            }
        }
    }
}
$listed = @($Values | Where-Object { $_.From -eq 'user-secrets' } | ForEach-Object { $_.Key })
foreach ($key in @($secrets.Keys | Sort-Object)) {
    if ($listed -notcontains $key) { Add-Value ('user-secrets ' + $key + ' (not listed in Test-NoSecrets.ps1: add it)') $secrets[$key] }
}

# One target per distinct value: the same value from two sources is searched once, under both labels. A GUID is
# also searched without dashes and by its first 8 hex digits; a place is reported once, under the longest form found.
$guid = '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
$targets = New-Object System.Collections.Generic.List[object]
$byText = @{}
foreach ($f in $found) {
    $key = $f.Value.ToLowerInvariant()
    if ($byText.ContainsKey($key)) {
        if ($byText[$key].Labels -notcontains $f.Label) { $byText[$key].Labels.Add($f.Label) }
        continue
    }
    $forms = @(@{ Text = $f.Value; Suffix = '' })
    if ($f.Value -match $guid) {
        $forms += @{ Text = $f.Value.Replace('-', ''); Suffix = ' (without dashes)' }
        $forms += @{ Text = $f.Value.Substring(0, 8); Suffix = ' (its first 8 hex digits)' }
    }
    $t = [pscustomobject]@{
        Labels = (New-Object System.Collections.Generic.List[string])
        Forms  = $forms
        Places = (New-Object System.Collections.Generic.HashSet[string])
        Hits   = (New-Object System.Collections.Generic.List[string])
    }
    $t.Labels.Add($f.Label)
    $byText[$key] = $t
    $targets.Add($t)
}

function Add-Hit($Target, [string]$Place, [string]$Suffix) {
    if ($Target.Places.Add($Place)) { $Target.Hits.Add($Place + $Suffix) }
}

# ---- where to look ------------------------------------------------------------------------------------------------

function Get-Paths([string[]]$GitArgs) {
    $r = Invoke-Git $GitArgs
    if ($r.Code -ne 0) { Stop-CantRun ('git ' + ($GitArgs -join ' ') + ' failed: ' + $r.Err) }
    return @($r.Out.Split([char]0) | Where-Object { $_.Length -gt 0 })
}
$tracked = @(Get-Paths @('ls-files', '-z'))
$untracked = @(Get-Paths @('ls-files', '-z', '--others', '--exclude-standard'))

function Get-LineNumbers([string]$Text, [string]$Value) {
    $numbers = New-Object System.Collections.Generic.List[int]
    $at = $Text.IndexOf($Value, [StringComparison]::OrdinalIgnoreCase)
    while ($at -ge 0) {
        $line = $Text.Substring(0, $at).Split([char]10).Length
        if (-not $numbers.Contains($line)) { $numbers.Add($line) }
        $at = $Text.IndexOf($Value, $at + $Value.Length, [StringComparison]::OrdinalIgnoreCase)
    }
    return $numbers
}

$binary = 0
foreach ($set in @(@{ Paths = $tracked; Suffix = '' }, @{ Paths = $untracked; Suffix = ' (untracked)' })) {
    foreach ($path in $set.Paths) {
        $full = Join-Path $Repo $path
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }   # deleted in the working tree
        $bytes = [IO.File]::ReadAllBytes($full)
        if ([Array]::IndexOf($bytes, [byte]0, 0, [Math]::Min($bytes.Length, 8000)) -ge 0) { $binary++; continue }
        $text = (New-Object System.Text.UTF8Encoding $false).GetString($bytes)
        foreach ($t in $targets) {
            foreach ($form in $t.Forms) {
                if ($text.IndexOf($form.Text, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
                foreach ($n in (Get-LineNumbers $text $form.Text)) { Add-Hit $t ('{0}:{1}{2}' -f $path, $n, $set.Suffix) $form.Suffix }
            }
        }
    }
}

# Staged changes, then the commits: a patch's file comes from its 'diff --git' line, a message is "(message)".
function Search-Patches([string]$Text, [string]$Where) {
    $lines = $null
    foreach ($t in $targets) {
        foreach ($form in $t.Forms) {
            if ($Text.IndexOf($form.Text, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
            if ($null -eq $lines) { $lines = $Text.Split([char]10) }
            $commit = ''
            $file = '(message)'
            foreach ($line in $lines) {
                if ($line.StartsWith([string][char]0 + 'COMMIT ', [StringComparison]::Ordinal)) { $commit = $line.Substring(8).Trim(); $file = '(message)'; continue }
                if ($line.StartsWith('diff --git ', [StringComparison]::Ordinal)) { $file = ($line -split ' b/', 2)[-1]; continue }
                if ($line.IndexOf($form.Text, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
                $place = if ($commit) { 'commit ' + $commit + ' ' + $file } else { $Where + ' ' + $file }
                Add-Hit $t $place $form.Suffix
            }
        }
    }
}
$staged = Invoke-Git @('diff', '--cached', '--no-color', '--no-ext-diff')
if ($staged.Code -eq 0) { Search-Patches $staged.Out 'staged' }
$log = Invoke-Git (@('log', '-p', '--no-color', '--no-ext-diff', '--format=%x00COMMIT %h%n%B') + $logArgs)
if ($log.Code -ne 0) { Stop-CantRun ('git log failed: ' + $log.Err) }
Search-Patches $log.Out ''

# ---- report: labels and places only -------------------------------------------------------------------------------

Write-Host ''
Write-Host ('Looked in {0} tracked and {1} untracked files ({2} binary skipped), staged changes, and {3} commits ({4}).' -f
    $tracked.Count, $untracked.Count, $binary, $count.Out.Trim(), $rangeText)
Write-Host ''
$foundCount = 0
foreach ($t in $targets) {
    $label = $t.Labels -join ' = '
    if ($t.Hits.Count -eq 0) { Write-Result 'clean' $label; continue }
    $foundCount++
    Write-Result 'FOUND' $label
    foreach ($h in $t.Hits) { Write-Host ('         in ' + $h) }
}
Write-Host ''
$skippedText = if ($skipped -gt 0) { ('; {0} SKIPPED above' -f $skipped) } else { '' }
if ($foundCount -gt 0) {
    Write-Host ('Result: FOUND {0} of {1} values{2}.' -f $foundCount, $targets.Count, $skippedText)
    exit 1
}
Write-Host ('Result: clean, {0} values searched{1}.' -f $targets.Count, $skippedText)
exit 0
