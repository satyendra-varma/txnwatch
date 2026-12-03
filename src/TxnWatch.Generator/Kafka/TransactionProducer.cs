using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Generator.Configuration;
using TxnWatch.Kafka;

namespace TxnWatch.Generator.Kafka;

/// <summary>
/// The only place that talks to Kafka. One long-lived producer per process (it is thread-safe and
/// owns connections and buffers). Counts every outcome so shutdown can prove nothing was dropped.
/// </summary>
internal sealed class TransactionProducer : IDisposable
{
    private readonly IProducer<string, TransactionEvent> producer;
    private readonly Lazy<IProducer<string, byte[]>> rawProducer;
    private readonly ILogger<TransactionProducer> logger;
    private readonly IHostApplicationLifetime lifetime;
    private readonly Action<DeliveryReport<string, TransactionEvent>> onDelivery;
    private long produced;
    private long delivered;
    private long failed;

    public TransactionProducer(IOptions<GeneratorOptions> options, ILogger<TransactionProducer> logger, IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.logger = logger;
        this.lifetime = lifetime;
        Topic = options.Value.Topic;
        onDelivery = OnDelivery;

        producer = new ProducerBuilder<string, TransactionEvent>(KafkaProducerSettings.Create(options.Value.BootstrapServers, "txnwatch-generator"))
            .SetValueSerializer(new TransactionEventSerializer())
            .SetErrorHandler(OnError)
            .SetLogHandler(OnLog)
            .Build();

        // Broken-message demos send bytes that aren't a valid TransactionEvent. A dependent producer shares the main
        // producer's client (same connections, same settings: acks=all, idempotence, murmur2), only the value type differs.
        rawProducer = new Lazy<IProducer<string, byte[]>>(() => new DependentProducerBuilder<string, byte[]>(producer.Handle).Build());
    }

    public string Topic { get; }

    public ProducerCounters Counters =>
        new(Interlocked.Read(ref produced), Interlocked.Read(ref delivered), Interlocked.Read(ref failed));

    /// <summary>
    /// Fails fast on misconfiguration, tolerates outages: a missing topic is a config error (stop),
    /// an unreachable broker is transient (the client keeps retrying).
    /// </summary>
    public TopicCheckResult CheckTopic(TimeSpan timeout) => TopicProbe.Check(producer.Handle, Topic, timeout);

    /// <summary>
    /// Hands one transaction to the client without waiting for the broker: the outcome arrives in the
    /// delivery handler. Waits only if the client's local buffer is full (backpressure).
    /// </summary>
    public async ValueTask EnqueueAsync(Transaction transaction, string scenario, CancellationToken cancellationToken)
    {
        var message = CreateMessage(transaction, scenario);

        while (true)
        {
            try
            {
                producer.Produce(Topic, message, onDelivery);
                Interlocked.Increment(ref produced);
                return;
            }
            catch (ProduceException<string, TransactionEvent> ex) when (ex.Error.Code == ErrorCode.Local_QueueFull)
            {
                logger.LocalQueueFull();
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
            catch (ProduceException<string, TransactionEvent> ex)
            {
                Interlocked.Increment(ref failed);
                logger.ProduceFailed(transaction.AccountId, transaction.TransactionId, ex.Error.Code, ex.Error.Reason);
                return;
            }
            catch (KafkaException ex)
            {
                Interlocked.Increment(ref failed);
                logger.ProduceFailed(transaction.AccountId, transaction.TransactionId, ex.Error.Code, ex.Error.Reason);
                return;
            }
        }
    }

    /// <summary>Produces and waits for the broker's acknowledgement. Used by the demo command.</summary>
    public async Task<DeliveryResult<string, TransactionEvent>> ProduceAndConfirmAsync(Transaction transaction, string scenario)
    {
        Interlocked.Increment(ref produced);
        try
        {
            var result = await producer.ProduceAsync(Topic, CreateMessage(transaction, scenario));
            Interlocked.Increment(ref delivered);
            logger.Delivered(transaction.AccountId, transaction.TransactionId, result.Partition.Value, result.Offset.Value, scenario);
            return result;
        }
        catch (ProduceException<string, TransactionEvent> ex)
        {
            Interlocked.Increment(ref failed);
            logger.DeliveryFailed(transaction.AccountId, transaction.TransactionId, ex.Error.Code, ex.Error.Reason, ex.DeliveryResult?.Status);
            throw;
        }
    }

    /// <summary>
    /// Produces bytes as they are (the broken-message demos) with the same key and headers as a real transaction,
    /// and waits for the broker's acknowledgement.
    /// </summary>
    public async Task<DeliveryResult<string, byte[]>> ProduceRawAndConfirmAsync(string accountId, Guid transactionId, byte[] body, string scenario)
    {
        Interlocked.Increment(ref produced);
        try
        {
            var message = new Message<string, byte[]> { Key = accountId, Value = body, Headers = CreateHeaders(scenario) };
            var result = await rawProducer.Value.ProduceAsync(Topic, message);
            Interlocked.Increment(ref delivered);
            logger.Delivered(accountId, transactionId, result.Partition.Value, result.Offset.Value, scenario);
            return result;
        }
        catch (ProduceException<string, byte[]> ex)
        {
            Interlocked.Increment(ref failed);
            logger.DeliveryFailed(accountId, transactionId, ex.Error.Code, ex.Error.Reason, ex.DeliveryResult?.Status);
            throw;
        }
    }

    /// <summary>Blocks until every buffered message is delivered or failed, or the timeout passes.</summary>
    /// <returns>How many messages are still undelivered.</returns>
    public int Flush(TimeSpan timeout) => producer.Flush(timeout);

    public void Dispose()
    {
        // The dependent producer borrows the main client's handle: release it first.
        if (rawProducer.IsValueCreated)
        {
            rawProducer.Value.Dispose();
        }

        producer.Dispose();
    }

    private static Message<string, TransactionEvent> CreateMessage(Transaction transaction, string scenario) => new()
    {
        // The key decides the partition: one account, one partition, in order.
        Key = transaction.AccountId,
        Value = TransactionEventMapper.ToEvent(transaction),
        Headers = CreateHeaders(scenario),

        // Timestamp left unset: Kafka stamps CreateTime (publish time). Event time travels in occurredAt.
    };

    private static Headers CreateHeaders(string scenario) => new Headers()
        .AddString(MessageHeaders.TraceParent, TraceParent.NewRoot())
        .AddString(MessageHeaders.DemoScenario, scenario);

    // Runs on the client's background poll thread.
    private void OnDelivery(DeliveryReport<string, TransactionEvent> report)
    {
        var value = report.Message.Value;
        var scenario = report.Message.Headers.GetLastString(MessageHeaders.DemoScenario) ?? ScenarioNames.None;

        if (report.Error.IsError)
        {
            Interlocked.Increment(ref failed);
            logger.DeliveryFailed(report.Message.Key, value.TransactionId, report.Error.Code, report.Error.Reason, report.Status);
        }
        else
        {
            Interlocked.Increment(ref delivered);
            logger.Delivered(report.Message.Key, value.TransactionId, report.Partition.Value, report.Offset.Value, scenario);
        }
    }

    private void OnError(IProducer<string, TransactionEvent> _, Error error)
    {
        if (error.IsFatal)
        {
            // Fatal (e.g. idempotence sequence broken): this producer instance is unusable. Stop cleanly
            // and let the process supervisor restart us rather than limp on.
            logger.KafkaFatal(error.Code, error.Reason);
            Environment.ExitCode = 3;
            lifetime.StopApplication();
            return;
        }

        // Non-fatal errors (broker down, connection refused) are retried by the client automatically.
        // The level is the decision itself, so it's computed before the call (CA1873).
        var level = KafkaClientLogging.ToLogLevel(error);
        logger.KafkaClientError(level, error.Code, error.Reason);
    }

    private void OnLog(IProducer<string, TransactionEvent> _, LogMessage message)
    {
        var level = KafkaClientLogging.ToLogLevel(message);
        logger.Librdkafka(level, message.Facility, message.Message);
    }
}
