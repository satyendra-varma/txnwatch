using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace TxnWatch.Kafka;

/// <summary>
/// How librdkafka's own log lines and client errors map onto <see cref="ILogger"/> levels, the same way
/// for every producer and consumer in the solution.
/// </summary>
public static class KafkaClientLogging
{
    /// <summary>librdkafka syslog level to a .NET log level.</summary>
    public static LogLevel ToLogLevel(LogMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var level = message.Level switch
        {
            SyslogLevel.Emergency or SyslogLevel.Alert or SyslogLevel.Critical => LogLevel.Critical,
            SyslogLevel.Error => LogLevel.Error,
            SyslogLevel.Warning => LogLevel.Warning,
            SyslogLevel.Notice or SyslogLevel.Info => LogLevel.Information,
            _ => LogLevel.Debug,
        };

        // Connection failures already arrive through the error handler; keep librdkafka's own copy quieter.
        return level == LogLevel.Error && message.Facility == "FAIL" ? LogLevel.Debug : level;
    }

    /// <summary>
    /// Level for a non-fatal client error. These are retried by the client itself; "all brokers down" and
    /// transport errors are the ones an operator needs to see.
    /// </summary>
    public static LogLevel ToLogLevel(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code is ErrorCode.Local_AllBrokersDown or ErrorCode.Local_Transport ? LogLevel.Error : LogLevel.Warning;
    }
}
