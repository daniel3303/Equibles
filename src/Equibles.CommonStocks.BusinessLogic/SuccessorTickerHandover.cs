using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic;

/// <summary>
/// The day SEC's ticker directory began its current listing of a ticker under a successor CIK, when
/// one of the predecessor CIKs listed the ticker before that. The latest span counts, never the
/// first: a successor that appeared briefly, vanished and took over later continues the issuer only
/// from the takeover, and a later restart merely delays when evidence counts as the successor's.
/// </summary>
public static class SuccessorTickerHandover
{
    public static async Task<(DateOnly HandoverOn, string PredecessorCik)?> FromLedger(
        DbContext db,
        string successorCik,
        IEnumerable<string> predecessorCiks,
        string ticker,
        CancellationToken cancellationToken = default
    )
    {
        var successor = CikNormalizer.Canonicalize(successorCik);
        var identityTicker = TickerNormalizer.NormalizeIdentity(ticker);
        var predecessors = predecessorCiks
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => cik != null && cik != successor)
            .Distinct()
            .ToList();
        if (successor == null || identityTicker == null || predecessors.Count == 0)
            return null;

        var spans = await db.Set<SecTickerDirectoryObservation>()
            .Where(span =>
                span.Ticker == identityTicker
                && (span.Cik == successor || predecessors.Contains(span.Cik))
            )
            .Select(span => new { span.Cik, span.FirstObservedOn })
            .ToListAsync(cancellationToken);
        var takeover = spans
            .Where(span => span.Cik == successor)
            .Select(span => (DateOnly?)span.FirstObservedOn)
            .Max();
        if (takeover is not { } day)
            return null;
        var predecessor = spans
            .Where(span => span.Cik != successor && span.FirstObservedOn < day)
            .OrderByDescending(span => span.FirstObservedOn)
            .Select(span => span.Cik)
            .FirstOrDefault();
        return predecessor == null ? null : (day, predecessor);
    }
}
