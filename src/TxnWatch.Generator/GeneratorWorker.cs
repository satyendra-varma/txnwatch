using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TxnWatch.Contracts;
using TxnWatch.Generator.Configuration;
using TxnWatch.Generator.Kafka;
using TxnWatch.Generator.Traffic;
using TxnWatch.Kafka;

namespace TxnWatch.Generator;

/// <summary>
/// The producer loop: a 100 ms tick, a token budget for the configured rate, flush on shutdown.
/// No mediator or pipeline: there is no request to dispatch, just a loop.
/// </summary>
internal sealed class GeneratorWorker(
    TransactionProducer producer,
    TrafficSource traffic,
    IOptions<GeneratorOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<GeneratorWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The topic check blocks for up to 5 s; don't hold up host startup.
        await Task.Yield();

        var o = options.Value;
        logger.Starting(o.MessagesPerSecond, o.NumberOfAccounts, o.Topic, o.BootstrapServers, o.RandomSeed);

        if (!TopicIsUsable(o))
        {
            return;
        }

        try
        {
            await ProduceUntilStoppedAsync(o, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Ctrl+C / SIGTERM: fall through to the flush.
        }
        finally
        {
            FlushOnShutdown(o.FlushTimeout);
        }
    }

    private bool TopicIsUsable(GeneratorOptions o)
    {
        var check = producer.CheckTopic(TimeSpan.FromSeconds(5));
        switch (check.Status)
        {
            case TopicStatus.Exists:
                logger.TopicReady(o.Topic, check.PartitionCount);
                return true;
            case TopicStatus.Missing:
                logger.TopicMissing(o.Topic);
                Environment.ExitCode = 2;
                lifetime.StopApplication();
                return false;
            case TopicStatus.BrokerUnreachable:
                logger.BrokerUnreachableAtStartup(o.BootstrapServers, check.Reason);
                return true;
            default:
                logger.TopicCheckFailed(o.Topic, check.Reason);
                return true;
        }
    }

    private async Task ProduceUntilStoppedAsync(GeneratorOptions o, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        var budget = 0.0;
        var maxBudget = Math.Max(o.MessagesPerSecond, 1) + 1; // at most ~1 s of catch-up after a stall
        var lastTick = time.GetTimestamp();
        var nextStats = time.GetUtcNow() + o.StatsInterval;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = time.GetTimestamp();
            budget = Math.Min(budget + (time.GetElapsedTime(lastTick, now).TotalSeconds * o.MessagesPerSecond), maxBudget);
            lastTick = now;

            while (budget >= 1)
            {
                var batch = traffic.Next();
                if (batch.Scenario != ScenarioNames.None)
                {
                    logger.ScenarioInjected(batch.Scenario, batch.AccountId, batch.Transactions.Count);
                }

                foreach (var transaction in batch.Transactions)
                {
                    await producer.EnqueueAsync(transaction, batch.Scenario, stoppingToken);
                }

                // A burst (velocity = 11 messages) can drive the budget negative; the loop then pauses
                // until the average rate is back on target.
                budget -= batch.Transactions.Count;
            }

            if (time.GetUtcNow() >= nextStats)
            {
                var c = producer.Counters;
                logger.Stats(c.Produced, c.Delivered, c.Failed, c.InFlight);
                nextStats = time.GetUtcNow() + o.StatsInterval;
            }
        }
    }

    private void FlushOnShutdown(TimeSpan timeout)
    {
        logger.Flushing(producer.Counters.InFlight, timeout);
        var undelivered = producer.Flush(timeout);

        var c = producer.Counters;
        logger.Flushed(c.Produced, c.Delivered, c.Failed, undelivered);
        if (undelivered > 0)
        {
            logger.FlushIncomplete(undelivered);
        }
    }
}
