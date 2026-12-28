using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// The XBRL context one cover-page statement was tagged in, and what that context proves about its registrant and
/// share class.
/// </summary>
public class ParsedCoverContext
{
    /// <summary>The filed <c>contextRef</c>.</summary>
    public string ContextId { get; init; }

    /// <summary>
    /// Null, like every other member read from the context, when the context is missing, repeated or not valid XBRL.
    /// </summary>
    public DateOnly? PeriodStart { get; init; }
    public DateOnly? PeriodEnd { get; init; }

    /// <summary>True when the context states a day and not a span.</summary>
    public bool IsInstant { get; init; }

    /// <summary>The members of the context; null when any of its qualifiers could not be read.</summary>
    public List<ParsedXbrlDimension> Dimensions { get; init; }

    /// <summary>The CIK the context names as its entity, which on a combined cover is the filer's on every row.</summary>
    public string FilerCik { get; init; }
    public string LegalEntityMember { get; init; }

    public CoverRegistrantEvidence RegistrantEvidence { get; init; }

    /// <summary>Set only when <see cref="RegistrantEvidence"/> is <see cref="CoverRegistrantEvidence.Stated"/>.</summary>
    public string RegistrantCik { get; init; }

    public CoverClassEvidence ClassEvidence { get; init; }

    /// <summary>The axis and member as filed; set only when <see cref="ClassEvidence"/> is <see cref="CoverClassEvidence.Stated"/>.</summary>
    public string ClassAxis { get; init; }
    public string ClassMember { get; init; }
}
