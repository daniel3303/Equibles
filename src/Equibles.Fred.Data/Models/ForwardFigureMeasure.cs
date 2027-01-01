using System.ComponentModel.DataAnnotations;

namespace Equibles.Fred.Data.Models;

public enum ForwardFigureMeasure
{
    [Display(Name = "level")]
    Level,

    [Display(Name = "rate")]
    Rate,

    [Display(Name = "month-over-month percent")]
    MonthOverMonthPercent,

    [Display(Name = "quarter-over-quarter percent")]
    QuarterOverQuarterPercent,

    [Display(Name = "annualized quarter-over-quarter percent")]
    AnnualizedQuarterOverQuarterPercent,

    [Display(Name = "year-over-year percent")]
    YearOverYearPercent,

    [Display(Name = "period change")]
    PeriodChange,
}
