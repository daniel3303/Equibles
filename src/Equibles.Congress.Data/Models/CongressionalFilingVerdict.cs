using System.ComponentModel.DataAnnotations;

namespace Equibles.Congress.Data.Models;

public enum CongressionalFilingVerdict
{
    [Display(Name = "Unknown")]
    Unknown = 0,

    [Display(Name = "Parsed")]
    Parsed = 1,

    [Display(Name = "Unreadable paper")]
    UnreadablePaper = 2,
}
