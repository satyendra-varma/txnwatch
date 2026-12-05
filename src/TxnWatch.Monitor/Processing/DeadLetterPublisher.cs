using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Configuration;

namespace TxnWatch.Monitor.Processing;

/// <summary>
/// Publishes to the DLQ topic with the solution's one producer configuration (acks=all, idempotence, murmur2) and
/// waits for the broker's acknowledgement: the consumer records the offset only after the dead letter is safely
/// written. A failed publish throws, and the caller treats it as an outage, never as "skip".
/// </summary>
internal sealed class DeadLetterPublisher : IDisposable
{
    /// <summary>
    /// librdkafka's default is 5 minutes, as long as max.poll.interval.ms: a dead broker would stall the consume
    /// loop until the group evicted us. 30 s fails the publish first, and the message waits in outage mode instead.
    /// </summary>
    private const int MessageTimeoutMs = 30_000;

    private readonly IProducer<byte[], byte[]> producer;
    private readonly MonitorOptions options;
    private readonly TimeProvider time;
    private readonly ILogger<DeadLetterPublisher> logger;
    private readonly IHostApplicationLifetime lifetime;

    public DeadLetterPublisher(IOptions<MonitorOptions> options, TimeProvider time, ILogger<DeadLetterPublisher> logger, IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        this.time = time;
        this.logger = logger;
        this.lifetime = lifetime;

        var config = KafkaProducerSettings.Create(this.options.BootstrapServers, $"txnwatch-monitor-dlq-{Environment.ProcessId}");
        config.MessageTimeoutMs = MessageTimeoutMs;

        producer = new ProducerBuilder<byte[], byte[]>(config)
            .SetErrorHandler(OnError)
            .SetLogHandler(OnLog)
            .Build();
    }

    /// <exception cref="KafkaException">The broker didn't acknowledge the dead letter.</exception>
    public async Task<TopicPartitionOffset> PublishAsync(ConsumeResult<byte[], byte[]> failed, DeadLetter letter, CancellationToken cancellationToken)
    {
        var message = DeadLetterMessage.Create(failed, letter, options.GroupId, time.GetUtcNow());
        var result = await producer.ProduceAsync(options.DeadLetterTopic, message, cancellationToken);
        return result.TopicPartitionOffset;
    }

    public void Dispose()
    {
        // Every publish was awaited, so nothing is buffered; Flush is a safety net with a short bound.
        producer.Flush(TimeSpan.FromSeconds(5));
        producer.Dispose();
    }

    private void OnError(IProducer<byte[], byte[]> _, Error error)
    {
        if (error.IsFatal)
        {
            logger.KafkaFatal("dead-letter producer", error.Code, error.Reason);
            Environment.ExitCode = 3;
            lifetime.StopApplication();
            return;
        }

        var level = KafkaClientLogging.ToLogLevel(error);
        logger.KafkaClientError(level, "dead-letter producer", error.Code, error.Reason);
    }

    private void OnLog(IProducer<byte[], byte[]> _, LogMessage message)
    {
        var level = KafkaClientLogging.ToLogLevel(message);
        logger.Librdkafka(level, message.Facility, message.Message);
    }
}
