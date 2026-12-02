using System.Text;
using Confluent.Kafka;

namespace TxnWatch.Kafka;

/// <summary>Kafka headers are name + raw bytes; every header this solution writes is UTF-8 text.</summary>
public static class HeaderExtensions
{
    /// <summary>The last value for <paramref name="name"/> as UTF-8 text, or null if the header is absent.</summary>
    public static string? GetLastString(this Headers? headers, string name) =>
        headers is not null && headers.TryGetLastBytes(name, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

    public static Headers AddString(this Headers headers, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(value);
        headers.Add(name, Encoding.UTF8.GetBytes(value));
        return headers;
    }
}
