namespace TxnWatch.Generator.Traffic;

internal static class RandomExtensions
{
    /// <summary>
    /// A money amount in whole cents, uniform between the bounds (inclusive). Integer cents times 0.01m
    /// is exact and keeps two decimal places (10.50, not 10.5) on the wire. No double involved.
    /// </summary>
    public static decimal NextMoney(this Random random, decimal min, decimal max)
    {
        var cents = random.NextInt64((long)(min * 100), (long)(max * 100) + 1);
        return cents * 0.01m;
    }

    /// <summary>A whole-dollar amount between the bounds (inclusive), written with two decimal places.</summary>
    public static decimal NextWholeDollars(this Random random, int min, int max) => random.Next(min, max + 1) * 1.00m;

    public static T NextItem<T>(this Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];
}
