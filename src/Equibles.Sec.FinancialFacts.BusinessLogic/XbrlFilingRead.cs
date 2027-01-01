using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// What a stored filing must show before a cover-page share count missing from its facts counts as missing from the
/// filing: Company Facts brings a report's balance sheet before the filing itself is read, and its cover comes last.
/// </summary>
public static class XbrlFilingRead
{
    /// <summary>The extractor version from which reading a filing stores every share count its cover states.</summary>
    public const int CoverCountVersion = 21;

    /// <inheritdoc cref="Document.MaxParseableXbrlBytes"/>
    public const long MaxParseableEnvelopeBytes = Document.MaxParseableXbrlBytes;
}
