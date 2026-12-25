using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.Data;

/// <summary>
/// Ranks the source form for two facts that describe the same concept and actual period.
/// Periodic reports carry the audited/reviewed statement value; a later proxy can repeat the
/// same figure rounded for pay-versus-performance disclosure and must not restate it.
/// </summary>
public static class FinancialFactSourcePriority
{
    public static bool IsAnnualPeriodicForm(DocumentType form) =>
        form == DocumentType.TenK
        || form == DocumentType.TenKa
        || form == DocumentType.TwentyF
        || form == DocumentType.TwentyFa
        || form == DocumentType.FortyF
        || form == DocumentType.FortyFa;

    /// <summary>An annual report as first filed, not its amendment.</summary>
    public static bool IsOriginalAnnualReport(DocumentType form) =>
        form == DocumentType.TenK || form == DocumentType.TwentyF || form == DocumentType.FortyF;

    public static bool IsInterimPeriodicForm(DocumentType form) =>
        form == DocumentType.TenQ || form == DocumentType.TenQa;

    public static int StatementRank(DocumentType form, SecFiscalPeriod fiscalPeriod)
    {
        if (fiscalPeriod == SecFiscalPeriod.FullYear)
        {
            if (IsAnnualPeriodicForm(form))
                return 0;
            if (IsInterimPeriodicForm(form))
                return 1;
            return Rank(form) + 1;
        }

        return Rank(form);
    }

    /// <summary>
    /// The rank of a form for a fact of this period. A measured full year is the annual report's to
    /// state: a quarterly report repeating the year ranks after it (Comfort Systems' 10-Q gave fiscal
    /// 2025 revenue as 1,831.3M against its 10-K's 9,101.6M), on the same scale as <see cref="Rank(DocumentType)"/>
    /// so ranks of years and quarters still compare. Any shorter period ranks by form alone, so a later
    /// quarterly report still recasts a quarter or a balance.
    /// </summary>
    public static int Rank(DocumentType form, DateOnly periodStart, DateOnly periodEnd) =>
        IsInterimPeriodicForm(form)
        && periodEnd.DayNumber - periodStart.DayNumber >= FiscalPeriodSpanDays.MinAnnual
            ? 1
            : Rank(form);

    public static int Rank(DocumentType form)
    {
        if (
            form == DocumentType.TenK
            || form == DocumentType.TenKa
            || form == DocumentType.TenQ
            || form == DocumentType.TenQa
            || form == DocumentType.TwentyF
            || form == DocumentType.TwentyFa
            || form == DocumentType.FortyF
            || form == DocumentType.FortyFa
        )
            return 0;

        if (
            form == DocumentType.EightK
            || form == DocumentType.EightKa
            || form == DocumentType.SixK
            || form == DocumentType.SixKa
        )
            return 1;

        return 2;
    }
}
