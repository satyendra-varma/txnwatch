<#
Runs scripts/Setup-Entra.ps1 against a fake az, for SetupEntraScriptTests. Nothing leaves the machine:
  - az is the function in ../Scripts/FakeAz.ps1. Graph's answers come from -Answers (written by the test from
    recorded objects with fake IDs); a GET it has no answer for is a 404, or an empty list for a $filter query.
  - Writes (POST, PATCH, DELETE) are recorded with their exact JSON body and not applied.
  - The real Azure CLI is taken off PATH and pointed at an empty config folder, so it would find no login.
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

. (Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'Scripts') 'FakeAz.ps1') -Answers $Answers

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
