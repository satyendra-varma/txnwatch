namespace TxnWatch.Generator.Demo;

/// <summary>
/// Splits "demo &lt;scenario&gt; [--Config:Key value ...]" into the demo's own arguments and the ones
/// meant for the configuration system. Anything else is a normal run.
/// </summary>
internal sealed record CommandLine(bool IsDemo, IReadOnlyList<string> DemoArguments, string[] HostArguments)
{
    public static CommandLine Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || !string.Equals(args[0], "demo", StringComparison.OrdinalIgnoreCase))
        {
            return new CommandLine(false, [], args);
        }

        var demoArguments = args.Skip(1).TakeWhile(a => !a.StartsWith('-')).ToList();
        var hostArguments = args.Skip(1 + demoArguments.Count).ToArray();
        return new CommandLine(true, demoArguments, hostArguments);
    }
}
