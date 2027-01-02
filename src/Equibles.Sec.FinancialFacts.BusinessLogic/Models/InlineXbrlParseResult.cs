namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// Everything one pass over an inline-XBRL envelope yields: the numeric facts
/// and the cover-page 12(b) security listings. Combined so the multi-megabyte
/// document is DOM-parsed once for both.
/// </summary>
public class InlineXbrlParseResult
{
    public List<ParsedFiscalYearEnd> FiscalYearEnds { get; set; } = [];
    public List<ParsedXbrlFact> Facts { get; set; } = [];
    internal InlinePresentationReading Presentation { get; init; } =
        InlinePresentationReading.Empty;

    /// <summary>The figures whose text does not fit its declared format in any single reading.</summary>
    public List<UnreadableXbrlFigure> UnreadableFigures { get; set; } = [];
    public List<ParsedSecurityListing> CoverListings { get; set; } = [];

    /// <summary>The 12(b) registrations the cover tags, with what each one's context proves.</summary>
    public List<ParsedCoverRegistration> CoverRegistrations { get; set; } = [];

    /// <summary>Every share count the cover tags, one per statement unless a statement contradicts itself.</summary>
    public List<ParsedCoverShareCount> CoverShareCounts { get; set; } = [];

    /// <summary>The registrants the cover names.</summary>
    public CoverRegistrantSet CoverRegistrants { get; set; } = new();

    /// <summary>Which registrant each part of the filing speaks for (<see cref="RegistrantOwnership"/>).</summary>
    public FilingRegistrants Registrants { get; set; } = new();
    public List<ParsedRegistrantCover> RegistrantCovers { get; set; } = [];
    public List<ParsedCoverNameChange> CoverNameChanges { get; set; } = [];
}
