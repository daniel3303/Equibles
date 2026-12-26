namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// Which registrant each part of one filing speaks for: the filer its untagged cover context names, and every
/// legal-entity member the cover describes by a CIK or a file number.
/// </summary>
public class FilingRegistrants
{
    /// <summary>The filer's canonical CIK; null when the cover names none, or several.</summary>
    public string FilerCik { get; init; }

    public List<FilingRegistrantMember> Members { get; init; } = [];
}

/// <summary>One <c>dei:LegalEntityAxis</c> member and the identifiers the cover states for it.</summary>
public class FilingRegistrantMember
{
    /// <summary>The member's QName as filed, e.g. <c>eix:SouthernCaliforniaEdisonCompanyMember</c>.</summary>
    public string Member { get; init; }

    /// <summary>Canonical CIKs stated under the member. Some covers repeat the filer's CIK here by mistake.</summary>
    public List<string> Ciks { get; init; } = [];

    /// <summary>File numbers stated under the member that the filer does not state for itself.</summary>
    public List<string> FileNumbers { get; init; } = [];
}
