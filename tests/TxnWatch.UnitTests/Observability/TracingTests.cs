using System.Diagnostics;
using System.Globalization;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using TxnWatch.Kafka;
using TxnWatch.Monitor.Processing;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>One TraceId from the generator's publish span to the monitor's process span, and into every log line.</summary>
public class TracingTests
{
    [Fact]
    public void ProducerThenConsumer_ShareTheTraceId_AndTheConsumerIsAChildOfTheProducersSpan()
    {
        TxnWatchTracing.EnsureListening();
        var headers = new Headers();

        string producerSpan;
        string producerTrace;
        using (var producer = TxnWatchTracing.Source.StartActivity("publish transactions", ActivityKind.Producer))
        {
            Assert.NotNull(producer);
            producerSpan = producer.SpanId.ToHexString();
            producerTrace = producer.TraceId.ToHexString();
            Assert.True(TraceContext.Inject(producer, headers));
        }

        Assert.True(TraceContext.TryExtract(headers, out var parent));
        using var consumer = TxnWatchTracing.Source.StartActivity("process transactions", ActivityKind.Consumer, parent);

        Assert.NotNull(consumer);
        Assert.Equal(producerTrace, consumer.TraceId.ToHexString());
        Assert.Equal(producerSpan, consumer.ParentSpanId.ToHexString());
        Assert.NotEqual(producerSpan, consumer.SpanId.ToHexString());
        Assert.True(consumer.Recorded);
        Assert.EndsWith("-01", consumer.Id, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePublishedTraceparent_EndsWithTheSampledFlag()
    {
        TxnWatchTracing.EnsureListening();
        var headers = new Headers();

        using (var producer = TxnWatchTracing.Source.StartActivity("publish transactions", ActivityKind.Producer))
        {
            TraceContext.Inject(producer, headers);
        }

        Assert.Matches("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$", headers.GetLastString("traceparent"));
    }

    [Fact]
    public void EnsureListening_CalledTwice_StillGivesActivities()
    {
        TxnWatchTracing.EnsureListening();
        TxnWatchTracing.EnsureListening();

        using var activity = TxnWatchTracing.Source.StartActivity("x");

        Assert.NotNull(activity);
    }

    [Fact]
    public void AMessageWithoutAValidTraceparent_StartsANewRootTrace()
    {
        TxnWatchTracing.EnsureListening();
        var headers = new Headers().AddString("traceparent", "garbage");

        Assert.False(TraceContext.TryExtract(headers, out var parent));
        using var activity = TxnWatchTracing.Source.StartActivity("process transactions", ActivityKind.Consumer, parent);

        Assert.NotNull(activity);
        Assert.Equal(default, activity.ParentSpanId);
        Assert.NotEqual(default, activity.TraceId);
    }

    [Fact]
    public void ALogWrittenWhileAnActivityIsCurrent_CarriesThatActivitysTraceAndSpanIds()
    {
        TxnWatchTracing.EnsureListening();
        using var pipeline = new MelPipeline();

        using var activity = TxnWatchTracing.Source.StartActivity("process transactions", ActivityKind.Consumer);
        Assert.NotNull(activity);
        pipeline.Write(LogLevel.Information, "inside {Thing}", "span");

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Equal(activity.TraceId, logEvent.TraceId);
        Assert.Equal(activity.SpanId, logEvent.SpanId);
    }

    [Fact]
    public void ALogWrittenWithNoActivity_HasNoTraceId()
    {
        Assert.Null(Activity.Current);
        using var pipeline = new MelPipeline();

        pipeline.Write(LogLevel.Information, "outside");

        Assert.Null(Assert.Single(pipeline.Sink.Events).TraceId);
    }

    [Fact]
    public void TheMessageScope_HasNoTraceIdKey_BecauseSerilogTakesItFromTheActivity()
    {
        var scope = MessageLogScope.Create(1, 2, "ACC-000042", Guid.NewGuid(), "4bf92f3577b34da6a3ce929d0e0e4736");

        Assert.DoesNotContain(scope, p => p.Key.Equals("TraceId", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(scope, p => p.Key.Equals("SpanId", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["Partition", "Offset", "AccountId", "TransactionId", "MessageContext"], scope.Select(p => p.Key));
    }

    [Fact]
    public void TheMessageContextSuffix_ContainsThePassedTraceId()
    {
        var id = Guid.Parse("7d0c5a4e-0b0a-4f55-9c47-5c8f0a3f2e11");

        var scope = MessageLogScope.Create(2, 17, "ACC-000042", id, "4bf92f3577b34da6a3ce929d0e0e4736");

        var context = (string)scope.Single(p => p.Key == "MessageContext").Value!;
        Assert.Equal($" [p2@17 ACC-000042 tx {id} trace 4bf92f3577b34da6a3ce929d0e0e4736]", context);
    }

    [Fact]
    public void TheMessageContextSuffix_OmitsWhatIsNotThere()
    {
        var scope = MessageLogScope.Create(0, 5, null, null, null);

        Assert.Equal(" [p0@5]", (string)scope.Single(p => p.Key == "MessageContext").Value!);
    }

    [Fact]
    public void ALogInsideTheMessageScopeAndTheActivity_HasTheTraceIdOnceAsAFirstClassField()
    {
        TxnWatchTracing.EnsureListening();
        using var pipeline = new MelPipeline();

        using var activity = TxnWatchTracing.Source.StartActivity("process transactions", ActivityKind.Consumer);
        Assert.NotNull(activity);
        using (pipeline.Logger.BeginScope(MessageLogScope.Create(0, 1, "ACC-000042", null, activity.TraceId.ToHexString())))
        {
            pipeline.Write(LogLevel.Information, "hello");
        }

        var logEvent = Assert.Single(pipeline.Sink.Events);
        Assert.Equal(activity.TraceId, logEvent.TraceId);
        Assert.False(logEvent.Properties.ContainsKey("TraceId"));
        Assert.Contains(activity.TraceId.ToHexString(), ((ScalarValue)logEvent.Properties["MessageContext"]).Value as string, StringComparison.Ordinal);
    }
}
