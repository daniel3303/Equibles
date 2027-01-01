using Equibles.Sec.FinancialFacts.Data.Enums;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

internal static class BankSpanLabel
{
    // One exact span's versions, newest first. Only the first explicit label identifies it.
    internal static Column? Identify(
        BankSumEvidence evidence,
        List<Column> versions,
        bool fullYear = false
    )
    {
        bool Matches(SecFiscalPeriod period) =>
            fullYear
                ? period == SecFiscalPeriod.FullYear
                : period is >= SecFiscalPeriod.Q1 and <= SecFiscalPeriod.Q4;

        var labelled = versions.FindAll(c =>
            evidence.Facts(c, Tags).Exists(f => f.FiscalYear > 0 && Matches(f.FiscalPeriod))
        );
        if (labelled.Count == 0)
            return null;

        var first = labelled[^1];
        var firstDay = labelled.FindAll(c => c.Filed == first.Filed);
        var stamps = firstDay
            .SelectMany(c => evidence.Facts(c, Tags))
            .Select(f => (f.FiscalYear, f.FiscalPeriod))
            .Distinct()
            .ToList();
        if (stamps is not [var stamp] || stamp.FiscalYear <= 0 || !Matches(stamp.FiscalPeriod))
            return null;

        // A later span in the same report can own the label, including a short
        // transition quarter. The dates alone cannot assign that label to a comparative.
        var reused = evidence.Columns.Any(c =>
            (fullYear ? c.IsYear : c.Period.Days is > 0 and <= FiscalPeriodSpanDays.MaxQuarter)
            && c.Filed == first.Filed
            && c.Period.IssuerId == first.Period.IssuerId
            && c.Period.Unit == first.Period.Unit
            && c.Period.End > first.Period.End
            && !c.Period.IsSamePeriodAs(first.Period)
            && firstDay.Exists(earliest => earliest.Accession == c.Accession)
            && evidence.Facts(c, Tags).Exists(f => (f.FiscalYear, f.FiscalPeriod) == stamp)
        );
        return reused ? null : first;
    }
}
