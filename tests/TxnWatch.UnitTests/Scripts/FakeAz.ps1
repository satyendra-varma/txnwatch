<#
A fake az for the script tests. Dot-source it: . (Join-Path $PSScriptRoot 'FakeAz.ps1') -Answers <file>
Nothing leaves the machine:
  - az becomes a function. 'az account show' answers -Answers' "account" (null: not signed in). 'az rest --method GET
    --url https://graph.microsoft.com/v1.0<path>' answers "get"."<path>", the path percent-decoded; a GET it has no
    answer for is a 404, or an empty list for a $filter query. Any other command fails.
  - Writes (POST, PATCH, DELETE) are recorded in $global:FakeAzWrites with their exact JSON body and not applied.
  - Belt and braces, in case the function were ever not the az a script finds: the real Azure CLI is taken off PATH
    and pointed at an empty config folder, so it would find no login.
Used by Entra/SetupEntraHarness.ps1 and Scripts/TestNoSecretsHarness.ps1.
#>
param([Parameter(Mandatory)][string]$Answers)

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
