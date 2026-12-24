namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What <see cref="FirstFiledFourthQuarter.Judge"/> says of one fiscal year's fourth quarter.</summary>
public enum FirstFiledOutcome
{
    /// <summary>The filings show no restatement of the year, or its own report already states the shown figure under another tag: the caller's own remainder stands.</summary>
    YearNotRestated,

    /// <summary>These versions do not state the three quarters at the figures shown, so they judge nothing.</summary>
    QuartersNotStated,

    /// <summary>A quarter was restated too: the caller's own answer stands.</summary>
    QuartersRestated,

    /// <summary>The best filing since the restatement states all three quarters alike, so they share its basis and the caller's own answer stands.</summary>
    QuartersStandWithRestatement,

    /// <summary>Withheld: the year's own annual report is not on record, only a later year's comparative.</summary>
    OriginalReportNotOnRecord,

    /// <summary>Withheld: a quarter was first stated after the year's own annual report.</summary>
    QuarterFiledAfterOriginalReport,

    /// <summary>Withheld: the year's own annual report recasts the year before it, so its own year may be on a basis the quarters filed before it never had.</summary>
    OriginalReportRecastsPriorYear,

    /// <summary>Withheld: a filing had revised a quarter by the time of the year's own annual report, or a cumulative figure recasts one.</summary>
    QuarterRevisedBeforeOriginalReport,

    /// <summary>Withheld: the fourth quarter would be ten times any of the first three, so the year is of another entity or scale.</summary>
    ScaleBreak,

    /// <summary>Withheld: the year changes sign between its own report and the shown one, or against its nine months.</summary>
    SignsDiffer,

    /// <summary>The fourth quarter as first filed.</summary>
    AsFirstFiled,
}
