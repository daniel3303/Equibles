using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>Why a number is no longer a candidate of an issuer.</summary>
public enum CusipCandidateClosure
{
    [Display(Name = "Recorded")]
    Recorded,

    [Display(Name = "No longer offered")]
    NoLongerOffered,
}
