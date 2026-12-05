namespace TxnWatch.Domain;

/// <summary>
/// The AML rule boundaries, in one place. The generator builds its scenarios from these values;
/// the rules in <c>Rules/</c> evaluate against them. Unit tests deliberately assert literal amounts instead of
/// these constants, so changing a threshold here fails a test instead of silently moving both sides.
/// </summary>
public static class AmlThresholds
{
    /// <summary>Large cash: a single cash transaction at or above this amount (inclusive).</summary>
    public const decimal LargeCashMinimum = 10_000.00m;

    /// <summary>Structuring band floor (inclusive).</summary>
    public const decimal StructuringBandFloor = 8_000.00m;

    /// <summary>
    /// Structuring band ceiling (exclusive). Equal to <see cref="LargeCashMinimum"/>, so there is no gap:
    /// $9,999.50 is in the band, $10,000.00 is large cash.
    /// </summary>
    public const decimal StructuringBandCeiling = 10_000.00m;

    /// <summary>Structuring fires at this many in-band cash deposits on one account within the window.</summary>
    public const int StructuringMinimumDeposits = 3;

    public static readonly TimeSpan StructuringWindow = TimeSpan.FromHours(24);

    /// <summary>Velocity fires when an account has MORE than this many transactions within the window.</summary>
    public const int VelocityMaximumTransactions = 10;

    public static readonly TimeSpan VelocityWindow = TimeSpan.FromMinutes(10);
}
