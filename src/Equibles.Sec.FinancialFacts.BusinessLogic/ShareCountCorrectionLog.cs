using Equibles.CommonStocks.Data.Models;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The line every writer of a stored count leaves for a new correction. A corrected count moves the market cap without
/// a change the company filed, so the first one under each reason states the figures that prove it.
/// </summary>
public static class ShareCountCorrectionLog
{
    /// <param name="sharesBefore">The count stored until this write.</param>
    /// <param name="sharesAfter">The count this write stores.</param>
    public static async Task LogNewCorrection(
        this ISharesOutstandingProvider sharesProvider,
        ILogger logger,
        EquityIssuer stock,
        long sharesBefore,
        long sharesAfter,
        CancellationToken cancellationToken = default
    )
    {
        if (sharesAfter == sharesBefore)
            return;
        var count = await sharesProvider.GetNewlyCorrectedShares(
            stock,
            sharesBefore,
            cancellationToken
        );
        if (count?.Correction is not { } correction || count.Shares != sharesAfter)
            return;
        logger.LogWarning(
            "Share count of {Ticker} (CIK {Cik}) corrected for {Reason} by filing {Accession}: {SharesBefore} before, "
                + "{SharesAfter} after; cover page {CoverShares}, moved {MovedShares}, issued {IssuedShares}, basic "
                + "average {BasicAverage}",
            stock.Presentation?.Listing?.Ticker,
            stock.Cik,
            correction.Reason,
            count.AccessionNumber,
            sharesBefore,
            count.Shares,
            correction.CoverShares,
            correction.MovedShares,
            correction.IssuedShares,
            correction.BasicAverage
        );
    }
}
