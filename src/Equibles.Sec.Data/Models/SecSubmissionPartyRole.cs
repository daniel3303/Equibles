using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>The role a submission header's block gives a registrant.</summary>
public enum SecSubmissionPartyRole
{
    [Display(Name = "Filer")]
    Filer,

    [Display(Name = "Filed by")]
    FiledBy,

    [Display(Name = "Subject company")]
    SubjectCompany,

    [Display(Name = "Issuer")]
    Issuer,

    [Display(Name = "Reporting owner")]
    ReportingOwner,
}
