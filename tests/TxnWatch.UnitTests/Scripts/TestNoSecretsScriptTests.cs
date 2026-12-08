using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TxnWatch.UnitTests.Entra;

namespace TxnWatch.UnitTests.Scripts;

/// <summary>
/// scripts/Test-NoSecrets.ps1, run for real (Windows PowerShell 5.1 and, where installed, PowerShell 7) against a
/// throwaway git repository, fake user-secrets, a fake .env and a fake az, every value fake. The repository hides
/// values where leaks hide: a file, an older commit, a commit message, an untracked file, staged changes, a commit
/// outside the branch, and an ignored file (which must not count). What matters most: it reports labels and places,
/// and never a value.
/// </summary>
[Trait("Category", "Scripts")]
[Collection(ScriptProcessTests.Name)]
public class TestNoSecretsScriptTests
{
    private const string TenantId = "f1000001-0000-4000-8000-000000000001";
    private const string ApiClientId = "f1000002-0000-4000-8000-000000000002";
    private const string DocsClientId = "f1000003-0000-4000-8000-000000000003";
    private const string HecToken = "f1000004-0000-4000-8000-000000000004";
    private const string SubscriptionId = "f1000005-0000-4000-8000-000000000005";
    private const string SignedInObjectId = "f1000006-0000-4000-8000-000000000006";
    private const string ReaderObjectId = "f1000007-0000-4000-8000-000000000007";
    private const string ReviewerObjectId = "f1000008-0000-4000-8000-000000000008";
    private const string ApiAppObjectId = "f1000009-0000-4000-8000-000000000009";
    private const string DocsAppObjectId = "f100000a-0000-4000-8000-00000000000a";
    private const string ApiSpObjectId = "f100000b-0000-4000-8000-00000000000b";
    private const string DocsSpObjectId = "f100000c-0000-4000-8000-00000000000c";
    private const string SplunkPassword = "fakesplunkpassword00000000000000000000000000000000000000000000001";
    private const string PostgresPassword = "fake-postgres-dev-default";
    private const string UnlistedSecret = "fake-unlisted-user-secret-value";
    private const string AccountName = "fake.person@example.invalid";
    private const string TenantDomain = "fakecontoso.onmicrosoft.com";

    private const string Tenant = "user-secrets Entra:TenantId = az tenant ID";
    private const string ApiClient = "user-secrets Entra:ApiClientId = az client ID of app 'TxnWatch API'";
    private const string DocsClient = "user-secrets Entra:DocsClientId = az client ID of app 'TxnWatch API Docs'";
    private const string Hec = "user-secrets Splunk:Token = .env SPLUNK_HEC_TOKEN";
    private const string Password = ".env SPLUNK_PASSWORD";
    private const string Account = "az signed-in account name";
    private const string Reader = "az object ID of user txnwatch-reader";
    private const string Reviewer = "az object ID of user txnwatch-reviewer";
    private const string Domain = "az tenant domain (from the txnwatch-* sign-in names)";
    private const string Unlisted = "user-secrets Other:Key (not listed in Test-NoSecrets.ps1: add it)";

    private static readonly string[] Scenarios = ["dirty", "dirty-all-history", "dirty-bad-range", "clean", "clean-not-signed-in", "not-a-repo"];

    private static readonly ConcurrentDictionary<string, Lazy<Task<HostRuns>>> Runs = new();

    public static TheoryData<string> Hosts() => SetupEntraRuns.Hosts();

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ABranchWithLeaks_IsReportedByLabelAndPlace_AndExits1(string host)
    {
        var runs = await Get(host);
        var run = runs.Runs["dirty"];
        var c = runs.Commits;

        Assert.True(run.ExitCode == 1, run.Transcript);
        AssertFound(run, Tenant, $"commit {c.Placeholder} config.json", $"commit {c.AddConfig} config.json");   // newest first, as git log
        AssertFound(run, ApiClient, "notes.md:3 (its first 8 hex digits)", $"commit {c.Placeholder} notes.md (its first 8 hex digits)");
        AssertFound(run, Password, "draft.txt:2 (untracked)");
        AssertFound(run, Account, "README.md:2", "staged README.md");
        AssertFound(run, Reader, $"commit {c.AddConfig} (message)");
        AssertClean(run, Hec);          // only in commits on main, outside main..HEAD
        AssertClean(run, DocsClient);   // only in an ignored file
        AssertClean(run, Reviewer);
        AssertClean(run, Domain);
        Assert.Equal("Result: FOUND 5 of 16 values.", run.Lines[^1]);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task AllHistory_AlsoSearchesCommitsOutsideTheBranch(string host)
    {
        var runs = await Get(host);
        var run = runs.Runs["dirty-all-history"];

        Assert.True(run.ExitCode == 1, run.Transcript);
        AssertFound(run, Hec, $"commit {runs.Commits.RemoveOld} old.txt", $"commit {runs.Commits.AddOld} old.txt");
        Assert.Contains("every ref (-AllHistory)", run.Transcript, StringComparison.Ordinal);
        Assert.Equal("Result: FOUND 6 of 16 values.", run.Lines[^1]);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task NoValue_IsEverPrinted_NorPartOfOne(string host)
    {
        var runs = await Get(host);
        string[] guids =
        [
            TenantId, ApiClientId, DocsClientId, HecToken, SubscriptionId, SignedInObjectId, ReaderObjectId,
            ReviewerObjectId, ApiAppObjectId, DocsAppObjectId, ApiSpObjectId, DocsSpObjectId,
        ];
        string[] texts = [SplunkPassword, PostgresPassword, UnlistedSecret, AccountName, TenantDomain, SplunkPassword[..16]];

        foreach (var scenario in Scenarios)
        {
            var transcript = runs.Runs[scenario].Transcript;
            foreach (var g in guids)
            {
                Assert.DoesNotContain(g, transcript, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(g.Replace("-", string.Empty, StringComparison.Ordinal), transcript, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(g[..8], transcript, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var t in texts)
            {
                Assert.DoesNotContain(t, transcript, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ThePostgresDevDefault_IsNotSearched_OnPurpose(string host)
    {
        var run = (await Get(host)).Runs["dirty"];

        // appsettings.Development.json holds it, like the real repo: a published dev default, not a secret.
        Assert.DoesNotContain("POSTGRES", run.Transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("appsettings", run.Transcript, StringComparison.Ordinal);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task ACleanRepository_Exits0_WithEveryValueClean(string host)
    {
        var run = (await Get(host)).Runs["clean"];

        Assert.True(run.ExitCode == 0, run.Transcript);
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("FOUND", StringComparison.Ordinal) || l.StartsWith("SKIPPED", StringComparison.Ordinal));
        AssertClean(run, Tenant);
        AssertClean(run, Domain);
        Assert.Equal("Result: clean, 16 values searched.", run.Lines[^1]);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task WithoutAnAzSignIn_TheAzValuesAreSkipped_AndItSaysSo(string host)
    {
        var run = (await Get(host)).Runs["clean-not-signed-in"];

        Assert.True(run.ExitCode == 0, run.Transcript);
        Assert.Contains(run.Lines, l => l.StartsWith("SKIPPED  az is not signed in (az login)", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Lines, l => l.Contains(" az ", StringComparison.Ordinal) && !l.StartsWith("SKIPPED", StringComparison.Ordinal));
        AssertClean(run, "user-secrets Entra:TenantId");
        Assert.Equal("Result: clean, 6 values searched; 1 SKIPPED above.", run.Lines[^1]);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task AnUnlistedUserSecret_IsSearchedToo_ByItsKeyName(string host)
    {
        var run = (await Get(host)).Runs["clean"];

        AssertClean(run, Unlisted);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Hosts))]
    public async Task NotARepository_OrABadRange_Exits2(string host)
    {
        var runs = await Get(host);

        var notARepo = runs.Runs["not-a-repo"];
        Assert.True(notARepo.ExitCode == 2, notARepo.Transcript);
        Assert.StartsWith("CANNOT RUN: not a git working tree", notARepo.Lines[^1], StringComparison.Ordinal);

        var badRange = runs.Runs["dirty-bad-range"];
        Assert.True(badRange.ExitCode == 2, badRange.Transcript);
        Assert.StartsWith("CANNOT RUN: git can't read the range 'nosuchbranch..HEAD'", badRange.Lines[^1], StringComparison.Ordinal);
    }

    private static void AssertFound(NoSecretsRun run, string label, params string[] places)
    {
        var (status, found) = run.Block(label);
        Assert.True(status == "FOUND", $"{label}: {status}{Environment.NewLine}{run.Transcript}");
        Assert.Equal(places, found);
    }

    private static void AssertClean(NoSecretsRun run, string label)
    {
        var (status, _) = run.Block(label);
        Assert.True(status == "clean", $"{label}: {status}{Environment.NewLine}{run.Transcript}");
    }

    private static Task<HostRuns> Get(string host) =>
        Runs.GetOrAdd(host, h => new Lazy<Task<HostRuns>>(() => Task.Run(() => RunAllAsync(h)))).Value;

    private static async Task<HostRuns> RunAllAsync(string host)
    {
        var root = Directory.CreateTempSubdirectory("txnwatch-no-secrets-test-");
        try
        {
            var appData = Path.Combine(root.FullName, "appdata");
            var store = Directory.CreateDirectory(Path.Combine(appData, "Microsoft", "UserSecrets", "txnwatch-dev"));
            await File.WriteAllTextAsync(Path.Combine(store.FullName, "secrets.json"), new JsonObject
            {
                ["Entra:TenantId"] = TenantId,
                ["Entra:ApiClientId"] = ApiClientId,
                ["Entra:DocsClientId"] = DocsClientId,
                ["Splunk:Token"] = HecToken,
                ["Other:Key"] = UnlistedSecret,
            }.ToJsonString());

            var signedIn = Path.Combine(root.FullName, "az-signed-in.json");
            var notSignedIn = Path.Combine(root.FullName, "az-not-signed-in.json");
            await File.WriteAllTextAsync(signedIn, AzAnswers(signedIn: true));
            await File.WriteAllTextAsync(notSignedIn, AzAnswers(signedIn: false));

            var dirty = Path.Combine(root.FullName, "dirty");
            var clean = Path.Combine(root.FullName, "clean");
            var notARepo = Directory.CreateDirectory(Path.Combine(root.FullName, "not-a-repo")).FullName;
            var commits = await DirtyRepoAsync(dirty);
            await CleanRepoAsync(clean);

            var plan = new (string Scenario, string Repo, string Answers, string[] Extra)[]
            {
                ("dirty", dirty, signedIn, []),
                ("dirty-all-history", dirty, signedIn, ["-AllHistory"]),
                ("dirty-bad-range", dirty, signedIn, ["-Range", "nosuchbranch..HEAD"]),
                ("clean", clean, signedIn, []),
                ("clean-not-signed-in", clean, notSignedIn, []),
                ("not-a-repo", notARepo, signedIn, []),
            };
            var results = await Task.WhenAll(plan.Select(p => RunScriptAsync(host, root.FullName, appData, p.Scenario, p.Repo, p.Answers, p.Extra)));
            return new HostRuns(plan.Select(p => p.Scenario).Zip(results).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal), commits);
        }
        finally
        {
            DeleteTree(root);
        }
    }

    private static string AzAnswers(bool signedIn)
    {
        static string Json(JsonNode node) => node.ToJsonString();
        static JsonObject App(string name, string appId, string id) => new() { ["displayName"] = name, ["appId"] = appId, ["id"] = id };

        var answers = new JsonObject
        {
            ["account"] = signedIn
                ? Json(new JsonObject { ["tenantId"] = TenantId, ["id"] = SubscriptionId, ["user"] = new JsonObject { ["name"] = AccountName, ["type"] = "user" } })
                : null,
            ["get"] = new JsonObject
            {
                ["/me"] = Json(new JsonObject { ["id"] = SignedInObjectId }),
                ["/users?$filter=startswith(userPrincipalName,'txnwatch-')"] = Json(new JsonObject
                {
                    ["value"] = new JsonArray(
                        new JsonObject { ["userPrincipalName"] = "txnwatch-reader@" + TenantDomain, ["id"] = ReaderObjectId },
                        new JsonObject { ["userPrincipalName"] = "txnwatch-reviewer@" + TenantDomain, ["id"] = ReviewerObjectId }),
                }),
                ["/applications?$filter=startswith(displayName,'TxnWatch')"] = Json(new JsonObject
                {
                    ["value"] = new JsonArray(App("TxnWatch API", ApiClientId, ApiAppObjectId), App("TxnWatch API Docs", DocsClientId, DocsAppObjectId)),
                }),
                ["/servicePrincipals?$filter=startswith(displayName,'TxnWatch')"] = Json(new JsonObject
                {
                    ["value"] = new JsonArray(App("TxnWatch API", ApiClientId, ApiSpObjectId), App("TxnWatch API Docs", DocsClientId, DocsSpObjectId)),
                }),
            },
        };
        return answers.ToJsonString();
    }

    /// <summary>
    /// main: Initial → Add old notes (the HEC token in old.txt) → Remove old notes. feature (HEAD): Add config (the tenant
    /// ID; the reader's object ID in the message) → Use a placeholder (removes it; notes.md quotes the API client ID's
    /// first 8 hex digits). Then: draft.txt untracked (the Splunk password), README.md staged (the account name),
    /// ignored.txt (the docs client ID, ignored), and .env (ignored).
    /// </summary>
    private static async Task<Commits> DirtyRepoAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await GitAsync(dir, "init", "-q", "-b", "main");
        await WriteAsync(dir, "README.md", "# Fake repo\n");
        await WriteAsync(dir, ".gitignore", ".env\nignored.txt\n");
        await WriteAsync(dir, "appsettings.Development.json", $"{{ \"ConnectionStrings\": {{ \"Db\": \"Password={PostgresPassword}\" }} }}\n");
        await CommitAsync(dir, "Initial");
        await WriteAsync(dir, "old.txt", $"token = {HecToken}\n");
        var addOld = await CommitAsync(dir, "Add old notes");
        File.Delete(Path.Combine(dir, "old.txt"));
        var removeOld = await CommitAsync(dir, "Remove old notes");

        await GitAsync(dir, "checkout", "-q", "-b", "feature");
        await WriteAsync(dir, "config.json", $"{{\n  \"TenantId\": \"{TenantId}\"\n}}\n");
        var addConfig = await CommitAsync(dir, $"Add config\n\nAssigned the reader, object {ReaderObjectId}.");
        await WriteAsync(dir, "config.json", "{\n  \"TenantId\": \"<your tenant id>\"\n}\n");
        await WriteAsync(dir, "notes.md", $"# Notes\n\nThe API's client ID starts {ApiClientId[..8]}, see user-secrets.\n");
        var placeholder = await CommitAsync(dir, "Use a placeholder");

        await WriteAsync(dir, "draft.txt", $"Draft\npassword {SplunkPassword}\n");
        await WriteAsync(dir, "README.md", $"# Fake repo\nContact: {AccountName}\n");
        await GitAsync(dir, "add", "README.md");
        await WriteAsync(dir, "ignored.txt", $"docs app {DocsClientId}\n");
        await WriteEnvAsync(dir);
        return new Commits(addOld, removeOld, addConfig, placeholder);
    }

    private static async Task CleanRepoAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await GitAsync(dir, "init", "-q", "-b", "main");
        await WriteAsync(dir, "README.md", "# Clean repo\n");
        await WriteAsync(dir, ".gitignore", ".env\n");
        await CommitAsync(dir, "Initial");
        await WriteEnvAsync(dir);
    }

    private static Task WriteEnvAsync(string dir) =>
        WriteAsync(dir, ".env", $"KAFKA_UI_PORT=8081\nPOSTGRES_PASSWORD={PostgresPassword}\nSPLUNK_PASSWORD={SplunkPassword}\nSPLUNK_HEC_TOKEN={HecToken}\n");

    private static Task WriteAsync(string dir, string file, string text) => File.WriteAllTextAsync(Path.Combine(dir, file), text);

    private static async Task<string> CommitAsync(string dir, string message)
    {
        await GitAsync(dir, "add", "-A");
        await GitAsync(dir, "commit", "-q", "-m", message);
        return (await GitAsync(dir, "log", "-1", "--format=%h")).Trim();
    }

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        };
        // A repository of its own: no identity, signing or hooks from this machine's git config.
        foreach (var setting in new[] { "user.name=Fake Tester", "user.email=fake@example.invalid", "commit.gpgsign=false", "core.hooksPath=.git/no-hooks", "core.autocrlf=false" })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }

        foreach (var a in args)
        {
            start.ArgumentList.Add(a);
        }

        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");
        start.Environment.Remove("GIT_INDEX_FILE");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start git");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {await stderr}");
        }

        return await stdout;
    }

    private static async Task<NoSecretsRun> RunScriptAsync(string host, string root, string appData, string scenario, string repo, string answers, string[] extra)
    {
        var report = Path.Combine(root, scenario + "-report.json");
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
            // This process only: the harness and the script are this repo's own files.
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
        }

        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(Path.Combine(EntraManifest.RepoRoot(), "tests", "TxnWatch.UnitTests", "Scripts", "TestNoSecretsHarness.ps1"));
        foreach (var (name, value) in new[] { ("-Script", Path.Combine(EntraManifest.RepoRoot(), "scripts", "Test-NoSecrets.ps1")), ("-Answers", answers), ("-Report", report), ("-Repo", repo) })
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }

        foreach (var e in extra)
        {
            start.ArgumentList.Add(e);
        }

        // The fake user-secrets, and git never looking above the test's folder for a repository.
        start.Environment["APPDATA"] = appData;
        start.Environment["GIT_CEILING_DIRECTORIES"] = root;
        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");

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
            throw new TimeoutException($"{host} {scenario}: no report after 2 minutes");
        }

        if (!File.Exists(report))
        {
            throw new InvalidOperationException(
                $"{host} {scenario}: the harness wrote no report (exit {process.ExitCode}).{Environment.NewLine}{await stdout}{Environment.NewLine}{await stderr}");
        }

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(report));
        var r = json.RootElement;
        return new NoSecretsRun(
            r.GetProperty("exitCode").GetInt32(),
            r.GetProperty("threw").GetString(),
            [.. r.GetProperty("lines").EnumerateArray().Select(l => l.GetString() ?? string.Empty).Where(l => l.Length > 0)]);
    }

    private static void DeleteTree(DirectoryInfo dir)
    {
        // git makes its object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        dir.Delete(recursive: true);
    }

    private sealed record Commits(string AddOld, string RemoveOld, string AddConfig, string Placeholder);

    private sealed record HostRuns(IReadOnlyDictionary<string, NoSecretsRun> Runs, Commits Commits);

    private sealed record NoSecretsRun(int ExitCode, string? Threw, IReadOnlyList<string> Lines)
    {
        public string Transcript => string.Join(Environment.NewLine, Lines) + (Threw is null ? string.Empty : Environment.NewLine + "THREW: " + Threw);

        /// <summary>The status of the line for <paramref name="label"/> and the "in …" places under it.</summary>
        public (string Status, IReadOnlyList<string> Places) Block(string label)
        {
            var i = Lines.ToList().FindIndex(l => l.Length > 9 && l[9..] == label);
            if (i < 0)
            {
                return ("(no line)", []);
            }

            var places = Lines.Skip(i + 1).TakeWhile(l => l.StartsWith("         in ", StringComparison.Ordinal)).Select(l => l["         in ".Length..]).ToList();
            return (Lines[i][..8].Trim(), places);
        }
    }
}
