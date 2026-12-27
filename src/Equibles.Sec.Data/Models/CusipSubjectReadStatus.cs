using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>How the last search of a number ended.</summary>
public enum CusipSubjectReadStatus
{
    [Display(Name = "Read")]
    Read,

    /// <summary>SEC answered, but not wholly or not what was asked.</summary>
    [Display(Name = "Incomplete")]
    Incomplete,

    [Display(Name = "Failed")]
    Failed,
}
