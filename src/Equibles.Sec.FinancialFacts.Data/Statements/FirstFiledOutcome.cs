namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What <see cref="FirstFiledFourthQuarter.Judge"/> says of one fiscal year's fourth quarter.</summary>
public enum FirstFiledOutcome
{
    /// <summary>The filings show no restatement of the year: the caller's own remainder stands.</summary>
    YearNotRestated,

    /// <summary>These versions do not state the three quarters at the figures shown, so they judge nothing.</summary>
    QuartersNotStated,

    /// <summary>A quarter was restated too: the caller's own answer stands.</summary>
    QuartersRestated,

    /// <summary>A filing after the restatement states all three quarters alike, so they share its basis and the caller's own answer stands.</summary>
    QuartersStandWithRestatement,

    /// <summary>Withheld: the year's own annual report is not on record, only a later year's comparative.</summary>
    OriginalReportNotOnRecord,

    /// <summary>Withheld: a quarter was first stated after the year's own annual report.</summary>
    QuarterFiledAfterOriginalReport,

    /// <summary>Withheld: the year's own annual report recasts the year before it, and nothing shows the quarters on that basis.</summary>
    OriginalReportRecastsPriorYear,

    /// <summary>The fourth quarter as first filed.</summary>
    AsFirstFiled,
}
