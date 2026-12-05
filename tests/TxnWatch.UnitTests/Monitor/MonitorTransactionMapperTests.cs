using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Monitor;

/// <summary>The monitor's wire-to-domain mapper: every wire member maps, to the member of the same name.</summary>
public class MonitorTransactionMapperTests
{
    public static TheoryData<TransactionEventType> AllWireTypes() => [.. Enum.GetValues<TransactionEventType>()];

    public static TheoryData<TransactionEventChannel> AllWireChannels() => [.. Enum.GetValues<TransactionEventChannel>()];

    [Theory]
    [MemberData(nameof(AllWireTypes))]
    public void MapType_EveryWireType_MapsToSameNamedDomainType(TransactionEventType type) =>
        Assert.Equal(type.ToString(), TransactionMapper.Map(type).ToString());

    [Theory]
    [MemberData(nameof(AllWireChannels))]
    public void MapChannel_EveryWireChannel_MapsToSameNamedDomainChannel(TransactionEventChannel channel) =>
        Assert.Equal(channel.ToString(), TransactionMapper.Map(channel).ToString());

    [Fact]
    public void Map_UndefinedValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TransactionMapper.Map((TransactionEventType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransactionMapper.Map((TransactionEventChannel)99));
    }

    [Fact]
    public void ToDomain_ValidEvent_CopiesEveryField()
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var e = new TransactionEvent
        {
            SchemaVersion = 1,
            TransactionId = id,
            AccountId = "ACC-000007",
            OccurredAt = at,
            Amount = 1234.56m,
            Currency = "CAD",
            Type = TransactionEventType.Wire,
            Channel = TransactionEventChannel.Online,
            CounterpartyCountry = "IR",
        };

        var t = TransactionMapper.ToDomain(e);

        Assert.Equal(new Transaction(id, "ACC-000007", at, 1234.56m, "CAD", TransactionType.Wire, Channel.Online, "IR"), t);
    }

    [Fact]
    public void ToDomain_InvariantBroken_ThrowsArgumentException()
    {
        var e = new TransactionEvent
        {
            SchemaVersion = 1,
            TransactionId = Guid.CreateVersion7(),
            AccountId = "ACC-000007",
            OccurredAt = DateTimeOffset.UnixEpoch,
            Amount = -1m,
            Currency = "CAD",
            Type = TransactionEventType.Wire,
            Channel = TransactionEventChannel.Online,
            CounterpartyCountry = "IR",
        };

        Assert.ThrowsAny<ArgumentException>(() => TransactionMapper.ToDomain(e));
    }
}
