using Equibles.InsiderTrading.Data.Models;

namespace Equibles.UnitTests.InsiderTrading.Holdings;

internal static class TestRowExtensions
{
    /// <summary>The balance follows an open-market purchase of this many shares.</summary>
    public static InsiderTransaction Bought(this InsiderTransaction row, long shares) =>
        Trade(row, shares, TransactionCode.Purchase, AcquiredDisposed.Acquired);

    public static InsiderTransaction Sold(this InsiderTransaction row, long shares) =>
        Trade(row, shares, TransactionCode.Sale, AcquiredDisposed.Disposed);

    private static InsiderTransaction Trade(
        InsiderTransaction row,
        long shares,
        TransactionCode code,
        AcquiredDisposed side
    )
    {
        row.Shares = shares;
        row.TransactionCode = code;
        row.AcquiredDisposed = side;
        return row;
    }
}
