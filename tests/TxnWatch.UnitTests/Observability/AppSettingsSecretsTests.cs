using System.Text.Json;

namespace TxnWatch.UnitTests.Observability;

/// <summary>The HEC token is a secret: user-secrets in Development, an environment variable elsewhere, never a committed file.</summary>
public class AppSettingsSecretsTests
{
    private static string SrcDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TxnWatch.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("TxnWatch.slnx not found"), "src");
    }

    private static List<string> SettingsFiles() =>
    [
        .. Directory.EnumerateFiles(SrcDirectory(), "appsettings*.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)),
    ];

    [Fact]
    public void TheAppsettingsFilesAreFound() => Assert.True(SettingsFiles().Count >= 4);

    [Fact]
    public void NoAppsettingsFile_HasASplunkToken()
    {
        foreach (var file in SettingsFiles())
        {
            var text = File.ReadAllText(file);
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            if (json.RootElement.TryGetProperty("Splunk", out var section) && section.ValueKind == JsonValueKind.Object)
            {
                Assert.DoesNotContain(section.EnumerateObject(), p => p.Name.Equals("Token", StringComparison.OrdinalIgnoreCase));
            }

            Assert.DoesNotContain("Splunk:Token", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Splunk__Token", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
