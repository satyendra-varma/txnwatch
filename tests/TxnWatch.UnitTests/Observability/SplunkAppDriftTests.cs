using System.Text.RegularExpressions;
using TxnWatch.Generator;
using TxnWatch.Monitor;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// The Splunk app (saved searches, dashboard) is text; the log events are code. Nothing but these tests notices when
/// a method rename leaves a dashboard panel counting zero for ever.
/// </summary>
public partial class SplunkAppDriftTests
{
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TxnWatch.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("TxnWatch.slnx not found above " + AppContext.BaseDirectory);
    }

    private static List<(string File, string Text)> AppFiles()
    {
        var root = Path.Combine(RepoRoot(), "docker", "splunk", "apps", "txnwatch");
        return [.. Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".conf", StringComparison.Ordinal) || f.EndsWith(".xml", StringComparison.Ordinal))
            .Select(f => (Path.GetRelativePath(root, f), File.ReadAllText(f)))];
    }

    private static HashSet<string> EventNamesInCode() =>
        new[] { typeof(GeneratorLog), typeof(MonitorLog), typeof(SplunkLogging) }
            .SelectMany(LogEventIdTests.MessagesOf)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"EventName\s*=\s*""?([A-Za-z0-9_]+)")]
    private static partial Regex SingleName();

    [GeneratedRegex(@"EventName\s+IN\s*\(([^)]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex NameList();

    [GeneratedRegex(@"\bindex\s*=\s*([A-Za-z0-9_*]+)")]
    private static partial Regex IndexClause();

    [Fact]
    public void TheSplunkAppFilesAreFound()
    {
        var files = AppFiles();

        Assert.Contains(files, f => f.File.EndsWith("savedsearches.conf", StringComparison.Ordinal));
        Assert.Contains(files, f => f.File.EndsWith("txnwatch_overview.xml", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryEventNameInTheSpl_IsALoggerMessageMethod()
    {
        var known = EventNamesInCode();
        var used = new List<(string File, string Name)>();
        foreach (var (file, text) in AppFiles())
        {
            used.AddRange(SingleName().Matches(text).Select(m => (file, m.Groups[1].Value)));
            foreach (Match list in NameList().Matches(text))
            {
                used.AddRange(list.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(n => (file, n.Trim('"'))));
            }
        }

        Assert.NotEmpty(used);
        var unknown = used.Where(u => !known.Contains(u.Name)).Select(u => $"{u.File}: EventName {u.Name}");
        Assert.Empty(unknown);
    }

    [Fact]
    public void TheDashboardUsesTheEventsTheBrief_NamesAtLeast()
    {
        var all = string.Concat(AppFiles().Select(f => f.Text));

        foreach (var name in new[] { "TransactionProcessed", "AlertRaised", "DeadLettered", "AlreadyProcessed", "OutagePaused", "OutageResumed" })
        {
            Assert.Contains(name, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryIndexClauseInTheSpl_IsTheTxnwatchIndex()
    {
        var clauses = AppFiles().SelectMany(f => IndexClause().Matches(f.Text).Select(m => (f.File, Index: m.Groups[1].Value))).ToList();

        Assert.NotEmpty(clauses);
        Assert.All(clauses, c => Assert.True(c.Index == "txnwatch", $"{c.File}: index={c.Index}"));
    }
}
