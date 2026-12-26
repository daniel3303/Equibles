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

    /// <summary>The figures whose text does not fit its declared format in any single reading.</summary>
    public List<UnreadableXbrlFigure> UnreadableFigures { get; set; } = [];
    public List<ParsedSecurityListing> CoverListings { get; set; } = [];

    /// <summary>The registrants the cover names.</summary>
    public CoverRegistrantSet CoverRegistrants { get; set; } = new();
    public List<ParsedRegistrantCover> RegistrantCovers { get; set; } = [];
    public List<ParsedCoverNameChange> CoverNameChanges { get; set; } = [];

    /// <summary>Whether the units the pages print agree with the money tags; null when that was not asked for.</summary>
    public PrintedMoneyScaleReading PrintedMoneyScale { get; set; }
}
