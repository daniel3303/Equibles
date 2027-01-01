namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>
/// Why a figure may not be set against the same period of an earlier year. The figures stay shown; only
/// the change between them is refused. A new cause is a new value here, never another member beside it.
/// </summary>
public enum ChangeRefusal
{
    /// <summary>One figure is a proven revenue total and the other a part of revenue (<see cref="Statements.ComparableRevenueTotals"/>).</summary>
    RevenuePartBesideProvenTotal = 1,

    /// <summary>A later report restates a year between the two, or the earlier period itself, and no one report states both sides of it (<see cref="Statements.RestatedYearBreaks"/>).</summary>
    YearRestatedByLaterReport = 2,

    /// <summary>One figure is a fourth quarter as first filed, and no one annual report states both years at the figures the two quarters come from (<see cref="Statements.FirstFiledFourthQuarter"/>).</summary>
    FourthQuarterAsFirstFiled = 3,

    /// <summary>The two periods cover different lengths of time, such as a few weeks beside a full quarter.</summary>
    PeriodsOfDifferentLength = 4,

    /// <summary>The two figures come from lines that state different amounts for one and the same period, so they measure different things.</summary>
    DifferentMeasures = 5,

    /// <summary>The earlier period ends before the shares first traded, so its share count or per-share figure is not one a shareholder held.</summary>
    BeforeFirstTradingDay = 6,

    /// <summary>A share split takes effect between the two periods, and the two share counts or per-share figures are not proven to be on one share basis.</summary>
    ShareBasisChanged = 7,

    /// <summary>One end is a directly verified negative bank revenue figure, available for display.</summary>
    VerifiedNegativeBankRevenue = 8,

    /// <summary>
    /// Two annual bank revenue figures are proven to be two measures: before interest expense, after it, or after the
    /// loan-loss provision as well (<see cref="BankRevenueBasis"/>).
    /// </summary>
    BankRevenueBasisChanged = 9,

    /// <summary>
    /// Nothing filed confirms that the two annual bank revenue figures are one measure, before or after interest expense:
    /// a figure's own report contradicts both, or the bank's history holds both (<see cref="Statements.BankAnnualMeasures"/>).
    /// It does not say that the measure changed.
    /// </summary>
    BankRevenueBasisUnconfirmed = 10,
}
