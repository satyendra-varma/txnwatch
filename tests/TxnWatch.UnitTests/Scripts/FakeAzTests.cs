using System.Diagnostics;
using System.Text;
using TxnWatch.UnitTests.Entra;

namespace TxnWatch.UnitTests.Scripts;

/// <summary>
/// The fake az (Scripts/FakeAz.ps1) that the script tests load: the az a script finds is the function, the first az
/// program on PATH is a stub that only fails, the real Azure CLI would find an empty config folder, and every other
/// tool is still found. The first version took az's whole folder off PATH; on GitHub's ubuntu runners that folder is
/// /usr/bin, so git went too and every Test-NoSecrets test said "git is not on PATH" (BUILD_NOTES, M4).
/// </summary>
[Trait("Category", "Scripts")]
[Collection(ScriptProcessTests.Name)]
public class FakeAzTests
{
    public static TheoryData<string> Hosts() => SetupEntraRuns.Hosts();

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task TheFakeAz_ShadowsTheRealOne_AndKeepsEveryOtherTool(string host)
    {
        var dir = Directory.CreateTempSubdirectory("txnwatch-fake-az-test-");
        try
        {
            var answers = Path.Combine(dir.FullName, "answers.json");
            await File.WriteAllTextAsync(answers, """{"account":null,"get":{}}""", TestContext.Current.CancellationToken);
            var fakeAz = Path.Combine(EntraManifest.RepoRoot(), "tests", "TxnWatch.UnitTests", "Scripts", "FakeAz.ps1");
            var command = $$"""
                Set-StrictMode -Version Latest
                $ErrorActionPreference = 'Stop'
                . '{{fakeAz.Replace("'", "''", StringComparison.Ordinal)}}' -Answers '{{answers.Replace("'", "''", StringComparison.Ordinal)}}'
                'AZ ' + (Get-Command az).CommandType
                $program = @(Get-Command az -CommandType Application -ErrorAction SilentlyContinue)[0]
                'PROGRAM ' + $program.Source
                $ErrorActionPreference = 'Continue'   # Windows PowerShell turns a native command's stderr into errors
                & $program.Source account show 2>$null
                'PROGRAM EXIT ' + $LASTEXITCODE
                $ErrorActionPreference = 'Stop'
                'CONFIG ' + $env:AZURE_CONFIG_DIR
                'GIT ' + @(Get-Command git -CommandType Application -ErrorAction SilentlyContinue).Count
                """;

            var lines = await RunAsync(host, command);

            Assert.Contains("AZ Function", lines);
            var program = Value(lines, "PROGRAM ");
            Assert.StartsWith(dir.FullName, program, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("99", Value(lines, "PROGRAM EXIT "));
            Assert.StartsWith(dir.FullName, Value(lines, "CONFIG "), StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual("0", Value(lines, "GIT "));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static string Value(IReadOnlyList<string> lines, string prefix) =>
        lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal) && !l.StartsWith(prefix + "EXIT", StringComparison.Ordinal))?[prefix.Length..]
        ?? throw new Xunit.Sdk.XunitException($"no '{prefix}' line in:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");

    private static async Task<IReadOnlyList<string>> RunAsync(string host, string command)
    {
        var start = new ProcessStartInfo(SetupEntraRuns.HostPath(host) ?? throw new InvalidOperationException(host + " is not installed"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        if (OperatingSystem.IsWindows())
        {
            // This process only: FakeAz.ps1 is this repo's own file.
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
        }

        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));

        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start " + host);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var lines = (await stdout).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        Assert.True(process.ExitCode == 0, $"{host} exited {process.ExitCode}:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}{Environment.NewLine}{await stderr}");
        return lines;
    }
}
