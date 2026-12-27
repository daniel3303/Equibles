using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Decides whether a number claimed under a company's former symbol is another security's: a later
/// or an earlier user of that symbol. It judges listed claims of companies, never of funds.
/// </summary>
public static class CusipWithdrawalRule
{
    private const int WindowDays = CusipHandoverRule.WindowDays;

    public static CusipWithdrawalDecision Judge(
        CusipHandoverEvidence evidence,
        string listedTicker,
        string cusip,
        CusipHandoverDecision handover
    )
    {
        var none = new CusipWithdrawalDecision(null);
        var symbol = TickerNormalizer.ArchiveSymbol(listedTicker);
        var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
        var spans = evidence.Archive.OfCusip(cusip);
        var under = spans.Where(span => span.Symbol == symbol).ToList();
        if (symbol == mainSymbol || under.Count == 0)
            return none;

        var others = evidence.OwnCusips.Where(other => other != cusip).ToList();
        // Another number of the same issuer number, or the number under another symbol of the
        // issuer, ties it to the company.
        if (
            others.Any(other => CusipIdentity.SameIssuer(other, cusip))
            || spans.Any(span => span.Symbol != symbol && evidence.Listings.Contains(span.Symbol))
        )
            return none;

        var first = under.Min(span => span.First);
        var last = spans.Max(span => span.Last);
        var otherSpans = others.SelectMany(evidence.Archive.OfCusip).ToList();
        var stated = evidence.Statements.By(evidence.IssuerId, symbol);

        var earlierUse = otherSpans
            .Where(span => span.Symbol == symbol && span.First < first)
            .Select(span => (DateOnly?)span.Last)
            .Max();
        if (first > earlierUse?.AddDays(WindowDays))
        {
            var mainMoved =
                otherSpans.Any(span => span.Symbol == mainSymbol && span.First <= first)
                && otherSpans.Any(span => span.Symbol == mainSymbol && span.Last >= first);
            var stillStated = stated.Any(date => date >= first.AddDays(-WindowDays));
            var main =
                evidence.MainCusip == null
                    ? CusipClassReading.OfSymbol(evidence, mainSymbol)
                    : CusipClassReading.Read(evidence, evidence.MainCusip, mainSymbol);
            return new(
                mainMoved && !stillStated && main.IsCommon
                    ? CusipWithdrawalProof.LaterUser
                    : CusipWithdrawalProof.InDoubt
            );
        }

        var subjects = evidence.OwnershipSubjects[cusip].ToList();
        if (
            subjects.Any(subject => subject.Filings >= 2)
            && subjects.All(subject => !evidence.OwnCiks.Contains(subject.IssuerCik))
            && !stated.Any(date => date >= first && date <= last)
        )
            return new(
                evidence
                    .Archive.OfCusip(evidence.MainCusip)
                    .Any(span =>
                        span.First <= last.AddDays(-WindowDays)
                        && span.Last > first.AddDays(WindowDays)
                    )
                    ? CusipWithdrawalProof.OwnershipNamesOther
                    : CusipWithdrawalProof.InDoubt
            );

        // Without a main number nothing checked whether the two share an issuer number; while a list of
        // 8-K items is unread the handover may still be proven.
        if (
            string.IsNullOrWhiteSpace(evidence.MainCusip)
            || stated.Count > 0
            || handover.Outcome == CusipHandoverOutcome.Proven
            || handover.BankruptcyListNeededFrom != null
            || evidence.OldestStoredReportOn <= last
        )
            return none;
        if (evidence.FirstReportOn == null)
            return new(null, NeedsFirstReport: true);
        return evidence.FirstReportOn > last ? new(CusipWithdrawalProof.BeforeFirstReport) : none;
    }
}
