using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>Why a damaged filing's stored text was not replaced from its retained original.</summary>
public enum FilingTextDeferral
{
    /// <summary>The last try did not end; it is made again up to the retry ceiling.</summary>
    [Display(Name = "Not finished")]
    NotFinished,

    /// <summary>The check counted tables, figures or lines that only the stored text holds.</summary>
    [Display(Name = "Stored text holds more")]
    StoredOnlyContent,

    /// <summary>A line of prose, or a whole exhibit, of the stored text is not in the new one.</summary>
    [Display(Name = "Prose lost")]
    ProseLost,

    /// <summary>A figure stands less often in the new text than in the stored one.</summary>
    [Display(Name = "Figures lost")]
    FiguresLost,

    /// <summary>The stored text gives figures in another order or column than the page, whatever else it lost.</summary>
    [Display(Name = "Figures moved")]
    FiguresMoved,

    /// <summary>A figure stands under another column heading in the new text than in the stored one.</summary>
    [Display(Name = "Heading changed")]
    HeadingChanged,

    /// <summary>The new text compared with the page is not clean either.</summary>
    [Display(Name = "Not clean")]
    NotClean,

    /// <summary>The stored text or the retained page was replaced by someone else after it was compared.</summary>
    [Display(Name = "Text changed")]
    TextChanged,
}
