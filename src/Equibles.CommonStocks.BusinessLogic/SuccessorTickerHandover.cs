using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic;

/// <summary>
/// The day SEC's ticker directory first listed an issuer's US presentation ticker under its current
/// CIK after a CIK now attached to it as a secondary had listed it earlier: the handover a successor
/// adoption continued the issuer across. Evidence dated before it describes the predecessor's security.
/// The successor's earliest span wins, so a predecessor span that reappears after it moves nothing.
/// </summary>
public static class SuccessorTickerHandover
{
    public static async Task<Dictionary<Guid, DateOnly>> Read(
        DbContext db,
        IEnumerable<EquityIssuer> issuers,
        CancellationToken cancellationToken = default
    )
    {
        var candidates = issuers
            .Where(issuer =>
                issuer.SecondaryCiks.Count > 0
                && issuer.Presentation?.Listing is { MarketCountryCode: "US" }
            )
            .Select(issuer =>
                (
                    issuer.Id,
                    Cik: CikNormalizer.Canonicalize(issuer.Cik),
                    Ticker: TickerNormalizer.NormalizeIdentity(issuer.Presentation.Listing.Ticker),
                    Predecessors: issuer
                        .SecondaryCiks.Select(CikNormalizer.Canonicalize)
                        .Where(cik => cik != null)
                        .ToHashSet(StringComparer.Ordinal)
                )
            )
            .Where(candidate => candidate.Cik != null && candidate.Ticker != null)
            .ToList();
        if (candidates.Count == 0)
            return [];

        var tickers = candidates.Select(candidate => candidate.Ticker).Distinct().ToList();
        var ciks = candidates
            .SelectMany(candidate => candidate.Predecessors.Append(candidate.Cik))
            .Distinct()
            .ToList();
        var spans = await db.Set<SecTickerDirectoryObservation>()
            .Where(span => tickers.Contains(span.Ticker) && ciks.Contains(span.Cik))
            .Select(span => new
            {
                span.Cik,
                span.Ticker,
                span.FirstObservedOn,
            })
            .ToListAsync(cancellationToken);

        var handovers = new Dictionary<Guid, DateOnly>();
        foreach (var candidate in candidates)
        {
            var predecessorSince = spans
                .Where(span =>
                    span.Ticker == candidate.Ticker && candidate.Predecessors.Contains(span.Cik)
                )
                .Select(span => (DateOnly?)span.FirstObservedOn)
                .Min();
            var handover = spans
                .Where(span =>
                    span.Ticker == candidate.Ticker
                    && span.Cik == candidate.Cik
                    && span.FirstObservedOn > predecessorSince
                )
                .Select(span => (DateOnly?)span.FirstObservedOn)
                .Min();
            if (handover is { } day)
                handovers[candidate.Id] = day;
        }
        return handovers;
    }
}
