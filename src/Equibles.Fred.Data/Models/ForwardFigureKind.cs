using System.ComponentModel.DataAnnotations;

namespace Equibles.Fred.Data.Models;

public enum ForwardFigureKind
{
    [Display(Name = "Advance estimate")]
    AdvanceEstimate,

    [Display(Name = "Survey median")]
    SurveyMedian,

    [Display(Name = "Nowcast")]
    Nowcast,

    [Display(Name = "Projection")]
    Projection,

    [Display(Name = "Consensus")]
    Consensus,
}
