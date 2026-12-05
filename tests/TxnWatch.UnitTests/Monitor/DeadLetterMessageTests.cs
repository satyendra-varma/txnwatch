using System.Globalization;
using System.Text;
using Confluent.Kafka;
using TxnWatch.Contracts;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Monitor;

public class DeadLetterMessageTests
{
    private static readonly DateTimeOffset FailedAt = new(2026, 12, 2, 10, 15, 30, 123, TimeSpan.Zero);

    private static ConsumeResult<byte[], byte[]> Failed(Headers? headers = null) => new()
    {
        Topic = "transactions",
        Partition = new Partition(2),
        Offset = new Offset(41),
        Message = new Message<byte[], byte[]>
        {
            Key = Encoding.UTF8.GetBytes("DEMO-ABC"),
            Value = [0x7B, 0x22, 0xFF, 0x00], // not even UTF-8: must survive untouched
            Headers = headers ?? [],
        },
    };

    private static readonly DeadLetter Letter = new(DeadLetterReasons.ProcessingFailed, "22003: numeric field overflow", "Npgsql.PostgresException", 3);

    [Fact]
    public void Create_KeepsKeyAndValueBytes()
    {
        var failed = Failed();

        var message = DeadLetterMessage.Create(failed, Letter, "aml-monitor", FailedAt);

        Assert.Equal(failed.Message.Key, message.Key);
        Assert.Equal(failed.Message.Value, message.Value);
    }

    [Fact]
    public void Create_AddsEveryDeadLetterHeaderOnce()
    {
        var headers = DeadLetterMessage.Create(Failed(), Letter, "aml-monitor", FailedAt).Headers;

        foreach (var name in DeadLetterHeaders.All)
        {
            Assert.Single(headers, h => h.Key == name);
        }

        Assert.Equal(DeadLetterReasons.ProcessingFailed, headers.GetLastString(DeadLetterHeaders.ErrorType));
        Assert.Equal("22003: numeric field overflow", headers.GetLastString(DeadLetterHeaders.ErrorMessage));
        Assert.Equal("Npgsql.PostgresException", headers.GetLastString(DeadLetterHeaders.ExceptionType));
        Assert.Equal("transactions", headers.GetLastString(DeadLetterHeaders.OriginalTopic));
        Assert.Equal("2", headers.GetLastString(DeadLetterHeaders.OriginalPartition));
        Assert.Equal("41", headers.GetLastString(DeadLetterHeaders.OriginalOffset));
        Assert.Equal("3", headers.GetLastString(DeadLetterHeaders.Attempts));
        Assert.Equal("aml-monitor", headers.GetLastString(DeadLetterHeaders.ConsumerGroup));
    }

    [Fact]
    public void Create_FailedAt_IsRoundTrippableUtc()
    {
        var headers = DeadLetterMessage.Create(Failed(), Letter, "aml-monitor", FailedAt.ToOffset(TimeSpan.FromHours(-5))).Headers;

        var text = headers.GetLastString(DeadLetterHeaders.FailedAt);

        Assert.Equal("2026-12-02T10:15:30.1230000Z", text);
        Assert.Equal(FailedAt, DateTimeOffset.Parse(text!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Create_OriginalHeaders_ComeFirstByteForByteAndInOrder()
    {
        var original = new Headers
        {
            { MessageHeaders.TraceParent, Encoding.UTF8.GetBytes("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01") },
            { MessageHeaders.DemoScenario, Encoding.UTF8.GetBytes("broken-overflow") },
            { "x-binary", [0x00, 0xFF] },
        };

        var headers = DeadLetterMessage.Create(Failed(original), Letter, "aml-monitor", FailedAt).Headers;

        Assert.Equal(original.Count + DeadLetterHeaders.All.Count, headers.Count);
        for (var i = 0; i < original.Count; i++)
        {
            Assert.Equal(original[i].Key, headers[i].Key);
            Assert.Equal(original[i].GetValueBytes(), headers[i].GetValueBytes());
        }
    }

    [Fact]
    public void Create_NoExceptionType_WritesEmptyHeader()
    {
        var letter = new DeadLetter(DeadLetterReasons.UnsupportedSchemaVersion, "schemaVersion 99 is not supported", null, 1);

        var headers = DeadLetterMessage.Create(Failed(), letter, "aml-monitor", FailedAt).Headers;

        Assert.Equal(string.Empty, headers.GetLastString(DeadLetterHeaders.ExceptionType));
        Assert.Equal("1", headers.GetLastString(DeadLetterHeaders.Attempts));
    }

    [Fact]
    public void Create_LongErrorMessage_IsTruncated()
    {
        var letter = Letter with { ErrorMessage = new string('x', 5_000) };

        var headers = DeadLetterMessage.Create(Failed(), letter, "aml-monitor", FailedAt).Headers;

        var text = headers.GetLastString(DeadLetterHeaders.ErrorMessage)!;
        Assert.Equal(DeadLetterMessage.MaxErrorMessageLength, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_DoesNotSetTimestamp_SoTheDlqRecordIsStampedWhenItFailed()
    {
        var message = DeadLetterMessage.Create(Failed(), Letter, "aml-monitor", FailedAt);

        Assert.Equal(Timestamp.Default, message.Timestamp);
    }
}
