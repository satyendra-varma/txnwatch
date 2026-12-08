<#
A fake az for the script tests. Dot-source it: . (Join-Path $PSScriptRoot 'FakeAz.ps1') -Answers <file>
Nothing leaves the machine:
  - az becomes a function. 'az account show' answers -Answers' "account" (null: not signed in). 'az rest --method GET
    --url https://graph.microsoft.com/v1.0<path>' answers "get"."<path>", the path percent-decoded; a GET it has no
    answer for is a 404, or an empty list for a $filter query. Any other command fails.
  - Writes (POST, PATCH, DELETE) are recorded in $global:FakeAzWrites with their exact JSON body and not applied.
  - Belt and braces, in case the function were ever not the az a script finds: a stub az that only fails goes first
    on PATH, and the real Azure CLI is pointed at an empty config folder, so even it would find no login.
    Not by taking az's folder off PATH, as this file did first: on Linux that folder is /usr/bin, and git went with it
    (CI on ubuntu: "git is not on PATH"; BUILD_NOTES, "CI caught a Windows-only assumption").
The stub lives in a new folder beside -Answers, which the test deletes with its own temp folder.
Used by Entra/SetupEntraHarness.ps1 and Scripts/TestNoSecretsHarness.ps1.
#>
param([Parameter(Mandatory)][string]$Answers)

$fakeAzHome = Join-Path (Split-Path -Parent $Answers) ('fake-az-' + [guid]::NewGuid().ToString('N'))
$stubBin = Join-Path $fakeAzHome 'bin'
[void][IO.Directory]::CreateDirectory($stubBin)
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    [IO.File]::WriteAllText((Join-Path $stubBin 'az.cmd'), "@echo fake az stub: the real az must not run in a test 1>&2`r`n@exit /b 99`r`n")
}
else {
    $stub = Join-Path $stubBin 'az'
    [IO.File]::WriteAllText($stub, "#!/bin/sh`necho 'fake az stub: the real az must not run in a test' >&2`nexit 99`n")
    [IO.File]::SetUnixFileMode($stub, [IO.UnixFileMode]'UserRead, UserWrite, UserExecute')
}
$env:PATH = $stubBin + [IO.Path]::PathSeparator + $env:PATH
$env:AZURE_CONFIG_DIR = Join-Path $fakeAzHome 'azure-config'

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
