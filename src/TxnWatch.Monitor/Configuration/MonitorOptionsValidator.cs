using Microsoft.Extensions.Options;

namespace TxnWatch.Monitor.Configuration;

/// <summary>Fails startup on configuration that is wrong or that the Kafka client would reject later.</summary>
internal sealed class MonitorOptionsValidator : IValidateOptions<MonitorOptions>
{
    /// <summary>Host shutdown timeout: finishing the current message, committing and leaving the group fit inside it.</summary>
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The consumer's max.poll.interval.ms. A classic session timeout above it is rejected by librdkafka.</summary>
    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromMinutes(5);

    public ValidateOptionsResult Validate(string? name, MonitorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        Required(options.BootstrapServers, "BootstrapServers", failures);
        Required(options.Topic, "Topic", failures);
        Required(options.DeadLetterTopic, "DeadLetterTopic", failures);
        Required(options.GroupId, "GroupId", failures);

        if (string.Equals(options.Topic, options.DeadLetterTopic, StringComparison.Ordinal))
        {
            failures.Add("DeadLetterTopic must differ from Topic: the monitor would consume its own dead letters.");
        }

        if (!Enum.IsDefined(options.GroupProtocol))
        {
            failures.Add("GroupProtocol must be Consumer or Classic.");
        }

        if (options.SessionTimeout is { } session)
        {
            if (options.GroupProtocol == MonitorGroupProtocol.Consumer)
            {
                failures.Add("SessionTimeout applies to the Classic protocol only. With the Consumer protocol (KIP-848) the broker's group.consumer.session.timeout.ms decides.");
            }
            else if (session < TimeSpan.FromSeconds(6) || session > MaxPollInterval)
            {
                failures.Add("SessionTimeout must be between 6 seconds (the broker's group.min.session.timeout.ms) and 5 minutes (max.poll.interval.ms).");
            }
        }

        if (options.GroupInstanceId is not null && string.IsNullOrWhiteSpace(options.GroupInstanceId))
        {
            failures.Add("GroupInstanceId must be omitted or non-empty.");
        }

        if (options.HighRiskCountries.Count == 0)
        {
            failures.Add("HighRiskCountries must list at least one ISO 3166-1 alpha-2 code.");
        }

        foreach (var code in options.HighRiskCountries.Where(c => c is null || c.Length != 2 || !c.All(char.IsAsciiLetterUpper)))
        {
            failures.Add($"HighRiskCountries entry '{code}' is not a 2-letter uppercase ISO 3166-1 alpha-2 code.");
        }

        if (options.MaxProcessingAttempts is < 1 or > 10)
        {
            failures.Add("MaxProcessingAttempts must be between 1 and 10.");
        }

        if (options.OutageInitialBackoff <= TimeSpan.Zero || options.OutageMaxBackoff < options.OutageInitialBackoff || options.OutageMaxBackoff > TimeSpan.FromMinutes(5))
        {
            failures.Add("OutageInitialBackoff must be positive, and OutageMaxBackoff at least OutageInitialBackoff and at most 5 minutes.");
        }

        if (options.StatsInterval < TimeSpan.FromSeconds(1))
        {
            failures.Add("StatsInterval must be at least one second.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Required(string? value, string setting, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            failures.Add($"{setting} is required.");
        }
    }
}
