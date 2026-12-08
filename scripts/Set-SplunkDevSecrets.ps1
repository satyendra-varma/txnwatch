<#
.SYNOPSIS
  Copies the Splunk HEC token from .env into the apps' user-secrets (Development only).

.DESCRIPTION
  Both apps share UserSecretsId "txnwatch-dev", so one secrets file serves the generator and the monitor:
  %APPDATA%\Microsoft\UserSecrets\txnwatch-dev\secrets.json, in your Windows profile, outside the repo.
  In Development, Host.CreateApplicationBuilder reads it as configuration, so Splunk:Token is set there and never
  in an appsettings file. Other environments set the environment variable Splunk__Token instead (production: a
  vault and a managed identity, M5).

  The token goes to `dotnet user-secrets` as JSON on stdin, not as a command-line argument, so it doesn't show up
  in the process list. The script never prints it.

.EXAMPLE
  ./scripts/Set-SplunkDevSecrets.ps1
#>
[CmdletBinding()]
param(
    # Default: the repo's .env (the folder above this script).
    [string] $EnvFile
)

$ErrorActionPreference = 'Stop'
if (-not $EnvFile) {
    # Not in the param default: Windows PowerShell 5.1 leaves $PSScriptRoot empty there.
    $EnvFile = Join-Path (Split-Path -Parent $PSScriptRoot) '.env'
}

if (-not (Test-Path $EnvFile)) {
    throw "No .env at $EnvFile. Copy-Item .env.example .env first."
}

$line = Get-Content $EnvFile | Where-Object { $_ -match '^\s*SPLUNK_HEC_TOKEN\s*=' } | Select-Object -Last 1
if (-not $line) {
    throw "SPLUNK_HEC_TOKEN is not in ${EnvFile}: Copy-Item .env.example .env, then set your own values (README, 'Start it')."
}

$token = ($line -split '=', 2)[1].Trim().Trim('"')
if ($token -notmatch '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
    throw "SPLUNK_HEC_TOKEN in $EnvFile is empty or not a GUID: make one with [guid]::NewGuid() (README, 'Start it')."
}

# UTF-8 without a BOM for what PowerShell pipes into a native command: dotnet user-secrets reads a BOM as part of
# the JSON and fails ("Could not parse the JSON file"). $OutputEncoding is enough for pwsh 7, but Windows PowerShell
# 5.1 writes the pipe with [Console]::InputEncoding, which adds a BOM when the console's code page is UTF-8 (65001,
# or Windows' "Use Unicode UTF-8" option). So this one pipe runs with a BOM-less input encoding, then the console
# gets its own back. (Without a console the setter throws; then there is no UTF-8 console code page to undo.)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = $utf8NoBom
$savedInputEncoding = [Console]::InputEncoding
$changedInputEncoding = $false
try { [Console]::InputEncoding = $utf8NoBom; $changedInputEncoding = $true } catch { }
try {
    @{ 'Splunk:Token' = $token } | ConvertTo-Json -Compress | dotnet user-secrets set --id txnwatch-dev | Out-Null
    $exitCode = $LASTEXITCODE
}
finally {
    if ($changedInputEncoding) { [Console]::InputEncoding = $savedInputEncoding }
}
if ($exitCode -ne 0) {
    throw "dotnet user-secrets failed (exit code $exitCode)."
}

$secrets = Join-Path $env:APPDATA 'Microsoft\UserSecrets\txnwatch-dev\secrets.json'
Write-Host "Splunk:Token set in user-secrets 'txnwatch-dev' ($secrets)."
Write-Host "Both apps read it when DOTNET_ENVIRONMENT is Development (dotnet run does that)."
