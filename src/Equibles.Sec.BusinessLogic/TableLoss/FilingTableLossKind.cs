using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>How one table of a filing's stored text differs from the original.</summary>
public enum FilingTableLossKind
{
    /// <summary>The whole table and its figures are absent.</summary>
    [Display(Name = "Table lost")]
    TableLost,

    /// <summary>A row with figures is absent.</summary>
    [Display(Name = "Row lost")]
    RowLost,

    /// <summary>The row is there without one or more of its figures.</summary>
    [Display(Name = "Figures lost")]
    FiguresLost,

    /// <summary>The figure is there with the opposite sign.</summary>
    [Display(Name = "Sign changed")]
    SignChanged,

    /// <summary>A row that names the columns lost a period or another heading.</summary>
    [Display(Name = "Heading lost")]
    HeadingLost,

    /// <summary>The words giving the amounts' scale, such as "in thousands", are absent.</summary>
    [Display(Name = "Scale lost")]
    ScaleLost,

    /// <summary>Every figure is in the text, but not in the row or order the original gives.</summary>
    [Display(Name = "Figures moved")]
    FiguresMoved,

    /// <summary>No stored table can be told to be this one, though its figures appear in the text.</summary>
    [Display(Name = "Table unmatched")]
    TableUnmatched,
}
