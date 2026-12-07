using System.Reflection;
using Microsoft.Extensions.Logging;
using TxnWatch.Api;
using TxnWatch.Generator;
using TxnWatch.Monitor;
using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// The EventId is the stable contract between the code and Splunk (EventName = the method name, EventId = the number).
/// A renamed method breaks every saved search that says EventName=..., so the names the SPL uses are pinned here.
/// </summary>
public class LogEventIdTests
{
    private static readonly BindingFlags AllStatics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public record LogMessage(string Name, int Id);

    public static IReadOnlyList<LogMessage> MessagesOf(Type type) =>
        [.. type.GetMethods(AllStatics)
            .Select(m => (Method: m, Attribute: m.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(x => x.Attribute is not null)
            .Select(x => new LogMessage(x.Method.Name, x.Attribute!.EventId))];

    public static TheoryData<Type> LogClasses() => new() { typeof(GeneratorLog), typeof(MonitorLog), typeof(SplunkLogging), typeof(ApiLog) };

    [Theory]
    [MemberData(nameof(LogClasses))]
    public void TheClassHasLoggerMessages(Type type) => Assert.NotEmpty(MessagesOf(type));

    [Theory]
    [MemberData(nameof(LogClasses))]
    public void EventIds_AreUniqueWithinTheClass(Type type)
    {
        var duplicates = MessagesOf(type).GroupBy(m => m.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(m => m.Name))}");

        Assert.Empty(duplicates);
    }

    [Theory]
    [MemberData(nameof(LogClasses))]
    public void MethodNames_AreUniqueWithinTheClass(Type type)
    {
        var duplicates = MessagesOf(type).GroupBy(m => m.Name).Where(g => g.Count() > 1).Select(g => g.Key);

        Assert.Empty(duplicates);
    }

    [Theory]
    [MemberData(nameof(LogClasses))]
    public void EveryLoggerMessage_HasAPositiveEventId(Type type) => Assert.All(MessagesOf(type), m => Assert.True(m.Id > 0, m.Name));

    [Theory]
    [InlineData(typeof(GeneratorLog), "TransactionProduced", 2000)]
    [InlineData(typeof(MonitorLog), "TransactionProcessed", 3300)]
    [InlineData(typeof(MonitorLog), "AlertRaised", 3301)]
    [InlineData(typeof(MonitorLog), "AlreadyProcessed", 3302)]
    [InlineData(typeof(MonitorLog), "TraceContextMissing", 3305)]
    [InlineData(typeof(MonitorLog), "DeadLettered", 3400)]
    [InlineData(typeof(MonitorLog), "OutagePaused", 3500)]
    [InlineData(typeof(MonitorLog), "OutageResumed", 3502)]
    public void TheEventsTheSplunkAppDependsOn_KeepTheirNameAndId(Type type, string name, int id) =>
        Assert.Contains(new LogMessage(name, id), MessagesOf(type));

    [Theory]
    [InlineData("PartitionsAssigned")]
    [InlineData("PartitionsRevoked")]
    [InlineData("PartitionsLost")]
    public void TheRebalanceEvents_Exist(string name) => Assert.Contains(MessagesOf(typeof(MonitorLog)), m => m.Name == name);

    [Fact]
    public void TheApiEvents_AreInThe4000Range() =>
        Assert.All(MessagesOf(typeof(ApiLog)), m => Assert.InRange(m.Id, 4000, 4999));

    [Fact]
    public void TheSplunkLoggingEvents_AreInThe9000Range()
    {
        var messages = MessagesOf(typeof(SplunkLogging));

        Assert.Contains(new LogMessage("LoggingOn", 9000), messages);
        Assert.Contains(new LogMessage("LoggingOff", 9001), messages);
    }
}
