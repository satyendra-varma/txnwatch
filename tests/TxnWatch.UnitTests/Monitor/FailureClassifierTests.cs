using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TxnWatch.Monitor.Processing;

namespace TxnWatch.UnitTests.Monitor;

public class FailureClassifierTests
{
    private static PostgresException Pg(string sqlState) => new("test", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("08006", "Outage")] // connection failure
    [InlineData("08001", "Outage")] // unable to establish connection
    [InlineData("53300", "Outage")] // too many connections
    [InlineData("53100", "Outage")] // disk full
    [InlineData("57P01", "Outage")] // admin shutdown
    [InlineData("57P03", "Outage")] // cannot connect now (starting up)
    [InlineData("40001", "Outage")] // serialization failure
    [InlineData("40P01", "Outage")] // deadlock
    [InlineData("55P03", "Outage")] // lock not available (lock_timeout)
    [InlineData("57014", "Outage")] // query cancelled (statement_timeout)
    [InlineData("25006", "Outage")] // read-only transaction (connected to a standby after a failover)
    [InlineData("28P01", "Outage")] // invalid password
    [InlineData("28000", "Outage")] // invalid authorization
    [InlineData("3D000", "Outage")] // database does not exist
    [InlineData("42P01", "Outage")] // table does not exist (migrations not applied)
    [InlineData("42703", "Outage")] // column does not exist
    [InlineData("22003", "MessageFailure")] // numeric value out of range: the broken-overflow demo
    [InlineData("22001", "MessageFailure")] // string too long
    [InlineData("22P02", "MessageFailure")] // invalid text representation
    [InlineData("23505", "MessageFailure")] // unique violation
    [InlineData("23503", "MessageFailure")] // foreign key violation
    public void Classify_PostgresError_BySqlStateClass(string sqlState, string kind)
    {
        var expected = Enum.Parse<FailureKind>(kind);

        Assert.Equal(expected, FailureClassifier.Classify(Pg(sqlState)));

        // EF wraps database errors from SaveChanges; the classification looks through the wrapper.
        Assert.Equal(expected, FailureClassifier.Classify(new DbUpdateException("wrapped", Pg(sqlState))));
    }

    [Theory]
    [InlineData("08006", true)]
    [InlineData("53300", true)]
    [InlineData("57P03", true)]
    [InlineData("40001", true)]
    [InlineData("40P01", true)]
    [InlineData("55P03", true)]
    [InlineData("57014", true)] // the server's timeout, like a client-side TimeoutException
    [InlineData("25006", false)] // an outage, but a standby doesn't become the primary in 200 ms
    [InlineData("28P01", false)] // an outage, but retrying in 200 ms won't fix a password
    [InlineData("42P01", false)]
    [InlineData("22003", false)]
    [InlineData("23505", false)]
    public void IsTransient_PostgresError_OnlyForErrorsThatGoAwayOnTheirOwn(string sqlState, bool expected) =>
        Assert.Equal(expected, FailureClassifier.IsTransient(Pg(sqlState)));

    [Fact]
    public void Classify_ConnectionLevelExceptions_AreOutages()
    {
        Assert.Equal(FailureKind.Outage, FailureClassifier.Classify(new TimeoutException()));
        Assert.Equal(FailureKind.Outage, FailureClassifier.Classify(new NpgsqlException("refused", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Equal(FailureKind.Outage, FailureClassifier.Classify(new IOException("connection reset")));

        // Not transient (a missing password won't appear by itself), but still the environment's fault.
        var clientSide = new NpgsqlException("No password has been provided but the backend requires one");
        Assert.False(FailureClassifier.IsTransient(clientSide));
        Assert.Equal(FailureKind.Outage, FailureClassifier.Classify(clientSide));
    }

    [Fact]
    public void Classify_AnythingElse_IsAMessageFailure()
    {
        Assert.Equal(FailureKind.MessageFailure, FailureClassifier.Classify(new InvalidOperationException("bug")));
        Assert.Equal(FailureKind.MessageFailure, FailureClassifier.Classify(new ArgumentException("bad value")));
    }

    [Fact]
    public void Classify_LooksInsideAggregateExceptions()
    {
        var aggregate = new AggregateException(new InvalidOperationException("first"), Pg("08006"));

        Assert.Equal(FailureKind.Outage, FailureClassifier.Classify(aggregate));
    }
}
