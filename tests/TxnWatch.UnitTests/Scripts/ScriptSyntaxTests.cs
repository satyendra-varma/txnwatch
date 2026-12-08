using System.Diagnostics;
using System.Text;
using TxnWatch.UnitTests.Entra;

namespace TxnWatch.UnitTests.Scripts;

/// <summary>
/// Every .ps1 under scripts/ parses without errors, in each PowerShell the script tests use (Windows PowerShell 5.1
/// and, where installed, PowerShell 7). A script without its own tests (Set-SplunkDevSecrets.ps1) would otherwise
/// show a syntax error only when someone runs it: "throw "... $EnvFile: ..."" reads as a drive-qualified variable,
/// a parse error the whole script dies of.
/// </summary>
[Trait("Category", "Scripts")]
[Collection(ScriptProcessTests.Name)]
public class ScriptSyntaxTests
{
    public static TheoryData<string> Hosts() => SetupEntraRuns.Hosts();

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task EveryScript_Parses_WithoutErrors(string host)
    {
        var scripts = Path.Combine(EntraManifest.RepoRoot(), "scripts");
        var expected = Directory.GetFiles(scripts, "*.ps1", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList();

        var output = await ParseAllAsync(host, scripts);

        var errors = output.Where(l => l.StartsWith("ERROR ", StringComparison.Ordinal)).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        var parsed = output.Where(l => l.StartsWith("PARSED ", StringComparison.Ordinal)).Select(l => l["PARSED ".Length..]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, parsed);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task TheCheck_CatchesADriveQualifiedVariableInAString(string host)
    {
        var dir = Directory.CreateTempSubdirectory("txnwatch-syntax-test-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "Broken.ps1"), "param([string]$EnvFile)\nthrow \"No value in $EnvFile: set one first.\"\n", TestContext.Current.CancellationToken);

            var output = await ParseAllAsync(host, dir.FullName);

            Assert.Contains(output, l => l.StartsWith("ERROR Broken.ps1:2:", StringComparison.Ordinal));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>One process parses every .ps1 under <paramref name="folder"/>: "PARSED name", or "ERROR name:line: message".</summary>
    private static async Task<IReadOnlyList<string>> ParseAllAsync(string host, string folder)
    {
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            foreach ($f in @(Get-ChildItem -LiteralPath '{{folder.Replace("'", "''", StringComparison.Ordinal)}}' -Filter *.ps1 -Recurse -File)) {
                $tokens = $null; $errors = $null
                [void][System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$tokens, [ref]$errors)
                foreach ($e in @($errors)) { 'ERROR {0}:{1}: {2}' -f $f.Name, $e.Extent.StartLineNumber, $e.Message }
                'PARSED ' + $f.Name
            }
            """;
        var start = new ProcessStartInfo(SetupEntraRuns.HostPath(host) ?? throw new InvalidOperationException(host + " is not installed"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));

        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start " + host);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{host} exited {process.ExitCode}: {await stderr}");
        return [.. (await stdout).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];
    }
}
