using System.Globalization;
using TxnWatch.Domain;

namespace TxnWatch.Generator.Traffic;

/// <summary>
/// Normal traffic, clean by construction, so that every rule hit in M2 traces back to an injected
/// scenario: cash stays below the structuring band, counterparties are never on the high-risk list,
/// and no account gets more than half the velocity limit within the velocity window.
/// </summary>
internal sealed class BaselineTraffic
{
    /// <summary>
    /// Half the velocity limit of 10. The history is per process, so a restart inside the window starts
    /// from zero; with half the limit, one restart still can't push an account past 10.
    /// </summary>
    public const int MaxPerAccountPerVelocityWindow = 5;

    /// <summary>
    /// Accounts needed per msg/s. A 10-minute window holds at most rate * 600 normal transactions (plus a
    /// small burst allowance) and the accounts offer accounts * 5 slots. 120 per msg/s would just fit;
    /// 240 keeps demand at or below half the slots: rate * 600 &lt;= 0.5 * accounts * 5.
    /// </summary>
    public const int MinimumAccountsPerMessagePerSecond = 240;

    /// <summary>Random picks before <see cref="PickAccountUnderVelocityCap"/> falls back to scanning every account.</summary>
    private const int RandomAttempts = 64;

    /// <summary>Normal cash never reaches the structuring floor ($8,000).</summary>
    public const decimal MaximumCashAmount = 3_000.00m;

    private static readonly (TransactionType Type, int Weight)[] TypeWeights =
    [
        (TransactionType.CardPayment, 45),
        (TransactionType.Transfer, 20),
        (TransactionType.CashWithdrawal, 15),
        (TransactionType.CashDeposit, 12),
        (TransactionType.Wire, 8),
    ];

    private readonly Random random;
    private readonly TimeProvider time;
    private readonly int numberOfAccounts;
    private readonly string currency;
    private readonly IReadOnlyList<string> safeForeignCountries;
    private readonly Dictionary<string, Queue<DateTimeOffset>> recentByAccount = new(StringComparer.Ordinal);

    public BaselineTraffic(Random random, TimeProvider time, int numberOfAccounts, string currency, IEnumerable<string> highRiskCountries)
    {
        this.random = random;
        this.time = time;
        this.numberOfAccounts = numberOfAccounts;
        this.currency = currency;
        safeForeignCountries = [.. CountryPool.Foreign.Except(highRiskCountries, StringComparer.Ordinal)];
    }

    public Transaction Next()
    {
        var now = time.GetUtcNow();
        var accountId = PickAccountUnderVelocityCap(now);
        var type = PickType();

        var (channel, amount, country) = type switch
        {
            TransactionType.CashDeposit => (random.Next(2) == 0 ? Channel.Branch : Channel.Atm, random.NextMoney(20.00m, MaximumCashAmount), CountryPool.Home),
            TransactionType.CashWithdrawal => (Channel.Atm, random.NextMoney(20.00m, 1_000.00m), CountryPool.Home),
            TransactionType.CardPayment => (Channel.Online, random.NextMoney(2.00m, 400.00m), MostlyHome(0.85)),
            TransactionType.Transfer => (Channel.Online, random.NextMoney(10.00m, 5_000.00m), CountryPool.Home),
            TransactionType.Wire => (random.Next(2) == 0 ? Channel.Online : Channel.Branch, random.NextMoney(500.00m, 50_000.00m), MostlyHome(0.5)),
            _ => throw new InvalidOperationException($"Unhandled transaction type {type}."),
        };

        return new Transaction(Guid.CreateVersion7(now), accountId, now, amount, currency, type, channel, country);
    }

    /// <summary>
    /// Picks an account that has fewer than <see cref="MaxPerAccountPerVelocityWindow"/> transactions in
    /// the last 10 minutes and records this one against it. The cap is never exceeded: if every account
    /// is at the cap this throws, and the validator's NumberOfAccounts minimum makes that unreachable.
    /// </summary>
    private string PickAccountUnderVelocityCap(DateTimeOffset now)
    {
        // Fast path: random accounts. With validated settings at most about half the slots are in use,
        // so the first or second attempt almost always succeeds.
        for (var attempt = 0; attempt < RandomAttempts; attempt++)
        {
            var accountId = ScenarioAccountIds.Normal(random.Next(1, numberOfAccounts + 1));
            if (TryRecord(accountId, now))
            {
                return accountId;
            }
        }

        // Fallback: every account once, from a random start, so the only way to fail is that every
        // account really is at the cap.
        var start = random.Next(numberOfAccounts);
        for (var i = 0; i < numberOfAccounts; i++)
        {
            var accountId = ScenarioAccountIds.Normal(((start + i) % numberOfAccounts) + 1);
            if (TryRecord(accountId, now))
            {
                return accountId;
            }
        }

        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"All {numberOfAccounts} accounts already have {MaxPerAccountPerVelocityWindow} transactions in the last 10 minutes. " +
            $"NumberOfAccounts is too small for MessagesPerSecond (the options validator should have rejected this)."));
    }

    private bool TryRecord(string accountId, DateTimeOffset now)
    {
        if (!recentByAccount.TryGetValue(accountId, out var recent))
        {
            recent = new Queue<DateTimeOffset>(MaxPerAccountPerVelocityWindow);
            recentByAccount[accountId] = recent;
        }

        // Drop only timestamps strictly older than the window: one exactly 10 minutes old still counts,
        // so the cap holds whether M2 treats the window boundary as inclusive or exclusive.
        var windowStart = now - AmlThresholds.VelocityWindow;
        while (recent.Count > 0 && recent.Peek() < windowStart)
        {
            recent.Dequeue();
        }

        if (recent.Count >= MaxPerAccountPerVelocityWindow)
        {
            return false;
        }

        recent.Enqueue(now);
        return true;
    }

    private TransactionType PickType()
    {
        var roll = random.Next(100);
        foreach (var (type, weight) in TypeWeights)
        {
            if (roll < weight)
            {
                return type;
            }

            roll -= weight;
        }

        return TransactionType.CardPayment;
    }

    private string MostlyHome(double homeShare) =>
        random.NextDouble() < homeShare ? CountryPool.Home : random.NextItem(safeForeignCountries);
}
