using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TxnWatch.UnitTests.Scripts;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// scripts/Show-TokenClaims.ps1, run for real (Windows PowerShell 5.1 and, where installed, PowerShell 7) on hand-made
/// tokens with fake IDs and a fake signature. What matters most: it shows the claims and never the token, and when the
/// input isn't a token it shows nothing of it (it could be a password copied by mistake).
/// </summary>
[Trait("Category", "Scripts")]
[Collection(ScriptProcessTests.Name)]
public class ShowTokenClaimsScriptTests
{
    private const string TenantId = "f0000000-0000-4000-8000-000000000001";
    private const string ApiClientId = "f0000000-0000-4000-8000-000000000102";
    private const string ReaderOid = "f0000000-0000-4000-8000-000000000401";
    private const string Signature = "ZmFrZS1zaWduYXR1cmUtbm90LWEtcmVhbC1vbmU";
    private const string NotAToken = "correct horse battery staple 42";
    private const string OtherSecret = "fake-hec-token-must-never-print";

    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static readonly string ReaderToken = Token(new JsonObject
    {
        ["aud"] = ApiClientId,
        ["iss"] = $"https://login.microsoftonline.com/{TenantId}/v2.0",
        ["iat"] = Now - 60,
        ["nbf"] = Now - 60,
        ["exp"] = Now + 3600,
        ["name"] = "Fake Reader Person",
        ["oid"] = ReaderOid,
        ["preferred_username"] = "txnwatch-reader@contoso.onmicrosoft.com",
        ["roles"] = new JsonArray("Alerts.Reader"),
        ["scp"] = "Alerts.Access",
        ["tid"] = TenantId,
        ["ver"] = "2.0",
    });

    /// <summary>Everything the API refuses at once: v1 issuer and audience, no scope, no TxnWatch role, expired, no oid, no name.</summary>
    private static readonly string BrokenToken = Token(new JsonObject
    {
        ["aud"] = "api://" + ApiClientId,
        ["iss"] = $"https://sts.windows.net/{TenantId}/",
        ["exp"] = Now - 600,
        ["roles"] = new JsonArray("Other.Role"),
        ["tid"] = TenantId,
        ["ver"] = "1.0",
    });

    private static readonly Dictionary<string, (string Input, string? Secrets)> Cases = new(StringComparer.Ordinal)
    {
        ["reader"] = (ReaderToken, null),
        ["bearer"] = ("Bearer " + ReaderToken + Environment.NewLine, null),
        ["response"] = ($$"""{"token_type":"Bearer","access_token":"{{ReaderToken}}","refresh_token":"fake-refresh-must-never-print","id_token":"fake-id-must-never-print"}""", null),
        ["aud-matches"] = (ReaderToken, $$"""{"Entra:ApiClientId":"{{ApiClientId}}","Splunk:HecToken":"{{OtherSecret}}"}"""),
        ["aud-differs"] = (ReaderToken, $$"""{"Entra:ApiClientId":"f0000000-0000-4000-8000-000000000999","Splunk:HecToken":"{{OtherSecret}}"}"""),
        ["broken"] = (BrokenToken, null),
        ["not-a-token"] = (NotAToken, null),
        ["not-json"] = (B64("not json {") + "." + B64(NotAToken) + "." + Signature, null),
    };

    private static readonly ConcurrentDictionary<(string Host, string Case), Lazy<Task<(int ExitCode, string Output)>>> Runs = new();

    public static TheoryData<string> Hosts() => SetupEntraRuns.Hosts();

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task AReaderToken_ShowsItsClaims_AndTheApisChecks(string host)
    {
        var (exitCode, output) = await Run(host, "reader");

        Assert.True(exitCode == 0, output);
        Assert.Contains("Header: alg RS256, typ JWT, kid fake-kid", output, StringComparison.Ordinal);
        Assert.Contains(ReaderOid, output, StringComparison.Ordinal);
        Assert.Contains("Fake Reader Person", output, StringComparison.Ordinal);
        Assert.Contains("OK       ver is 2.0 (a v2 token)", output, StringComparison.Ordinal);
        Assert.Contains("OK       iss is your tenant's v2 issuer", output, StringComparison.Ordinal);
        Assert.Contains("OK       aud is a client id GUID (not compared: no Entra:ApiClientId in your user-secrets)", output, StringComparison.Ordinal);
        Assert.Contains("OK       scp contains Alerts.Access", output, StringComparison.Ordinal);
        Assert.Contains("OK       role Alerts.Reader: List and view AML alerts", output, StringComparison.Ordinal);
        Assert.Contains("OK       oid present", output, StringComparison.Ordinal);
        Assert.Contains("OK       expires in ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("FAIL", output, StringComparison.Ordinal);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task TheToken_IsNeverPrinted(string host)
    {
        foreach (var name in new[] { "reader", "bearer", "response", "aud-matches", "broken" })
        {
            var (_, output) = await Run(host, name);
            var token = name == "broken" ? BrokenToken : ReaderToken;
            foreach (var part in token.Split('.'))
            {
                Assert.False(output.Contains(part, StringComparison.Ordinal), $"{name}: a token part was printed:{Environment.NewLine}{output}");
            }
        }
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ABearerPrefix_AndAWholeTokenResponse_AreRead(string host)
    {
        foreach (var name in new[] { "bearer", "response" })
        {
            var (exitCode, output) = await Run(host, name);
            Assert.True(exitCode == 0, output);
            Assert.Contains("OK       scp contains Alerts.Access", output, StringComparison.Ordinal);
        }

        var (_, response) = await Run(host, "response");
        Assert.DoesNotContain("fake-refresh-must-never-print", response, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-id-must-never-print", response, StringComparison.Ordinal);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task TheAudience_IsComparedWithTheUserSecret_AndNothingElseIsReadOut(string host)
    {
        var (_, matches) = await Run(host, "aud-matches");
        var (_, differs) = await Run(host, "aud-differs");

        Assert.Contains("OK       aud is the API's client id (Entra:ApiClientId in your user-secrets)", matches, StringComparison.Ordinal);
        Assert.Contains("FAIL     aud is not Entra:ApiClientId from your user-secrets", differs, StringComparison.Ordinal);
        Assert.DoesNotContain(OtherSecret, matches + differs, StringComparison.Ordinal);
        Assert.DoesNotContain("000000000999", differs, StringComparison.Ordinal);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ATokenTheApiRefuses_IsExplained(string host)
    {
        var (exitCode, output) = await Run(host, "broken");

        Assert.True(exitCode == 0, output);
        Assert.Contains("FAIL     ver is '1.0'", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     iss 'https://sts.windows.net/", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     aud 'api://", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     no scp: an app-only token", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     no TxnWatch role in roles", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     no oid", output, StringComparison.Ordinal);
        Assert.Contains("FAIL     expired ", output, StringComparison.Ordinal);
        Assert.Contains("EXTRA    no name", output, StringComparison.Ordinal);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task SomethingElse_IsRefused_WithoutShowingIt(string host)
    {
        foreach (var name in new[] { "not-a-token", "not-json" })
        {
            var (exitCode, output) = await Run(host, name);

            Assert.True(exitCode == 1, $"{name}:{Environment.NewLine}{output}");
            Assert.Contains("FAIL     the file ", output, StringComparison.Ordinal);
            Assert.DoesNotContain("correct horse", output, StringComparison.Ordinal);
            Assert.DoesNotContain(B64(NotAToken), output, StringComparison.Ordinal);
        }
    }

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Token(JsonObject claims) =>
        B64("""{"alg":"RS256","typ":"JWT","kid":"fake-kid"}""") + "." + B64(claims.ToJsonString()) + "." + Signature;

    /// <summary>Every case starts at the first call, in parallel: a Windows PowerShell start takes about a second.</summary>
    private static Task<(int ExitCode, string Output)> Run(string host, string name)
    {
        foreach (var other in Cases.Keys)
        {
            Start(host, other);
        }

        return Start(host, name);
    }

    private static Task<(int ExitCode, string Output)> Start(string host, string name) =>
        Runs.GetOrAdd((host, name), key => new Lazy<Task<(int, string)>>(() => Task.Run(() => RunAsync(key.Host, key.Case)))).Value;

    private static async Task<(int ExitCode, string Output)> RunAsync(string host, string name)
    {
        var (input, secrets) = Cases[name];
        var dir = Directory.CreateTempSubdirectory("txnwatch-token-claims-test-");
        try
        {
            var file = Path.Combine(dir.FullName, "token.txt");
            await File.WriteAllTextAsync(file, input);

            // The script looks for %APPDATA%\Microsoft\UserSecrets\txnwatch-dev\secrets.json: a fake one, or none, never the user's.
            var appData = Path.Combine(dir.FullName, "appdata");
            if (secrets is not null)
            {
                var secretsDir = Path.Combine(appData, "Microsoft", "UserSecrets", "txnwatch-dev");
                Directory.CreateDirectory(secretsDir);
                await File.WriteAllTextAsync(Path.Combine(secretsDir, "secrets.json"), secrets);
            }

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
                start.ArgumentList.Add("-ExecutionPolicy");
                start.ArgumentList.Add("Bypass");
            }

            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(Path.Combine(EntraManifest.RepoRoot(), "scripts", "Show-TokenClaims.ps1"));
            start.ArgumentList.Add("-Path");
            start.ArgumentList.Add(file);
            start.Environment["APPDATA"] = appData;

            using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start " + host);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{host} {name}: no exit after 1 minute");
            }

            return (process.ExitCode, await stdout + await stderr);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
