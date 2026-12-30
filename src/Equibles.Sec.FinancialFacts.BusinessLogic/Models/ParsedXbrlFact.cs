namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// A single financial fact extracted from an XBRL instance. Holds the raw
/// concept identity (taxonomy prefix + tag), the numeric value, the unit,
/// the reporting period, and any explicit XBRL dimensions on the context.
/// Consumers map the QName-shaped <see cref="Taxonomy"/> to the persisted
/// <c>FactTaxonomy</c> enum (or keep the raw prefix for filer-extension
/// concepts the enum does not enumerate).
/// </summary>
public class ParsedXbrlFact
{
    /// <summary>Source entity identifier, present only for an unqualified SEC CIK context.</summary>
    public string ConsolidatedCik { get; init; }

    public string ConsolidatedLei { get; init; }

    /// <summary>
    /// The SEC CIK the fact's context names, dimensioned or not. A combined filing names the filer's there for every
    /// registrant's facts.
    /// </summary>
    public string FilerCik { get; init; }

    /// <summary>
    /// QName prefix of the concept's element (e.g. <c>us-gaap</c>,
    /// <c>dei</c>, <c>srt</c>, <c>ifrs-full</c>, <c>aapl</c>). Preserved
    /// verbatim from the source so filer-extension namespaces survive.
    /// </summary>
    public string Taxonomy { get; init; }

    /// <summary>Local name of the concept element (e.g. <c>Revenues</c>).</summary>
    public string Tag { get; init; }

    /// <summary>
    /// Namespace URI the concept's prefix resolves to (e.g.
    /// <c>http://fasb.org/us-gaap/2023</c>, <c>http://www.apple.com/20230930</c>);
    /// null when the source document does not declare the prefix. Lets consumers
    /// classify filer-extension concepts by namespace ownership instead of
    /// guessing from the prefix spelling.
    /// </summary>
    public string Namespace { get; init; }

    /// <summary>
    /// Resolved unit string — single measures collapse to their local name
    /// (<c>iso4217:USD</c> → <c>USD</c>); divide units are emitted as
    /// <c>numerator/denominator</c> (e.g. <c>USD/shares</c>).
    /// </summary>
    public string Unit { get; init; }

    public decimal Value { get; init; }

    /// <summary>True when the context carries <c>xbrli:instant</c>; otherwise the period is a duration.</summary>
    public bool IsInstant { get; init; }

    /// <summary>For instant facts, equals <see cref="PeriodEnd"/>.</summary>
    public DateOnly PeriodStart { get; init; }

    public DateOnly PeriodEnd { get; init; }

    /// <summary>
    /// Explicit XBRL dimensions on this fact's context (axis + member
    /// QNames from <c>xbrldi:explicitMember</c>). Empty list = consolidated
    /// / no-dimension default context — the only context the SEC Company
    /// Facts API returns.
    /// </summary>
    public List<ParsedXbrlDimension> Dimensions { get; init; } = [];

    /// <summary>Duplicate context ID or segment/scenario content beyond the parsed explicit dimensions.</summary>
    public bool HasUnparsedContext { get; init; }

    /// <summary>
    /// XBRL <c>decimals</c> attribute, when present — the reported
    /// precision (positive for fractional digits, negative for rounding
    /// magnitude, <c>INF</c> → <c>int.MaxValue</c>). Null when absent.
    /// </summary>
    public int? Decimals { get; init; }

    /// <summary>
    /// True when the report states the fact in values that differ by their rounding and this one was
    /// chosen among them (<c>XbrlDuplicateFacts</c>). Such a fact fills a gap and is no evidence for
    /// another figure.
    /// </summary>
    public bool ChosenAmongRoundings { get; init; }

    /// <summary>True when <see cref="Unit"/> is not the filed one (<c>PerShareCurrency</c>).</summary>
    public bool HasRestatedUnit { get; init; }

    /// <summary>
    /// Inline <c>scale</c> attribute as filed: the power of ten <see cref="Value"/> was already multiplied by.
    /// Null when absent and for representations that state none (xBRL-JSON, standalone instances).
    /// </summary>
    public int? FiledScale { get; init; }

    /// <summary>
    /// Local name of the inline <c>format</c> attribute as filed (e.g. <c>num-comma-decimal</c>). Null when absent and
    /// for representations that state none.
    /// </summary>
    public string FiledFormat { get; init; }

    /// <summary>
    /// True when <see cref="FiledFormat"/> belongs to an XBRL or SEC transformation registry, the only namespaces that
    /// define what a format means.
    /// </summary>
    public bool FiledFormatIsRegistered { get; init; }

    /// <summary>Whether the text's only separator could be a decimal one its declared format reads as grouping.</summary>
    public LoneGroupSeparator LoneGroup { get; init; }

    /// <summary>The unit the page prints a per-share figure <c>PerShareScale</c> judges in; none for every other fact.</summary>
    public PrintedPerShareUnit PrintedUnit { get; init; }

    /// <summary>
    /// The ISO codes the page's print of a per-share figure can mean (<c>PrintedPerShareUnitReader</c>). Read only
    /// for a figure whose unit is not the report's money currency; empty for every other fact and where the page
    /// prints none.
    /// </summary>
    public IReadOnlyCollection<string> PrintedCurrencies { get; set; } = [];

    /// <summary>
    /// True when that print counts in a hundredth of the currency (12p, 40 cents), whatever <see cref="FiledScale"/>
    /// already made of it.
    /// </summary>
    public bool PrintsMinorUnit { get; set; }

    /// <summary>
    /// What an earlier read made of a text whose decimal separator its declared format does not have (<c>1,16</c>
    /// filed as dot-decimal read 116). Null when the text fits its format. Rows stored by such a read still hold it.
    /// </summary>
    public decimal? EarlierReadValue { get; init; }

    /// <summary>The same fact read under other dimensions, by the entity its new context speaks for.</summary>
    public ParsedXbrlFact WithDimensions(
        List<ParsedXbrlDimension> dimensions,
        string consolidatedCik
    ) =>
        new()
        {
            ConsolidatedCik = consolidatedCik,
            ConsolidatedLei = ConsolidatedLei,
            FilerCik = FilerCik,
            Taxonomy = Taxonomy,
            Tag = Tag,
            Namespace = Namespace,
            Unit = Unit,
            Value = Value,
            IsInstant = IsInstant,
            PeriodStart = PeriodStart,
            PeriodEnd = PeriodEnd,
            Dimensions = dimensions,
            HasUnparsedContext = HasUnparsedContext,
            Decimals = Decimals,
            ChosenAmongRoundings = ChosenAmongRoundings,
            HasRestatedUnit = HasRestatedUnit,
            FiledScale = FiledScale,
            FiledFormat = FiledFormat,
            FiledFormatIsRegistered = FiledFormatIsRegistered,
            LoneGroup = LoneGroup,
            PrintedUnit = PrintedUnit,
            PrintedCurrencies = PrintedCurrencies,
            PrintsMinorUnit = PrintsMinorUnit,
            EarlierReadValue = EarlierReadValue,
        };
}
