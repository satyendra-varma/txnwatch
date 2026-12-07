using System.Text.Json;

namespace TxnWatch.UnitTests.Entra;

/// <summary>
/// <c>scripts/entra/txnwatch-entra.json</c>, the single source of truth for TxnWatch's Entra objects, and the files that
/// must agree with it, read from the source tree.
/// </summary>
internal static class EntraManifest
{
    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TxnWatch.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("TxnWatch.slnx not found above " + AppContext.BaseDirectory);
    }

    public static string ReadRepoFile(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), .. parts]));

    public static JsonDocument Load() => JsonDocument.Parse(ReadRepoFile("scripts", "entra", "txnwatch-entra.json"));

    /// <summary>
    /// Every string and number in the manifest, with its JSON path (<c>api.appRoles[0].value</c>). The <c>$comment</c>
    /// is prose about the file, not a value; booleans have no verbatim form in a guide or a script.
    /// </summary>
    public static List<(string Path, string Value)> Leaves(JsonElement element, string path = "")
    {
        var leaves = new List<(string, string)>();
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject().Where(p => p.Name != "$comment"))
                {
                    leaves.AddRange(Leaves(property.Value, path.Length == 0 ? property.Name : path + "." + property.Name));
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    leaves.AddRange(Leaves(item, $"{path}[{index++}]"));
                }

                break;
            case JsonValueKind.String:
                leaves.Add((path, element.GetString()!));
                break;
            case JsonValueKind.Number:
                leaves.Add((path, element.GetRawText()));
                break;
            default:
                break;
        }

        return leaves;
    }

    /// <summary>The docs page's SPA redirect URI: <c>https://localhost:{apiPort}{docs.redirectPath}</c>.</summary>
    public static string RedirectUri(JsonElement root) =>
        $"https://localhost:{root.GetProperty("apiPort").GetInt32()}{root.GetProperty("docs").GetProperty("redirectPath").GetString()}";
}
