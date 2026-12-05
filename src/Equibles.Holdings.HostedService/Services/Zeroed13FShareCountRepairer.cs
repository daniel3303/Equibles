using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Recovers the share count of 13F rows filed with a zero <c>sshPrnamt</c> beside a positive
/// value: some filers' software leaves the share column at zero and states the count only in the
/// voting-authority columns. Stored as filed, such a position holds no shares, so it drops out of
/// the filer's book and the quarter reads as selling every position it filed that way.
/// </summary>
/// <remarks>
/// Each row vouches for itself: its voting-authority total at the quarter price must reproduce its
/// filed value within the band a filer's own mark and the stored close share. An unpriced row, an
/// option leg or a principal amount keeps its filed figures.
/// </remarks>
internal static class Zeroed13FShareCountRepairer
{
    /// <summary>
    /// Sets the voting-authority total as the share count of every vouched row and re-derives it
    /// through <paramref name="revalue"/>. Returns the number of rows repaired.
    /// </summary>
    internal static int Repair(
        List<BufferedHoldingRow> rows,
        Func<InstitutionalHolding, decimal?> filingBasisPrice,
        Action<BufferedHoldingRow> revalue
    )
    {
        var recovered = rows.Select(row =>
                (Row: row, Shares: RecoveredShares(row, filingBasisPrice))
            )
            .Where(candidate => candidate.Shares != null)
            .ToList();
        foreach (var (row, shares) in recovered)
        {
            row.Holding.Shares = shares.Value;
            row.ManagerEntry.Shares = shares.Value;
            revalue(row);
        }
        return recovered.Count;
    }

    private static long? RecoveredShares(
        BufferedHoldingRow row,
        Func<InstitutionalHolding, decimal?> filingBasisPrice
    )
    {
        var holding = row.Holding;
        if (
            holding.ShareType != ShareType.Shares
            || holding.OptionType != null
            || holding.Shares != 0
            || row.ReportedValue <= 0
        )
            return null;

        // Filer-controlled columns: summed as decimals so three large figures cannot wrap.
        var votingTotal =
            (decimal)holding.VotingAuthSole + holding.VotingAuthShared + holding.VotingAuthNone;
        if (
            votingTotal <= 0
            || votingTotal > long.MaxValue
            || filingBasisPrice(holding) is not { } price
            || price <= 0
        )
            return null;

        // A filer still on the other value unit (thousands after 2023, dollars before) fits the
        // price under that unit; the derivation that follows publishes the right figure either way.
        var filedDollars = FiledValueScale.ToDollars(row.ReportedValue, holding.FilingDate);
        var otherUnitDollars =
            holding.FilingDate < FiledValueScale.WholeDollarEffectiveDate
                ? row.ReportedValue
                : row.ReportedValue * 1000m;
        var vouched =
            QuarterAveragePriceCalculator.AgreesWithFiledPrice(price, filedDollars / votingTotal)
            || QuarterAveragePriceCalculator.AgreesWithFiledPrice(
                price,
                otherUnitDollars / votingTotal
            );
        return vouched ? (long)votingTotal : null;
    }
}
