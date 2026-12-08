<#
Runs scripts/Setup-Entra.ps1 against a fake az, for SetupEntraScriptTests. Nothing leaves the machine:
  - az is a function here. Graph's answers come from -Answers (written by the test from recorded objects with fake
    IDs); a GET it has no answer for is a 404, or an empty list for a $filter query.
  - Writes (POST, PATCH, DELETE) are recorded with their exact JSON body and not applied.
  - Belt and braces, in case the function were ever not the az the script finds: the real Azure CLI is taken off PATH
    and pointed at an empty config folder, so it would find no login.
Writes one JSON report to -Report: the exit code, every line the script printed, and every write.
#>
param(
    [Parameter(Mandatory)][string]$Script,
    [Parameter(Mandatory)][string]$Answers,
    [Parameter(Mandatory)][string]$Report,
    [ValidateSet('Check', 'Create', 'Force')][string]$Mode = 'Check'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$env:PATH = [string]::Join([IO.Path]::PathSeparator, @($env:PATH -split [regex]::Escape([string][IO.Path]::PathSeparator) |
            Where-Object { ($_ -ne '') -and -not (Test-Path -LiteralPath (Join-Path $_ 'az.cmd')) -and -not (Test-Path -LiteralPath (Join-Path $_ 'az')) }))
$env:AZURE_CONFIG_DIR = Join-Path ([IO.Path]::GetTempPath()) ('txnwatch-fake-az-' + [guid]::NewGuid().ToString('N'))

$global:FakeAz = Get-Content -LiteralPath $Answers -Raw -Encoding UTF8 | ConvertFrom-Json
$global:FakeAzWrites = New-Object System.Collections.ArrayList

function global:az {
    $global:LASTEXITCODE = 0
    $a = @($args | ForEach-Object { [string]$_ })
    if (($a.Count -ge 2) -and ($a[0] -eq 'account') -and ($a[1] -eq 'show')) {
        if ($null -eq $global:FakeAz.account) {
            $global:LASTEXITCODE = 1
            Write-Error "Please run 'az login' to setup account."
            return
        }
        return [string]$global:FakeAz.account
    }
    if ($a[0] -ne 'rest') {
        $global:LASTEXITCODE = 2
        Write-Error ('fake az: unexpected command: ' + ($a -join ' '))
        return
    }
    $method = $a[[array]::IndexOf($a, '--method') + 1]
    $url = $a[[array]::IndexOf($a, '--url') + 1]
    $prefix = 'https://graph.microsoft.com/v1.0'
    if (-not $url.StartsWith($prefix, [StringComparison]::Ordinal)) {
        $global:LASTEXITCODE = 2
        Write-Error ('fake az: unexpected URL: ' + $url)
        return
    }
    $path = [uri]::UnescapeDataString($url.Substring($prefix.Length))
    if ($method -eq 'GET') {
        $answer = $global:FakeAz.get.PSObject.Properties[$path]
        if ($null -ne $answer) { return [string]$answer.Value }
        if ($path.Contains('?$filter=')) { return '{"value":[]}' }
        $global:LASTEXITCODE = 1
        Write-Error ("ERROR: Not Found({{""error"":{{""code"":""Request_ResourceNotFound"",""message"":""{0}""}}}})" -f $path)
        return
    }
    $body = $null
    $i = [array]::IndexOf($a, '--body')
    if ($i -ge 0) { $body = [IO.File]::ReadAllText($a[$i + 1].Substring(1)) }
    [void]$global:FakeAzWrites.Add([ordered]@{ method = $method; path = $path; body = $body })
    if ($method -eq 'POST') { return $body }
}

if ((Get-Command az).CommandType -ne 'Function') { throw 'the fake az is not the az the script would run' }

$params = @{}
if ($Mode -eq 'Check') { $params['Check'] = $true }
if ($Mode -eq 'Force') { $params['Force'] = $true }

$threw = $null
$exitCode = -1
$lines = @()
try {
    $output = @(& $Script @params *>&1)
    $exitCode = $LASTEXITCODE
    $lines = @($output | ForEach-Object { [string]$_ })
}
catch {
    $threw = $_.Exception.Message
}

$result = [ordered]@{
    exitCode = $exitCode
    threw    = $threw
    lines    = [object[]]$lines
    writes   = $global:FakeAzWrites.ToArray()
}
[IO.File]::WriteAllText($Report, (ConvertTo-Json -InputObject $result -Depth 6), (New-Object System.Text.UTF8Encoding $false))
