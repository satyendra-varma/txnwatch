using System.Text.RegularExpressions;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// Image tags read from the <c>x-…-image</c> anchors in docker-compose.yml (copied next to this assembly),
/// so the tests always run the versions local dev runs, and a tight disk holds one copy of each image.
/// </summary>
internal static partial class ComposeImages
{
    private static readonly Lazy<string> Compose = new(() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docker-compose.yml")));

    public static string Kafka => Read("kafka");

    public static string Postgres => Read("postgres");

    private static string Read(string name)
    {
        foreach (Match match in ImageAnchor().Matches(Compose.Value))
        {
            if (match.Groups["name"].Value == name)
            {
                return match.Groups["image"].Value;
            }
        }

        throw new InvalidOperationException($"No 'x-{name}-image: &{name}-image <image>' line in docker-compose.yml.");
    }

    [GeneratedRegex(@"^x-(?<name>[a-z]+)-image:\s*&\k<name>-image\s+(?<image>\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex ImageAnchor();
}
