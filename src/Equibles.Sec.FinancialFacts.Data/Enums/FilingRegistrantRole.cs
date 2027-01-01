using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>Which registrant of a filing an issuer is, as the filing's cover page states it.</summary>
public enum FilingRegistrantRole
{
    /// <summary>The cover has not been read for this, so nothing is known.</summary>
    [Display(Name = "Not evaluated")]
    NotEvaluated = 0,

    /// <summary>The cover's untagged CIK names the issuer: the filing's untagged figures are its own.</summary>
    [Display(Name = "Filer")]
    Filer = 1,

    /// <summary>Another company is the filer: only figures tagged with the issuer's own member are its own.</summary>
    [Display(Name = "Co-registrant")]
    CoRegistrant = 2,

    /// <summary>The cover was read and does not settle which registrant the issuer is.</summary>
    [Display(Name = "Unresolved")]
    Unresolved = 3,
}
