<#
Runs scripts/Test-NoSecrets.ps1 for TestNoSecretsScriptTests, against the fake az in FakeAz.ps1 (-Answers) and the
throwaway repository -Repo. The test points APPDATA at a folder with fake user-secrets; the fake .env is in -Repo.
Writes one JSON report to -Report: the exit code and every line the script printed.
#>
param(
    [Parameter(Mandatory)][string]$Script,
    [Parameter(Mandatory)][string]$Answers,
    [Parameter(Mandatory)][string]$Report,
    [Parameter(Mandatory)][string]$Repo,
    [string]$Range,
    [switch]$AllHistory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'FakeAz.ps1') -Answers $Answers

$params = @{ Repo = $Repo }
if ($Range) { $params['Range'] = $Range }
if ($AllHistory) { $params['AllHistory'] = $true }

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
}
[IO.File]::WriteAllText($Report, (ConvertTo-Json -InputObject $result -Depth 4), (New-Object System.Text.UTF8Encoding $false))
