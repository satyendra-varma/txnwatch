using TxnWatch.Contracts;
using TxnWatch.Domain;
using TxnWatch.Generator.Kafka;
using TxnWatch.UnitTests.Support;

namespace TxnWatch.UnitTests.Generator;

public class TransactionEventMapperTests
{
    public static TheoryData<TransactionType> AllTypes() => [.. Enum.GetValues<TransactionType>()];

    public static TheoryData<Channel> AllChannels() => [.. Enum.GetValues<Channel>()];

    [Theory]
    [MemberData(nameof(AllTypes))]
    public void MapType_EveryDomainType_MapsToSameNamedWireType(TransactionType type) =>
        Assert.Equal(type.ToString(), TransactionEventMapper.Map(type).ToString());

    [Theory]
    [MemberData(nameof(AllChannels))]
    public void MapChannel_EveryDomainChannel_MapsToSameNamedWireChannel(Channel channel) =>
        Assert.Equal(channel.ToString(), TransactionEventMapper.Map(channel).ToString());

    [Fact]
    public void MapChannel_Atm_MapsToAtmMember() =>
        Assert.Equal(TransactionEventChannel.Atm, TransactionEventMapper.Map(Channel.Atm));

    [Fact]
    public void Map_EnumCounts_AreInSyncBetweenDomainAndContracts()
    {
        Assert.Equal(Enum.GetValues<TransactionType>().Length, Enum.GetValues<TransactionEventType>().Length);
        Assert.Equal(Enum.GetValues<Channel>().Length, Enum.GetValues<TransactionEventChannel>().Length);
    }

    [Fact]
    public void Map_UndefinedValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TransactionEventMapper.Map((TransactionType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransactionEventMapper.Map((Channel)99));
    }

    [Fact]
    public void ToEvent_AnyTransaction_CopiesEveryFieldAndSetsSchemaVersionOne()
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var tx = new Transaction(id, "ACC-000007", at, 1234.56m, "CAD", TransactionType.Wire, Channel.Atm, "IR");

        var e = TransactionEventMapper.ToEvent(tx);

        Assert.Equal(1, e.SchemaVersion);
        Assert.Equal(id, e.TransactionId);
        Assert.Equal("ACC-000007", e.AccountId);
        Assert.Equal(at, e.OccurredAt);
        Assert.Equal(1234.56m, e.Amount);
        Assert.Equal("CAD", e.Currency);
        Assert.Equal(TransactionEventType.Wire, e.Type);
        Assert.Equal(TransactionEventChannel.Atm, e.Channel);
        Assert.Equal("IR", e.CounterpartyCountry);
    }

    [Fact]
    public void ToEvent_Null_Throws() =>
        Assert.Throws<ArgumentNullException>(() => TransactionEventMapper.ToEvent(null!));
}
