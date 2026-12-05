namespace TxnWatch.Monitor.Report;

/// <summary>
/// <c>dotnet run --project src/TxnWatch.Monitor -- report</c>: one pass over Kafka and PostgreSQL, printed, with an
/// exit code a script can trust. Never migrates, never commits, never joins the monitor's group.
/// </summary>
internal sealed class ReportCommand(ReportDataSource source, TimeProvider time, TextWriter output)
{
    public const int AllChecksPassed = 0;
    public const int CheckFailed = 4;
    public const int SourceUnavailable = 2;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        ReportInputs inputs;
        try
        {
            inputs = await source.LoadAsync(cancellationToken);
        }
        catch (ReportSourceException ex)
        {
            await output.WriteLineAsync(ex.Message);
            return SourceUnavailable;
        }

        var report = ReportBuilder.Build(inputs);
        ReportPrinter.Print(report, output, time.GetUtcNow());
        return report.AllPassed ? AllChecksPassed : CheckFailed;
    }
}
