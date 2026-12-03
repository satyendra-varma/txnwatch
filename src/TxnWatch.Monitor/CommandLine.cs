namespace TxnWatch.Monitor;

/// <summary>
/// "report [--Config:Key value ...]" runs the one-shot report; anything else is the long-running monitor.
/// Same split as the generator's "demo": arguments starting with a dash go to the configuration system.
/// </summary>
internal sealed record CommandLine(bool IsReport, IReadOnlyList<string> UnexpectedArguments, string[] HostArguments)
{
    public static CommandLine Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || !string.Equals(args[0], "report", StringComparison.OrdinalIgnoreCase))
        {
            return new CommandLine(false, [], args);
        }

        var unexpected = args.Skip(1).TakeWhile(a => !a.StartsWith('-')).ToList();
        var hostArguments = args.Skip(1 + unexpected.Count).ToArray();
        return new CommandLine(true, unexpected, hostArguments);
    }
}
