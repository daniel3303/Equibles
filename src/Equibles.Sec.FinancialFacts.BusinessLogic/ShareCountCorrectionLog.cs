using Equibles.CommonStocks.Data.Models;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The line every writer of a stored count leaves for a new correction. A corrected count moves the market cap without
/// a change the company filed, so the first one under each reason states the figures that prove it. An unproven count
/// takes the stored one away (<see cref="UnprovenShareCount"/>), so it leaves a line when that begins and when it ends.
/// </summary>
public static class ShareCountCorrectionLog
{
    /// <param name="sharesBefore">The count stored until this write.</param>
    /// <param name="sharesAfter">The count this write stores, or 0 when it clears the count.</param>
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
        if (sharesAfter == 0)
        {
            var cleared = await sharesProvider.GetCurrentSharesEvidence(stock, cancellationToken);
            if (cleared?.Unproven is { } unproven)
                logger.LogWarning(
                    "Share count of {Ticker} (CIK {Cik}) is unproven since filing {Accession}, last corrected for "
                        + "{Reason} at {ProvenAsOf}: {SharesBefore} before, none after; cover page {CoverShares}, moved "
                        + "{MovedShares} by that proof",
                    stock.Presentation?.Listing?.Ticker,
                    stock.Cik,
                    cleared.AccessionNumber,
                    unproven.Reason,
                    unproven.ProvenAsOf,
                    sharesBefore,
                    unproven.CoverShares,
                    unproven.MovedShares
                );
            return;
        }
        if (
            sharesBefore == 0
            && await sharesProvider.GetSharesEvidenceBeforeNewestReport(stock, cancellationToken)
                is { Unproven: { } ended }
        )
        {
            var stated = await sharesProvider.GetCurrentSharesEvidence(stock, cancellationToken);
            logger.LogWarning(
                "Share count of {Ticker} (CIK {Cik}) is known again by filing {Accession}: {SharesAfter}, corrected for "
                    + "{Reason}; unproven before for {UnprovenReason}, last proven at {ProvenAsOf}",
                stock.Presentation?.Listing?.Ticker,
                stock.Cik,
                stated?.AccessionNumber,
                sharesAfter,
                stated?.Correction?.Reason,
                ended.Reason,
                ended.ProvenAsOf
            );
            return;
        }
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
