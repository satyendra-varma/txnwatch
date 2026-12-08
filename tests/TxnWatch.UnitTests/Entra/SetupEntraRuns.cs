using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace TxnWatch.UnitTests.Entra;

/// <summary>One write the script attempted: method, decoded Graph path, and the JSON body exactly as it would be sent.</summary>
internal sealed record GraphWrite(string Method, string Path, string? Body);

/// <summary>One run of scripts/Setup-Entra.ps1 under the fake az.</summary>
internal sealed record ScriptRun(int ExitCode, string? Threw, IReadOnlyList<string> Lines, IReadOnlyList<GraphWrite> Writes)
{
    private static readonly string[] Statuses = ["OK", "CREATED", "UPDATED", "MISSING", "DIFFERS", "EXTRA", "FAIL"];

    /// <summary>The result lines (<c>{0,-8} {1}</c>), as (status, message).</summary>
    public IReadOnlyList<(string Status, string Message)> Results =>
    [
        .. Lines
            .Select(l => (Status: l.Split(' ', 2)[0], Line: l))
            .Where(x => Statuses.Contains(x.Status) && x.Line.Length > 9)
            .Select(x => (x.Status, x.Line[9..])),
    ];

    public IReadOnlyList<(string Status, string Message)> Problems => [.. Results.Where(r => r.Status is "MISSING" or "DIFFERS" or "EXTRA" or "FAIL")];

    public string Transcript => string.Join(Environment.NewLine, Lines) + (Threw is null ? string.Empty : Environment.NewLine + "THREW: " + Threw);
}

/// <summary>
/// Starts scripts/Setup-Entra.ps1 through tests/…/Entra/SetupEntraHarness.ps1 in a separate PowerShell process: every
/// scenario at once, once per host, cached for the test run (a Windows PowerShell start takes about a second).
/// </summary>
internal static class SetupEntraRuns
{
    public const string WindowsPowerShell = "powershell";
    public const string PowerShell7 = "pwsh";

    private static readonly (string Scenario, string Mode)[] Plan =
    [
        ("matching", "Check"),
        ("matching", "Create"),
        ("matching", "Force"),
        ("drifted", "Check"),
        ("drifted", "Force"),
        ("unreadable-role", "Force"),
        ("unreadable-later", "Force"),
        ("empty", "Check"),
        ("not-signed-in", "Check"),
    ];

    private static readonly ConcurrentDictionary<(string Host, string Scenario, string Mode), Lazy<Task<ScriptRun>>> Runs = new();

    /// <summary>
    /// The PowerShells on this machine: Windows PowerShell 5.1 (the one the first real run used) and PowerShell 7 if it
    /// is on PATH. CI's ubuntu job has only pwsh.
    /// TXNWATCH_SCRIPT_HOSTS (comma-separated: powershell, pwsh) names the hosts instead, and one that isn't installed
    /// fails the run rather than skipping its tests. CI's windows-latest job sets it to powershell.
    /// </summary>
    public static TheoryData<string> Hosts()
    {
        var hosts = new TheoryData<string>();
        var named = Environment.GetEnvironmentVariable("TXNWATCH_SCRIPT_HOSTS");
        if (!string.IsNullOrWhiteSpace(named))
        {
            foreach (var host in named.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (host is not (WindowsPowerShell or PowerShell7))
                {
                    throw new InvalidOperationException($"TXNWATCH_SCRIPT_HOSTS: '{host}' is neither {WindowsPowerShell} nor {PowerShell7}.");
                }

                if (HostPath(host) is null)
                {
                    throw new InvalidOperationException($"TXNWATCH_SCRIPT_HOSTS names {host}, which isn't installed here.");
                }

                hosts.Add(host);
            }

            return hosts;
        }

        if (HostPath(WindowsPowerShell) is not null)
        {
            hosts.Add(WindowsPowerShell);
        }

        if (HostPath(PowerShell7) is not null)
        {
            hosts.Add(PowerShell7);
        }

        return hosts;
    }

    public static Task<ScriptRun> Get(string host, string scenario, string mode)
    {
        foreach (var (s, m) in Plan)
        {
            Start(host, s, m);
        }

        return Start(host, scenario, mode);
    }

    private static Task<ScriptRun> Start(string host, string scenario, string mode) =>
        Runs.GetOrAdd((host, scenario, mode), key => new Lazy<Task<ScriptRun>>(() => Task.Run(() => RunAsync(key.Host, key.Scenario, key.Mode)))).Value;

    internal static string? HostPath(string host)
    {
        if (host == WindowsPowerShell)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            var path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(path) ? path : null;
        }

        var file = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, file))
            .FirstOrDefault(File.Exists);
    }

    private static async Task<ScriptRun> RunAsync(string host, string scenario, string mode)
    {
        var dir = Directory.CreateTempSubdirectory("txnwatch-setup-entra-test-");
        try
        {
            var answers = Path.Combine(dir.FullName, "answers.json");
            var report = Path.Combine(dir.FullName, "report.json");
            await File.WriteAllTextAsync(answers, FakeTenant.Answers(FakeTenant.Scenario(scenario)));

            var start = new ProcessStartInfo(HostPath(host) ?? throw new InvalidOperationException(host + " is not installed"))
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
                // This process only: the harness and the script are this repo's own files.
                start.ArgumentList.Add("-ExecutionPolicy");
                start.ArgumentList.Add("Bypass");
            }

            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(Path.Combine(EntraManifest.RepoRoot(), "tests", "TxnWatch.UnitTests", "Entra", "SetupEntraHarness.ps1"));
            start.ArgumentList.Add("-Script");
            start.ArgumentList.Add(Path.Combine(EntraManifest.RepoRoot(), "scripts", "Setup-Entra.ps1"));
            start.ArgumentList.Add("-Answers");
            start.ArgumentList.Add(answers);
            start.ArgumentList.Add("-Report");
            start.ArgumentList.Add(report);
            start.ArgumentList.Add("-Mode");
            start.ArgumentList.Add(mode);

            // An empty Azure CLI config: even a real az would find no login (the harness also takes az off PATH).
            start.Environment["AZURE_CONFIG_DIR"] = Path.Combine(dir.FullName, "azure");

            using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start " + host);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{host} {scenario} {mode}: no report after 2 minutes");
            }

            if (!File.Exists(report))
            {
                throw new InvalidOperationException(
                    $"{host} {scenario} {mode}: the harness wrote no report (exit {process.ExitCode}).{Environment.NewLine}{await stdout}{Environment.NewLine}{await stderr}");
            }

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(report));
            var root = json.RootElement;
            return new ScriptRun(
                root.GetProperty("exitCode").GetInt32(),
                root.GetProperty("threw").GetString(),
                [.. root.GetProperty("lines").EnumerateArray().Select(l => l.GetString() ?? string.Empty)],
                [
                    .. root.GetProperty("writes").EnumerateArray().Select(w => new GraphWrite(
                        w.GetProperty("method").GetString()!,
                        w.GetProperty("path").GetString()!,
                        w.GetProperty("body").GetString())),
                ]);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
