using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Core.Documents;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Extracts financial facts from an <strong>inline XBRL (iXBRL)</strong>
/// document — the primary <c>.htm</c> filings post the 2019–2021 phase-in
/// embed in the SGML envelope. Walks <c>ix:nonFraction</c> elements, resolves
/// each one's <c>contextRef</c> to its <c>xbrli:context</c> (period +
/// <c>xbrldi:explicitMember</c> dimensions) and <c>unitRef</c> to its
/// <c>xbrli:unit</c>, then decodes the human-readable value text (thousands
/// separators, parenthesised negatives, dashes-as-zero) and applies the
/// iXBRL <c>scale</c> / <c>sign</c> attributes.
///
/// <para>
/// Fed by the dimensional-fact extraction sweep
/// (<c>XbrlFactsExtractionWorker</c>): the contexts / units / fact elements
/// live inside <c>ix:header</c>, which
/// <see cref="Equibles.Sec.BusinessLogic.Normalizers.XbrlStripStep"/> deletes
/// during normalisation, so the sweep parses the raw envelope captured on the
/// document at ingest/backfill time (GH-1118) instead of the normalised HTML.
/// </para>
///
/// <para>
/// Scope: <c>ix:nonFraction</c> (numeric) facts, plus a whitelist of short
/// cover-page <c>ix:nonNumeric</c> values — the three 12(b) registration tags
/// (<c>dei:Security12bTitle</c> / <c>dei:TradingSymbol</c> /
/// <c>dei:SecurityExchangeName</c>), whose short text values pair into
/// security listings by shared context, the current fiscal year end, and the
/// registrant's file number and shell-company flag. General narrative text,
/// <c>continuation</c> elements, fragmented values, and <c>typedMember</c>
/// dimensions remain out of scope; <c>decimals="INF"</c> resolves to
/// <see cref="int.MaxValue"/>.
/// </para>
/// </summary>
[Service]
public partial class InlineXbrlParser
{
    private const string NonFractionLocalName = "ix:nonfraction";
    private const string NonNumericLocalName = "ix:nonnumeric";

    // The cover-page 12(b) registration tags. The only ix:nonNumeric names this
    // parser reads — a whitelist, so narrative text blocks are never touched.
    private const string Security12bTitleName = "dei:Security12bTitle";
    private const string TradingSymbolName = "dei:TradingSymbol";
    private const string SecurityExchangeName = "dei:SecurityExchangeName";
    private const int MaxCoverTitleContinuationRows = 4;

    // Cover-page facts about the registrant itself, matched by local name once the prefix is
    // proven to be the SEC dei namespace.
    private const string EntityFileNumberName = "EntityFileNumber";
    private const string EntityShellCompanyName = "EntityShellCompany";
    private const string EntityCentralIndexKeyName = "EntityCentralIndexKey";
    private const string EntityRegistrantName = "EntityRegistrantName";
    private const string EntityCommonStockName = "EntityCommonStockSharesOutstanding";
    private const string EntityFormerName = "EntityInformationFormerLegalOrRegisteredName";
    private const string HiddenLocalName = "ix:hidden";
    private const string HiddenDisplayCssProperty = "-sec-ix-hidden";

    // The SEC transformation registry's ixt-sec:boolballotbox: an empty box is false, a checked or
    // crossed box is true.
    private const string BallotBox = "☐";
    private const string BallotBoxWithCheck = "☑";
    private const string BallotBoxWithX = "☒";

    // Hosts of the XBRL International (ixt) and SEC (ixt-sec) transformation registries.
    private static readonly HashSet<string> TransformationRegistryHosts = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "www.xbrl.org",
        "www.sec.gov",
    };

    private const string ContextLocalName = "xbrli:context";
    private const string UnitLocalName = "xbrli:unit";
    private const string PeriodLocalName = "xbrli:period";
    private const string InstantLocalName = "xbrli:instant";
    private const string StartDateLocalName = "xbrli:startdate";
    private const string EndDateLocalName = "xbrli:enddate";
    private const string MeasureLocalName = "xbrli:measure";
    private const string DivideLocalName = "xbrli:divide";
    private const string NumeratorLocalName = "xbrli:unitnumerator";
    private const string DenominatorLocalName = "xbrli:unitdenominator";
    private const string ExplicitMemberLocalName = "xbrldi:explicitmember";
    private const string DimensionsNamespace = "http://xbrl.org/2006/xbrldi";

    // Whitespace glyphs filers insert around figures; named because they are
    // visually indistinguishable from a regular space in source.
    private const char NoBreakSpace = '\u00A0';
    private const char NarrowNoBreakSpace = '\u202F';
    private const char ThinSpace = '\u2009';

    // Apostrophe thousands grouping (Swiss style, the TR4+ "-apos" transform
    // variants); the typographic right single quote is its common rendering.
    private const char Apostrophe = '\'';
    private const char RightSingleQuote = '\u2019';

    private readonly HtmlParser _parser = new(
        new HtmlParserOptions { IsAcceptingCustomElementsEverywhere = true }
    );

    public List<ParsedXbrlFact> Parse(string html) => ParseEnvelope(html).Facts;

    /// <summary>
    /// One pass over the envelope yielding both the numeric facts and the
    /// cover-page 12(b) listings — the document is DOM-parsed once for both.
    /// </summary>
    public InlineXbrlParseResult ParseEnvelope(string html) => ParseEnvelope(html, false);

    /// <summary>
    /// With <paramref name="readPrintedCurrency"/>, per-share figures in a currency the report's money does not use also
    /// carry the currency the page prints them in.
    /// </summary>
    internal InlineXbrlParseResult ParseEnvelope(string html, bool readPrintedCurrency)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new InlineXbrlParseResult();

        var document = _parser.ParseDocument(XhtmlCompatibility.ExpandEmptyElements(html));
        if (document?.DocumentElement == null)
            return new InlineXbrlParseResult();

        var contexts = BuildContextMap(document);
        var units = BuildUnitMap(document);
        var namespaces = BuildNamespaceMap(document);

        var facts = new List<ParsedXbrlFact>();
        var unreadable = new List<UnreadableXbrlFigure>();
        var coverCounts = new List<IElement>();
        var perShare = new List<(ParsedXbrlFact Fact, IElement Element)>();
        foreach (var element in FindByLocalName(document, NonFractionLocalName))
        {
            if (IsCoverShareCount(element, namespaces))
                coverCounts.Add(element);
            if (TryParseFact(element, contexts, units, namespaces, out var fact, out var refused))
            {
                facts.Add(fact);
                if (readPrintedCurrency && PerShareCurrency.Of(fact) != null)
                    perShare.Add((fact, element));
            }
            else if (refused != null)
                unreadable.Add(refused);
        }
        if (perShare.Count > 0)
        {
            var money = PerShareCurrency.MoneyCurrencies(facts);
            foreach (
                var (fact, element) in perShare.Where(figure =>
                    money.Any(currency => currency != PerShareCurrency.Of(figure.Fact))
                )
            )
            {
                (fact.PrintedCurrencies, fact.PrintsMinorUnit) =
                    PrintedPerShareUnitReader.ReadCurrency(element);
            }
        }
        var registrants = ReadCoverRegistrants(document, contexts, namespaces);
        var result = new InlineXbrlParseResult
        {
            Facts = facts,
            UnreadableFigures = unreadable,
            CoverListings = ExtractCoverListings(document, contexts, namespaces, registrants),
            CoverShareCounts = ReadCoverShareCounts(
                coverCounts,
                contexts,
                units,
                namespaces,
                registrants
            ),
            CoverRegistrants = registrants.ToSet(),
            FiscalYearEnds = ExtractFiscalYearEnds(document, contexts, namespaces),
            RegistrantCovers = ExtractRegistrantCovers(document, contexts, namespaces),
            CoverNameChanges = ExtractCoverNameChanges(document, contexts, namespaces),
        };
        result.CoverRegistrations = result
            .CoverListings.Select(listing => new ParsedCoverRegistration
            {
                Context = listing.Context,
                Title = listing.Title,
                TradingSymbol = listing.TradingSymbol,
                ExchangeName = listing.ExchangeName,
                Conflicts = listing.Conflicts,
            })
            .ToList();
        return result;
    }

    /// <summary>
    /// The registrant's file number and shell-company flag, per unqualified CIK context. Only the
    /// SEC dei namespace counts, and a co-registrant's dimensioned context never answers for the
    /// filer. A fact stated twice with different values is left null rather than chosen by order.
    /// </summary>
    private static List<ParsedRegistrantCover> ExtractRegistrantCovers(
        IDocument document,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces
    )
    {
        var fileNumbers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var shellFlags = new Dictionary<string, HashSet<bool?>>(StringComparer.Ordinal);
        foreach (var element in FindByLocalName(document, NonNumericLocalName))
        {
            var nil = element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil");
            if (nil == "1" || string.Equals(nil, "true", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = (element.GetAttribute("name") ?? "").Split(':');
            if (
                parts.Length != 2
                || parts[1] is not (EntityFileNumberName or EntityShellCompanyName)
                || !IsSecDeiNamespace(namespaces.GetValueOrDefault(parts[0]))
            )
                continue;
            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (
                contextRef == null
                || !contexts.TryGetValue(contextRef, out var context)
                || string.IsNullOrWhiteSpace(context.ConsolidatedCik)
            )
                continue;
            var cik = context.ConsolidatedCik;

            if (parts[1] == EntityFileNumberName)
            {
                var fileNumber = CollapseWhitespace(element.TextContent);
                if (fileNumber == null)
                    continue;
                if (!fileNumbers.TryGetValue(cik, out var numbers))
                    fileNumbers[cik] = numbers = new HashSet<string>(StringComparer.Ordinal);
                numbers.Add(fileNumber);
            }
            else
            {
                if (!shellFlags.TryGetValue(cik, out var flags))
                    shellFlags[cik] = flags = [];
                // An undecodable rendering is recorded as unknown so it blocks, rather than
                // silently yields to, a decodable one elsewhere on the page.
                flags.Add(TryDecodeBoolean(element, namespaces, out var value) ? value : null);
            }
        }

        return fileNumbers
            .Keys.Union(shellFlags.Keys)
            .Select(cik => new ParsedRegistrantCover(
                cik,
                fileNumbers.TryGetValue(cik, out var numbers) && numbers.Count == 1
                    ? numbers.Single()
                    : null,
                shellFlags.TryGetValue(cik, out var flags) && flags.Count == 1
                    ? flags.Single()
                    : null
            ))
            .ToList();
    }

    /// <summary>
    /// Registrant name changes stated on the cover page per unqualified CIK context: displayed
    /// <c>dei:EntityRegistrantName</c> (following CSS <c>-sec-ix-hidden</c> links when the tagged
    /// fact sits in <c>ix:hidden</c>) paired with <c>dei:EntityInformationFormerLegalOrRegisteredName</c>.
    /// Emitted only when both names are unambiguous and differ by normalized comparison key.
    /// </summary>
    private static List<ParsedCoverNameChange> ExtractCoverNameChanges(
        IDocument document,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces
    )
    {
        var nameElements = new List<(IElement Element, string LocalName, ParsedContext Context)>();
        var needsHiddenDisplayMap = false;
        foreach (var element in FindByLocalName(document, NonNumericLocalName))
        {
            var nil = element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil");
            if (nil == "1" || string.Equals(nil, "true", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = (element.GetAttribute("name") ?? "").Split(':');
            if (
                parts.Length != 2
                || parts[1] is not (EntityRegistrantName or EntityFormerName)
                || !IsSecDeiNamespace(namespaces.GetValueOrDefault(parts[0]))
            )
                continue;
            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (
                contextRef == null
                || !contexts.TryGetValue(contextRef, out var context)
                || string.IsNullOrWhiteSpace(context.ConsolidatedCik)
            )
                continue;
            if (IsInsideHidden(element))
                needsHiddenDisplayMap = true;
            nameElements.Add((element, parts[1], context));
        }

        if (nameElements.Count == 0)
            return [];

        var hiddenDisplayById = needsHiddenDisplayMap
            ? BuildHiddenDisplayMap(document)
            : new Dictionary<string, List<string>>(StringComparer.Ordinal);

        var registrantsByCik = new Dictionary<string, CoverNameAccumulator>(StringComparer.Ordinal);
        var formersByCik = new Dictionary<string, CoverNameAccumulator>(StringComparer.Ordinal);
        var eventDatesByCik = new Dictionary<string, HashSet<DateOnly>>(StringComparer.Ordinal);

        foreach (var (element, localName, context) in nameElements)
        {
            var cik = context.ConsolidatedCik;
            var resolved = ResolveDisplayedCoverName(element, hiddenDisplayById, out var ambiguous);
            var target = localName == EntityRegistrantName ? registrantsByCik : formersByCik;
            if (!target.TryGetValue(cik, out var accumulator))
                target[cik] = accumulator = new CoverNameAccumulator();
            if (ambiguous)
            {
                accumulator.Ambiguous = true;
                continue;
            }
            if (
                string.IsNullOrWhiteSpace(resolved)
                || CompanyNameCasing.IsCoverNamePlaceholderOrAddress(resolved)
            )
                continue;

            var key = CompanyNameCasing.ComparisonKey(resolved);
            if (key.Length == 0)
                continue;
            accumulator.Add(key, resolved);

            if (!eventDatesByCik.TryGetValue(cik, out var dates))
                eventDatesByCik[cik] = dates = [];
            dates.Add(context.End);
        }

        var results = new List<ParsedCoverNameChange>();
        foreach (var (cik, former) in formersByCik)
        {
            if (
                !former.TrySingle(out var formerKey, out var formerName)
                || !registrantsByCik.TryGetValue(cik, out var registrant)
                || !registrant.TrySingle(out var registrantKey, out var registrantName)
                || registrantKey == formerKey
            )
                continue;
            DateOnly? eventDate =
                eventDatesByCik.TryGetValue(cik, out var dates) && dates.Count == 1
                    ? dates.Single()
                    : null;
            results.Add(new ParsedCoverNameChange(cik, registrantName, formerName, eventDate));
        }
        return results;
    }

    private static string ResolveDisplayedCoverName(
        IElement element,
        Dictionary<string, List<string>> hiddenDisplayById,
        out bool ambiguous
    )
    {
        ambiguous = false;
        if (IsInsideHidden(element))
        {
            var id = element.GetAttribute("id")?.Trim();
            if (
                !string.IsNullOrEmpty(id)
                && hiddenDisplayById.TryGetValue(id, out var linkedTexts)
                && linkedTexts.Count > 0
            )
            {
                var distinctByKey = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var linked in linkedTexts)
                {
                    var key = CompanyNameCasing.ComparisonKey(linked);
                    if (key.Length > 0 && !distinctByKey.ContainsKey(key))
                        distinctByKey[key] = linked;
                }
                if (distinctByKey.Count > 1)
                {
                    ambiguous = true;
                    return null;
                }
                if (distinctByKey.Count == 1)
                    return distinctByKey.Values.Single();
            }
        }
        return CollapseWhitespace(element.TextContent);
    }

    private static Dictionary<string, List<string>> BuildHiddenDisplayMap(IDocument document) =>
        document
            .QuerySelectorAll("[style]")
            .Where(element => !IsInsideHidden(element))
            .Select(element =>
                (Id: ExtractHiddenReferenceId(element.GetAttribute("style")), Element: element)
            )
            .Where(link => !string.IsNullOrEmpty(link.Id))
            .Select(link => (link.Id, Text: CollapseWhitespace(link.Element.TextContent)))
            .Where(link => !string.IsNullOrEmpty(link.Text))
            .GroupBy(link => link.Id, link => link.Text, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

    private static string ExtractHiddenReferenceId(string style)
    {
        if (string.IsNullOrWhiteSpace(style))
            return null;
        foreach (var declaration in style.Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon <= 0)
                continue;
            var property = declaration[..colon].Trim();
            if (!property.Equals(HiddenDisplayCssProperty, StringComparison.OrdinalIgnoreCase))
                continue;
            var value = declaration[(colon + 1)..].Trim().Trim('"', '\'');
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }
        return null;
    }

    private static bool IsInsideHidden(IElement element)
    {
        for (var current = element?.ParentElement; current != null; current = current.ParentElement)
        {
            if (
                string.Equals(
                    current.LocalName,
                    HiddenLocalName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return true;
        }
        return false;
    }

    private sealed class CoverNameAccumulator
    {
        private readonly Dictionary<string, string> _byKey = new(StringComparer.Ordinal);
        public bool Ambiguous { get; set; }

        public void Add(string key, string display)
        {
            if (!_byKey.ContainsKey(key))
                _byKey[key] = display;
        }

        public bool TrySingle(out string key, out string display)
        {
            if (!Ambiguous && _byKey.Count == 1)
            {
                var single = _byKey.Single();
                key = single.Key;
                display = single.Value;
                return true;
            }
            key = null;
            display = null;
            return false;
        }
    }

    private static bool IsLegalEntityAxis(string axis, Dictionary<string, string> namespaces)
    {
        var parts = (axis ?? "").Split(':');
        return parts.Length == 2
            && parts[1] == "LegalEntityAxis"
            && IsSecDeiNamespace(namespaces.GetValueOrDefault(parts[0]));
    }

    // The axes SharesOutstandingProvider reads as share classes, by namespace: a prefix is the filer's choice.
    private static bool IsClassOfStockAxis(string axis, Dictionary<string, string> namespaces)
    {
        var parts = (axis ?? "").Split(':');
        if (
            parts.Length != 2
            || !Uri.TryCreate(
                namespaces.GetValueOrDefault(parts[0]),
                UriKind.Absolute,
                out var taxonomy
            )
        )
            return false;
        return parts[1] switch
        {
            "StatementClassOfStockAxis" => taxonomy.Host == "fasb.org"
                && taxonomy.AbsolutePath.StartsWith("/us-gaap/", StringComparison.Ordinal),
            "ClassesOfShareCapitalAxis" or "ClassesOfOrdinarySharesAxis" => taxonomy.Host
                == "xbrl.ifrs.org",
            _ => false,
        };
    }

    private static bool IsDeclaredName(string name, Dictionary<string, string> namespaces)
    {
        var parts = name.Split(':');
        return parts.Length == 2 && parts[1].Length > 0 && namespaces.ContainsKey(parts[0]);
    }

    private static bool IsSecDeiNamespace(string namespaceValue) =>
        Uri.TryCreate(namespaceValue, UriKind.Absolute, out var namespaceUri)
        && namespaceUri.Host == "xbrl.sec.gov"
        && namespaceUri.AbsolutePath.StartsWith("/dei/", StringComparison.Ordinal);

    /// <summary>
    /// Decodes an inline-XBRL boolean. A fixed-value transformation states its value in the format
    /// alone, so the rendered glyph is ignored (filers draw any box, letter or Wingdings character
    /// under it); the SEC ballot-box transformation reads the box; an untransformed fact must be
    /// the literal word. Any other format is not a boolean this parser can vouch for.
    /// </summary>
    private static bool TryDecodeBoolean(
        IElement element,
        Dictionary<string, string> namespaces,
        out bool value
    )
    {
        value = false;
        var text = CollapseWhitespace(element.TextContent);
        var format = element.GetAttribute("format");
        if (string.IsNullOrWhiteSpace(format))
            return bool.TryParse(text, out value);

        var formatParts = format.Split(':');
        if (formatParts.Length != 2)
            return false;
        var formatNamespace =
            ResolveNamespace(element, formatParts[0])
            ?? namespaces.GetValueOrDefault(formatParts[0]);
        if (
            !Uri.TryCreate(formatNamespace, UriKind.Absolute, out var formatUri)
            || !TransformationRegistryHosts.Contains(formatUri.Host)
        )
            return false;

        switch (formatParts[1].ToLowerInvariant())
        {
            case "fixed-true":
            case "booleantrue":
                value = true;
                return true;
            case "fixed-false":
            case "booleanfalse":
                value = false;
                return true;
            case "boolballotbox":
                if (text == BallotBox)
                    return true;
                if (text is BallotBoxWithCheck or BallotBoxWithX)
                {
                    value = true;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private static List<ParsedFiscalYearEnd> ExtractFiscalYearEnds(
        IDocument document,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces
    )
    {
        var observations = new List<ParsedFiscalYearEnd>();
        foreach (var element in FindByLocalName(document, NonNumericLocalName))
        {
            if (
                (element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil")) == "1"
                || string.Equals(
                    element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil"),
                    "true",
                    StringComparison.OrdinalIgnoreCase
                )
            )
                continue;
            var name = element.GetAttribute("name") ?? "";
            var parts = name.Split(':');
            if (
                parts.Length != 2
                || parts[1] != "CurrentFiscalYearEndDate"
                || !namespaces.TryGetValue(parts[0], out var namespaceValue)
                || !Uri.TryCreate(namespaceValue, UriKind.Absolute, out var namespaceUri)
                || namespaceUri.Host != "xbrl.sec.gov"
                || !namespaceUri.AbsolutePath.StartsWith("/dei/", StringComparison.Ordinal)
            )
                continue;
            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (
                contextRef == null
                || !contexts.TryGetValue(contextRef, out var context)
                || string.IsNullOrWhiteSpace(context.ConsolidatedCik)
            )
                continue;
            var format = element.GetAttribute("format");
            var formatParts = format?.Split(':');
            if (
                !string.IsNullOrWhiteSpace(format)
                && (formatParts?.Length != 2 || formatParts.Any(string.IsNullOrWhiteSpace))
            )
                continue;
            if (
                !FiscalYearEndValueParser.TryParse(
                    element.TextContent,
                    out var date,
                    formatParts?.Last(),
                    formatParts?.Length == 2 ? ResolveNamespace(element, formatParts[0]) : null
                )
            )
                continue;
            observations.Add(
                new ParsedFiscalYearEnd(
                    context.ConsolidatedCik,
                    context.Start,
                    context.End,
                    date.Month,
                    date.Day
                )
            );
        }
        return observations.Distinct().ToList();
    }

    /// <summary>
    /// Pairs the cover page's 12(b) registration facts into listings. Each
    /// registered security's title / symbol / exchange share one XBRL context
    /// (the per-security member on a class-of-stock axis, or the dimensionless
    /// context when only one security is registered), so grouping the three
    /// whitelisted <c>ix:nonNumeric</c> tags by <c>contextRef</c> reassembles
    /// the table's rows. The resolved context only names whose security a row is
    /// (its entity CIK and any legal-entity member); a row whose context is
    /// missing still becomes a listing. Only groups that carry a title become
    /// listings; a repeated rendering of the same fact in a context keeps the
    /// first non-empty value. The one row read without tags is the share a tagged
    /// right is attached to (<see cref="UntaggedShareRow"/>).
    /// </summary>
    private static List<ParsedSecurityListing> ExtractCoverListings(
        IDocument document,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces,
        CoverRegistrants registrants
    )
    {
        var byContext = new Dictionary<string, ParsedSecurityListing>(StringComparer.Ordinal);
        var contextOrder = new List<string>();
        var titleElements = new Dictionary<ParsedSecurityListing, IElement>();
        Dictionary<string, IElement> continuations = null;

        foreach (var element in FindByLocalName(document, NonNumericLocalName))
        {
            var name = element.GetAttribute("name");
            if (string.IsNullOrEmpty(name))
                continue;

            var isTitle = string.Equals(
                name,
                Security12bTitleName,
                StringComparison.OrdinalIgnoreCase
            );
            var isSymbol = string.Equals(
                name,
                TradingSymbolName,
                StringComparison.OrdinalIgnoreCase
            );
            var isExchange = string.Equals(
                name,
                SecurityExchangeName,
                StringComparison.OrdinalIgnoreCase
            );
            if (!isTitle && !isSymbol && !isExchange)
                continue;

            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (string.IsNullOrEmpty(contextRef))
                continue;

            byContext.TryGetValue(contextRef, out var listing);
            if (
                (isTitle && listing?.Title != null)
                || (isSymbol && listing?.TradingSymbol != null)
                || (isExchange && listing?.ExchangeName != null)
            )
            {
                listing.Conflicts |= CompareRepeat(
                    listing,
                    isTitle ? titleElements[listing] : null,
                    element,
                    isSymbol
                );
                continue;
            }

            var text = isTitle
                ? ReadCoverSecurityTitle(document, element, ref continuations)
                : CollapseWhitespace(element.TextContent);
            if (string.IsNullOrEmpty(text))
                continue;

            if (listing == null)
            {
                listing = new ParsedSecurityListing
                {
                    Context = ReadCoverContext(contextRef, contexts, namespaces, registrants),
                };
                if (contexts.TryGetValue(contextRef, out var context))
                    NameRegistrant(listing, context, namespaces, registrants);
                byContext[contextRef] = listing;
                contextOrder.Add(contextRef);
            }

            if (isTitle)
            {
                listing.Title = text;
                titleElements[listing] = element;
            }
            else if (isSymbol)
                listing.TradingSymbol = text;
            else
                listing.ExchangeName = text;
        }

        var listings = contextOrder
            .Select(id => byContext[id])
            .Where(listing => listing.Title != null)
            .ToList();
        var untaggedShares = listings
            .Select(listing => UntaggedShareRow(listing, titleElements[listing], listings))
            .Where(share => share != null)
            .ToList();
        listings.AddRange(untaggedShares);
        return listings;
    }

    // A context repeats its facts wherever the page shows them again. One that states another value for a field holds
    // several securities or a mistake; the first rendering keeps the field, and the disagreement is kept beside it.
    private static CoverFieldConflict CompareRepeat(
        ParsedSecurityListing listing,
        IElement titleElement,
        IElement repeat,
        bool isSymbol
    )
    {
        var text = CollapseWhitespace(repeat.TextContent);
        if (text == null)
            return CoverFieldConflict.None;
        if (titleElement != null)
            return SameText(CollapseWhitespace(titleElement.TextContent), text)
                ? CoverFieldConflict.None
                : CoverFieldConflict.Title;
        if (isSymbol)
            return
                SameText(listing.TradingSymbol, text)
                || TickerNormalizer.NormalizeIdentity(listing.TradingSymbol) is { } symbol
                    && symbol == TickerNormalizer.NormalizeIdentity(text)
                ? CoverFieldConflict.None
                : CoverFieldConflict.TradingSymbol;
        return SameText(listing.ExchangeName, text)
            ? CoverFieldConflict.None
            : CoverFieldConflict.ExchangeName;
    }

    private static bool SameText(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    // Filers split long 12(b) titles across ix:continuation chains, leave the tail outside
    // </ix:nonNumeric> in the same block, or wrap the remainder onto untagged table rows below.
    // Leaving the fragment truncated drops the trailing security noun ("Preferred Stock", "Notes")
    // and misclassifies depositary-share and debt listings as Other.
    private static string ReadCoverSecurityTitle(
        IDocument document,
        IElement titleElement,
        ref Dictionary<string, IElement> continuations
    )
    {
        string title = null;
        var continuedAt =
            titleElement.GetAttribute("continuedAt") ?? titleElement.GetAttribute("continuedat");
        var hasContinuation = !string.IsNullOrEmpty(continuedAt);
        if (hasContinuation)
        {
            continuations ??= BuildContinuationMap(document);
            title = ReadContinuedText(titleElement, continuations);
        }
        title ??= CollapseWhitespace(titleElement.TextContent);
        if (string.IsNullOrEmpty(title) || IsInsideHidden(titleElement) || hasContinuation)
            return title;

        // Recover trailing untagged text inside the same block only when no other inline XBRL element
        // or superscript footnote shares that block, so unrelated DEI facts, hidden nodes, and
        // continuations are never folded into the title.
        var block = FindNearestEnclosingBlock(titleElement);
        if (
            block != null
            && !HasOtherInlineXbrlOrFootnote(block, titleElement)
            && CollapseWhitespace(block.TextContent) is { } blockText
            && blockText.Length > title.Length
            && blockText.StartsWith(title, StringComparison.Ordinal)
        )
        {
            title = blockText;
        }

        return AppendContinuationRows(title, titleElement);
    }

    private static string AppendContinuationRows(string title, IElement titleElement)
    {
        if (!TitleNeedsContinuation(title))
            return title;

        var titleCell = FindEnclosingTableCell(titleElement);
        if (
            titleCell?.ParentElement is not { } titleRow
            || !string.Equals(titleRow.LocalName, "tr", StringComparison.OrdinalIgnoreCase)
            || HasOtherInlineXbrlElement(titleCell, titleElement)
        )
            return title;

        var titleCells = titleRow.Children.Where(IsTableCell).ToList();
        if (titleCells.Count < 2)
            return title;
        var col = titleCells.IndexOf(titleCell);
        if (col < 0)
            return title;

        var current = title;
        var nextRow = titleRow.NextElementSibling;
        for (
            var rowCount = 0;
            rowCount < MaxCoverTitleContinuationRows
                && nextRow != null
                && TitleNeedsContinuation(current);
            rowCount++, nextRow = nextRow.NextElementSibling
        )
        {
            if (
                !string.Equals(nextRow.LocalName, "tr", StringComparison.OrdinalIgnoreCase)
                || nextRow.QuerySelectorAll("*").Any(IsInlineXbrlElement)
            )
                break;

            // Requiring >= 2 cells with every non-title cell empty rejects both full-width colspan
            // footnote rows (1 cell) and untagged second security rows (symbol/exchange populated).
            var cells = nextRow.Children.Where(IsTableCell).ToList();
            if (cells.Count < 2 || col >= cells.Count)
                break;

            var continuationCell = cells[col];
            var continuation = CollapseWhitespace(continuationCell.TextContent);
            if (
                string.IsNullOrEmpty(continuation)
                || StartsWithFootnoteMarkup(continuationCell)
                || StartsWithFootnoteOrHeaderMarker(continuation)
                || !OtherCellsAreEmpty(cells, col)
            )
                break;

            current = current + " " + continuation;
        }

        return current;
    }

    // Only append untagged continuation rows while the accumulated title still lacks a recognized
    // security kind, leaves an unclosed parenthesis, or stops at a hanging connector/modifier.
    // A complete title like "Common Stock" never absorbs a following untagged row.
    private static bool TitleNeedsContinuation(string title) =>
        ListedSecurityClassifier.Classify(title) == ListedSecurityType.Other
        || HasUnclosedParenthesis(title)
        || EndsWithIncompleteConnector(title);

    private static bool HasUnclosedParenthesis(string text)
    {
        var depth = 0;
        foreach (var ch in text)
        {
            if (ch == '(')
                depth++;
            else if (ch == ')' && depth > 0)
                depth--;
        }
        return depth > 0;
    }

    private static bool EndsWithIncompleteConnector(string text) =>
        text.EndsWith(",", StringComparison.Ordinal)
        || text.EndsWith("-", StringComparison.Ordinal)
        || text.EndsWith(" of", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" due", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" per", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" and", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" or", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" in", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" for", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" the", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" a", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" to", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith(" with", StringComparison.OrdinalIgnoreCase);

    private static IElement FindNearestEnclosingBlock(IElement element)
    {
        for (var current = element.ParentElement; current != null; current = current.ParentElement)
        {
            if (
                string.Equals(
                    current.LocalName,
                    HiddenLocalName,
                    StringComparison.OrdinalIgnoreCase
                )
                || string.Equals(current.LocalName, "ix:header", StringComparison.OrdinalIgnoreCase)
            )
                return null;
            if (IsEnclosingBlock(current))
                return current;
        }
        return null;
    }

    private static IElement FindEnclosingTableCell(IElement element)
    {
        for (var current = element.ParentElement; current != null; current = current.ParentElement)
        {
            if (IsTableCell(current))
                return current;
            if (
                string.Equals(current.LocalName, "table", StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    current.LocalName,
                    HiddenLocalName,
                    StringComparison.OrdinalIgnoreCase
                )
                || string.Equals(current.LocalName, "ix:header", StringComparison.OrdinalIgnoreCase)
            )
                return null;
        }
        return null;
    }

    private static bool IsEnclosingBlock(IElement element) =>
        string.Equals(element.LocalName, "p", StringComparison.OrdinalIgnoreCase)
        || string.Equals(element.LocalName, "div", StringComparison.OrdinalIgnoreCase)
        || string.Equals(element.LocalName, "li", StringComparison.OrdinalIgnoreCase)
        || IsTableCell(element);

    private static bool IsTableCell(IElement element) =>
        string.Equals(element.LocalName, "td", StringComparison.OrdinalIgnoreCase)
        || string.Equals(element.LocalName, "th", StringComparison.OrdinalIgnoreCase);

    private static bool HasOtherInlineXbrlElement(IElement container, IElement titleElement) =>
        container
            .QuerySelectorAll("*")
            .Any(element => element != titleElement && IsInlineXbrlElement(element));

    private static bool HasOtherInlineXbrlOrFootnote(IElement container, IElement titleElement) =>
        container
            .QuerySelectorAll("*")
            .Any(element =>
                element != titleElement
                && (
                    IsInlineXbrlElement(element)
                    || (
                        string.Equals(element.LocalName, "sup", StringComparison.OrdinalIgnoreCase)
                        && !titleElement.Contains(element)
                    )
                )
            );

    private static bool IsInlineXbrlElement(IElement element) =>
        element.LocalName.StartsWith("ix:", StringComparison.OrdinalIgnoreCase);

    private static bool OtherCellsAreEmpty(List<IElement> cells, int titleColumn)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i != titleColumn && !string.IsNullOrEmpty(CollapseWhitespace(cells[i].TextContent)))
                return false;
        }
        return true;
    }

    private static bool StartsWithFootnoteMarkup(IElement cell)
    {
        INode current = cell;
        while (current != null)
        {
            INode firstContent = null;
            foreach (var child in current.ChildNodes)
            {
                if (child is IText textNode && string.IsNullOrWhiteSpace(textNode.Data))
                    continue;
                firstContent = child;
                break;
            }
            if (firstContent is not IElement element)
                return false;
            if (string.Equals(element.LocalName, "sup", StringComparison.OrdinalIgnoreCase))
                return true;
            current = element;
        }
        return false;
    }

    private static bool StartsWithFootnoteOrHeaderMarker(string text)
    {
        if (text[0] is '*' or '†' or '‡')
            return true;
        if (text[0] == '(')
        {
            var i = 1;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
                i++;
            if (i > 1 && i < text.Length && text[i] == ')')
                return true;
        }
        else if (char.IsAsciiDigit(text[0]))
        {
            var i = 1;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
                i++;
            if (
                i < text.Length
                && text[i] is ')' or '.'
                && (i + 1 == text.Length || text[i + 1] == ' ')
            )
                return true;
        }
        return text.StartsWith("Note:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Notes:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Securities registered", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Title of", StringComparison.OrdinalIgnoreCase)
            || (
                text.StartsWith("None", StringComparison.OrdinalIgnoreCase)
                && (text.Length == 4 || !char.IsLetter(text[4]))
            );
    }

    // Some covers tag only the right's row and leave the share's row above it as plain text, so the tags
    // alone would name the line after the right. The share is read from the right's own table, and only
    // when a row there shows the same symbol beside a title that names a share.
    private static ParsedSecurityListing UntaggedShareRow(
        ParsedSecurityListing right,
        IElement titleElement,
        List<ParsedSecurityListing> tagged
    )
    {
        var symbol = TickerNormalizer.NormalizeIdentity(right.TradingSymbol);
        if (
            symbol == null
            || ListedSecurityClassifier.Classify(right.Title) != ListedSecurityType.Rights
            || tagged.Any(other =>
                TickerNormalizer.NormalizeIdentity(other.TradingSymbol) == symbol
                && AttachedRight.YieldsTo(right.Title, other.Title)
            )
            || titleElement.Closest("table") is not { } table
        )
            return null;

        var title = table
            .QuerySelectorAll("tr")
            .Select(row =>
                row.Children.Select(cell => CollapseWhitespace(cell.TextContent))
                    .Where(text => text != null)
                    .ToList()
            )
            .Where(cells =>
                cells.Skip(1).Any(text => TickerNormalizer.NormalizeIdentity(text) == symbol)
                && AttachedRight.YieldsTo(right.Title, cells[0])
            )
            .Select(cells => cells[0])
            .FirstOrDefault();
        return title == null
            ? null
            : new ParsedSecurityListing
            {
                Title = title,
                TradingSymbol = right.TradingSymbol,
                ExchangeName = right.ExchangeName,
                FilerCik = right.FilerCik,
                RegistrantCik = right.RegistrantCik,
                IsCoRegistrantRow = right.IsCoRegistrantRow,
                IsSoleCoRegistrantRow = right.IsSoleCoRegistrantRow,
                Context = new ParsedCoverContext
                {
                    FilerCik = right.Context.FilerCik,
                    RegistrantEvidence = right.Context.RegistrantEvidence,
                    RegistrantCik = right.Context.RegistrantCik,
                    ClassEvidence = CoverClassEvidence.UntaggedRow,
                },
            };
    }

    // A combined cover's contexts all name the filer CIK, and filers tag the 12(b) rows of every
    // registrant on class axes alone, so the context's CIK names the owner only when the cover
    // names no co-registrant. Otherwise only a legal-entity member ties a row to one registrant;
    // the rest stay open for the caller to settle from other evidence.
    private static void NameRegistrant(
        ParsedSecurityListing listing,
        ParsedContext context,
        Dictionary<string, string> namespaces,
        CoverRegistrants registrants
    )
    {
        listing.FilerCik = context.FilerCik;
        var member = context
            .Dimensions.FirstOrDefault(dimension => IsLegalEntityAxis(dimension.Axis, namespaces))
            ?.Member;
        listing.IsCoRegistrantRow = member != null;
        if (member != null && registrants.CiksByMember.TryGetValue(member, out var memberCik))
            listing.RegistrantCik = memberCik;
        // A member that is no registrant here is a subsidiary's or trust's security the filer registers.
        else if (registrants.Members.Count == 0)
            listing.RegistrantCik = CikNormalizer.Canonicalize(context.FilerCik);
        else if (
            member != null
            && registrants.Members.Count == 1
            && registrants.Members.Contains(member)
        )
            listing.IsSoleCoRegistrantRow = true;
    }

    /// <summary>
    /// What one cover statement's context proves by itself. A combined cover leaves its 12(b) rows open unless a
    /// legal-entity member names their registrant (<see cref="NameRegistrant"/>); a share count on the unqualified
    /// context is the reporting entity's own.
    /// </summary>
    private static ParsedCoverContext ReadCoverContext(
        string contextRef,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces,
        CoverRegistrants registrants,
        bool isShareCount = false
    )
    {
        if (!contexts.TryGetValue(contextRef, out var context) || context.IsRepeated)
            return new ParsedCoverContext { ContextId = contextRef };

        var owner = new ParsedSecurityListing();
        NameRegistrant(owner, context, namespaces, registrants);
        var registrantCik =
            owner.RegistrantCik
            ?? (isShareCount ? CikNormalizer.Canonicalize(context.ConsolidatedCik) : null);
        var classes = context
            .Dimensions.Where(dimension => IsClassOfStockAxis(dimension.Axis, namespaces))
            .ToList();
        var evidence = classes.Count switch
        {
            0 => context.HasUnreadQualifier
                ? CoverClassEvidence.Unresolved
                : CoverClassEvidence.NotStated,
            1 => IsDeclaredName(classes[0].Member, namespaces)
                ? CoverClassEvidence.Stated
                : CoverClassEvidence.Unresolved,
            _ => CoverClassEvidence.Ambiguous,
        };
        var stated = evidence == CoverClassEvidence.Stated ? classes[0] : null;
        return new ParsedCoverContext
        {
            ContextId = contextRef,
            PeriodStart = context.Start,
            PeriodEnd = context.End,
            IsInstant = context.IsInstant,
            Dimensions = context.Dimensions,
            FilerCik = context.FilerCik,
            LegalEntityMember = context
                .Dimensions.FirstOrDefault(dimension =>
                    IsLegalEntityAxis(dimension.Axis, namespaces)
                )
                ?.Member,
            RegistrantEvidence =
                registrantCik != null ? CoverRegistrantEvidence.Stated
                : owner.IsSoleCoRegistrantRow ? CoverRegistrantEvidence.SoleCoRegistrant
                : CoverRegistrantEvidence.Unresolved,
            RegistrantCik = registrantCik,
            ClassEvidence = evidence,
            ClassAxis = stated?.Axis,
            ClassMember = stated?.Member,
        };
    }

    private static bool IsCoverShareCount(IElement element, Dictionary<string, string> namespaces)
    {
        var parts = (element.GetAttribute("name") ?? "").Split(':');
        return parts.Length == 2
            && parts[1] == EntityCommonStockName
            && IsSecDeiNamespace(namespaces.GetValueOrDefault(parts[0]));
    }

    /// <summary>
    /// The cover's share counts, one per context and unit. Renderings a single amount explains are one count, as they
    /// are for every fact (<see cref="XbrlDuplicateFacts"/>); otherwise each value stays and is marked, since only
    /// document order could choose between them.
    /// </summary>
    private static List<ParsedCoverShareCount> ReadCoverShareCounts(
        List<IElement> elements,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> units,
        Dictionary<string, string> namespaces,
        CoverRegistrants registrants
    )
    {
        var counts = new List<ParsedCoverShareCount>();
        var renderings = elements
            .Select(element =>
                (
                    ContextRef: element.GetAttribute("contextRef")
                        ?? element.GetAttribute("contextref"),
                    Unit: units.GetValueOrDefault(
                        element.GetAttribute("unitRef") ?? element.GetAttribute("unitref") ?? ""
                    ),
                    Element: element
                )
            )
            .Where(rendering => !string.IsNullOrEmpty(rendering.ContextRef));
        foreach (var group in renderings.GroupBy(r => (r.ContextRef, r.Unit)))
        {
            var context = ReadCoverContext(
                group.Key.ContextRef,
                contexts,
                namespaces,
                registrants,
                isShareCount: true
            );
            var facts = group
                .Select(rendering => ReadShareCount(rendering.Element, rendering.Unit))
                .ToList();
            var agreed = facts.Contains(null)
                ? null
                : XbrlDuplicateFacts.MostPreciseConsistent(facts, fact => fact);
            var values = agreed != null ? [agreed] : facts.DistinctBy(fact => fact?.Value).ToList();
            counts.AddRange(
                values.Select(fact => new ParsedCoverShareCount
                {
                    Context = context,
                    Value = fact?.Value,
                    Unit = group.Key.Unit,
                    Decimals = fact?.Decimals,
                    Conflicts =
                        values.Count > 1 ? CoverFieldConflict.ShareCount : CoverFieldConflict.None,
                })
            );
        }
        return counts;
    }

    private static ParsedXbrlFact ReadShareCount(IElement element, string unit)
    {
        var nil = element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil");
        if (
            nil == "1"
            || string.Equals(nil, "true", StringComparison.OrdinalIgnoreCase)
            || !TryDecodeValue(element, unit, out var value, out _, out _, out _)
        )
            return null;
        return new ParsedXbrlFact
        {
            Value = value,
            Decimals = XbrlValueParser.ParseDecimals(element.GetAttribute("decimals")),
        };
    }

    /// <summary>
    /// Reads which registrants the cover names from the <c>dei:EntityCentralIndexKey</c> and
    /// <c>dei:EntityFileNumber</c> facts of its dimensionless context and of every context whose
    /// only dimension is a <c>dei:LegalEntityAxis</c> member. A member context that states only the
    /// filer's own CIK restates the filer; one stating a CIK another member also states, or several
    /// CIKs, is a co-registrant no member CIK is mapped for, though its CIKs still count among the
    /// cover's registrants. A member stating only a file number the filer does not state is a
    /// co-registrant whose CIK the cover never gives.
    /// </summary>
    private static CoverRegistrants ReadCoverRegistrants(
        IDocument document,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> namespaces
    )
    {
        var filerCiks = new HashSet<string>(StringComparer.Ordinal);
        var filerFileNumbers = new HashSet<string>(StringComparer.Ordinal);
        var memberCiks = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var memberFileNumbers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var memberContextCiks = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var element in FindByLocalName(document, NonNumericLocalName))
        {
            var parts = (element.GetAttribute("name") ?? "").Split(':');
            if (
                parts.Length != 2
                || parts[1] is not (EntityCentralIndexKeyName or EntityFileNumberName)
                || !IsSecDeiNamespace(namespaces.GetValueOrDefault(parts[0]))
            )
                continue;
            var contextRef =
                element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
            if (contextRef == null || !contexts.TryGetValue(contextRef, out var context))
                continue;
            var isCik = parts[1] == EntityCentralIndexKeyName;
            var value = CollapseWhitespace(element.TextContent);
            if (isCik)
                value = CikNormalizer.Canonicalize(value);
            if (value == null)
                continue;

            if (context.Dimensions.Count == 0)
            {
                (isCik ? filerCiks : filerFileNumbers).Add(value);
                continue;
            }
            if (
                context.Dimensions.Count != 1
                || !IsLegalEntityAxis(context.Dimensions[0].Axis, namespaces)
            )
                continue;
            var member = context.Dimensions[0].Member;
            AddTo(isCik ? memberCiks : memberFileNumbers, member, value);
            if (CikNormalizer.Canonicalize(context.FilerCik) is { } contextCik)
                AddTo(memberContextCiks, member, contextCik);
        }

        // A cover that states no dei:EntityCentralIndexKey still names its filer on its contexts.
        if (filerCiks.Count == 0)
            filerCiks.UnionWith(
                contexts
                    .Values.Where(context => context.Dimensions.Count == 0)
                    .Select(context => CikNormalizer.Canonicalize(context.FilerCik))
                    .Where(cik => cik != null)
            );
        var filerCik = filerCiks.Count == 1 ? filerCiks.Single() : null;
        var registrants = new CoverRegistrants { FilerCik = filerCik };
        var statedByMembers = memberCiks
            .Values.SelectMany(ciks => ciks)
            .GroupBy(cik => cik, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var member in memberCiks.Keys.Union(memberFileNumbers.Keys))
        {
            var ciks = memberCiks.GetValueOrDefault(member) ?? [];
            var contextCiks = memberContextCiks.GetValueOrDefault(member) ?? [];
            if (ciks.Count > 0)
            {
                if (ciks.All(cik => cik == filerCik || contextCiks.Contains(cik)))
                    continue;
                registrants.Members.Add(member);
                registrants.CoRegistrantCiks.UnionWith(ciks);
                if (ciks.Count == 1 && statedByMembers[ciks.Single()] == 1)
                    registrants.CiksByMember[member] = ciks.Single();
            }
            else
            {
                var ownFileNumbers = (memberFileNumbers.GetValueOrDefault(member) ?? [])
                    .Where(number => !filerFileNumbers.Contains(number))
                    .ToList();
                if (ownFileNumbers.Count == 0)
                    continue;
                registrants.Members.Add(member);
                registrants.FileNumbersWithoutCik.UnionWith(ownFileNumbers);
            }
        }
        return registrants;
    }

    private static void AddTo(
        Dictionary<string, HashSet<string>> values,
        string member,
        string value
    )
    {
        if (!values.TryGetValue(member, out var set))
            values[member] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(value);
    }

    // Cover-page text values are short strings, but escaped titles can carry
    // nested markup whose TextContent folds in newlines and runs of spaces.
    private static string CollapseWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return string.Join(' ', value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ResolveNamespace(IElement element, string prefix)
    {
        for (var current = element; current != null; current = current.ParentElement)
        {
            var attribute = current.Attributes.FirstOrDefault(a =>
                a.Name.Equals("xmlns:" + prefix, StringComparison.OrdinalIgnoreCase)
            );
            if (attribute != null)
                return attribute.Value;
        }
        return null;
    }

    /// <summary>
    /// Prefix → namespace URI map from every <c>xmlns:*</c> declaration in the
    /// document (filers declare them on <c>html</c>, but nothing forbids deeper
    /// placement). Case-insensitive because the HTML parser lowercases attribute
    /// names while <c>name</c> attribute values keep the author's prefix casing.
    /// Duplicate declarations keep the first URI seen — scoped redefinition of a
    /// taxonomy prefix does not occur in EDGAR filings.
    /// </summary>
    private static Dictionary<string, string> BuildNamespaceMap(IDocument document)
    {
        var namespaces = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in document.All)
        {
            foreach (var attribute in element.Attributes)
            {
                if (!attribute.Name.StartsWith("xmlns:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var prefix = attribute.Name.Substring("xmlns:".Length);
                if (prefix.Length == 0 || string.IsNullOrEmpty(attribute.Value))
                    continue;
                namespaces.TryAdd(prefix, attribute.Value.Trim());
            }
        }
        return namespaces;
    }

    private static IEnumerable<IElement> FindByLocalName(IParentNode root, string localName) =>
        root.QuerySelectorAll("*")
            .Where(e => string.Equals(e.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, ParsedContext> BuildContextMap(IDocument document)
    {
        var contexts = new Dictionary<string, ParsedContext>(StringComparer.Ordinal);

        foreach (var contextElement in FindByLocalName(document, ContextLocalName))
        {
            var id = contextElement.GetAttribute("id");
            if (string.IsNullOrEmpty(id))
                continue;

            var period = FindFirstChildByLocalName(contextElement, PeriodLocalName);
            if (period == null)
                continue;

            if (!TryParsePeriod(period, out var isInstant, out var start, out var end))
                continue;

            var dimensions = ExtractDimensions(contextElement);
            var entity = FindFirstChildByLocalName(contextElement, "xbrli:entity");
            var identifier =
                entity == null ? null : FindFirstChildByLocalName(entity, "xbrli:identifier");
            var qualifiers = FindByLocalName(contextElement, "xbrli:segment")
                .Concat(FindByLocalName(contextElement, "xbrli:scenario"))
                .ToList();
            var unqualified = qualifiers.Count == 0;
            var isRepeated = contexts.ContainsKey(id);
            var scheme = identifier?.GetAttribute("scheme");
            var cik =
                unqualified && scheme == "http://www.sec.gov/CIK"
                    ? identifier.TextContent?.Trim()
                    : null;
            // A European report states the same unqualified identity under the ISO 17442 scheme.
            var lei =
                unqualified && scheme == "http://standards.iso.org/iso/17442"
                    ? identifier.TextContent?.Trim()
                    : null;
            var filerCik =
                scheme == "http://www.sec.gov/CIK" ? identifier.TextContent?.Trim() : null;
            // Repeated IDs across concatenated exhibits cannot prove one source context.
            if (isRepeated)
            {
                cik = null;
                lei = null;
                filerCik = null;
            }
            contexts[id] = new ParsedContext(
                isInstant,
                start,
                end,
                dimensions,
                cik,
                lei,
                filerCik,
                isRepeated,
                qualifiers.SelectMany(qualifier => qualifier.Children).Count() != dimensions.Count
            );
        }

        return contexts;
    }

    private static IElement FindFirstChildByLocalName(IElement parent, string localName) =>
        parent.Children.FirstOrDefault(c =>
            string.Equals(c.LocalName, localName, StringComparison.OrdinalIgnoreCase)
        );

    private static bool TryParsePeriod(
        IElement period,
        out bool isInstant,
        out DateOnly start,
        out DateOnly end
    )
    {
        if (TryParseChildDate(period, InstantLocalName, out var instantDate))
        {
            isInstant = true;
            start = instantDate;
            end = instantDate;
            return true;
        }

        if (
            TryParseChildDate(period, StartDateLocalName, out var startDate)
            && TryParseChildDate(period, EndDateLocalName, out var endDate)
        )
        {
            isInstant = false;
            start = startDate;
            end = endDate;
            return true;
        }

        isInstant = false;
        start = default;
        end = default;
        return false;
    }

    private static bool TryParseChildDate(IElement parent, string localName, out DateOnly date)
    {
        date = default;
        var child = FindFirstChildByLocalName(parent, localName);
        return child != null
            && DateOnly.TryParse(
                child.TextContent.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date
            );
    }

    private static List<ParsedXbrlDimension> ExtractDimensions(IElement contextElement)
    {
        var dimensions = new List<ParsedXbrlDimension>();
        foreach (var member in contextElement.QuerySelectorAll("*").Where(IsExplicitMember))
        {
            var axis = member.GetAttribute("dimension");
            var memberValue = member.TextContent?.Trim();
            if (string.IsNullOrEmpty(axis) || string.IsNullOrEmpty(memberValue))
                continue;
            dimensions.Add(new ParsedXbrlDimension { Axis = axis, Member = memberValue });
        }
        return dimensions;
    }

    // Some ESEF authoring tools bind the dimension namespace as the member's default
    // namespace (on the member or an enclosing scenario) instead of the xbrldi prefix.
    private static bool IsExplicitMember(IElement element) =>
        string.Equals(
            element.LocalName,
            ExplicitMemberLocalName,
            StringComparison.OrdinalIgnoreCase
        )
        || (
            string.Equals(element.LocalName, "explicitmember", StringComparison.OrdinalIgnoreCase)
            && ResolveDefaultNamespace(element) == DimensionsNamespace
        );

    private static string ResolveDefaultNamespace(IElement element)
    {
        for (var current = element; current != null; current = current.ParentElement)
        {
            var value = current.GetAttribute("xmlns");
            if (value != null)
                return value;
        }
        return null;
    }

    private static Dictionary<string, string> BuildUnitMap(IDocument document)
    {
        var units = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var unitElement in FindByLocalName(document, UnitLocalName))
        {
            var id = unitElement.GetAttribute("id");
            if (string.IsNullOrEmpty(id))
                continue;
            var resolved = ResolveUnit(unitElement);
            if (resolved == null)
                continue;
            units[id] = resolved;
        }
        return units;
    }

    private static string ResolveUnit(IElement unitElement)
    {
        var divide = FindFirstChildByLocalName(unitElement, DivideLocalName);
        if (divide != null)
        {
            var numerator = FindFirstChildByLocalName(divide, NumeratorLocalName);
            var denominator = FindFirstChildByLocalName(divide, DenominatorLocalName);
            var numeratorMeasure =
                numerator == null
                    ? null
                    : FindFirstChildByLocalName(numerator, MeasureLocalName)?.TextContent;
            var denominatorMeasure =
                denominator == null
                    ? null
                    : FindFirstChildByLocalName(denominator, MeasureLocalName)?.TextContent;
            if (string.IsNullOrEmpty(numeratorMeasure) || string.IsNullOrEmpty(denominatorMeasure))
                return null;
            var numeratorLocal = XbrlValueParser.StripPrefix(numeratorMeasure.Trim());
            var denominatorLocal = XbrlValueParser.StripPrefix(denominatorMeasure.Trim());
            if (numeratorLocal == null || denominatorLocal == null)
                return null;
            return $"{numeratorLocal}/{denominatorLocal}";
        }

        var measure = FindFirstChildByLocalName(unitElement, MeasureLocalName);
        var measureValue = measure?.TextContent?.Trim();
        if (string.IsNullOrEmpty(measureValue))
            return null;
        return XbrlValueParser.StripPrefix(measureValue);
    }

    private static bool TryParseFact(
        IElement element,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> units,
        Dictionary<string, string> namespaces,
        out ParsedXbrlFact fact,
        out UnreadableXbrlFigure unreadable
    )
    {
        fact = null;
        unreadable = null;

        var contextRef = element.GetAttribute("contextRef") ?? element.GetAttribute("contextref");
        var unitRef = element.GetAttribute("unitRef") ?? element.GetAttribute("unitref");
        var name = element.GetAttribute("name");
        if (
            string.IsNullOrEmpty(contextRef)
            || string.IsNullOrEmpty(unitRef)
            || string.IsNullOrEmpty(name)
        )
            return false;

        // xsi:nil="true" appears as a flat attribute in HTML-parsed iXBRL —
        // AngleSharp doesn't preserve the xsi: prefix on attributes the way
        // it does on elements, so check both shapes defensively.
        var nilAttribute = element.GetAttribute("xsi:nil") ?? element.GetAttribute("nil");
        if (string.Equals(nilAttribute, "true", StringComparison.OrdinalIgnoreCase))
            return false;

        var colonIdx = name.IndexOf(':');
        if (colonIdx <= 0 || colonIdx >= name.Length - 1)
            return false;
        var taxonomy = name.Substring(0, colonIdx);
        var tag = name.Substring(colonIdx + 1);

        if (!contexts.TryGetValue(contextRef, out var context))
            return false;
        if (!units.TryGetValue(unitRef, out var unit))
            return false;

        var read = TryDecodeValue(
            element,
            unit,
            out var value,
            out var loneGroup,
            out var earlierReadValue,
            out var isRefused
        );
        if (!read && !isRefused)
            return false;

        var (format, formatIsRegistered) = ReadFormat(element, namespaces);
        fact = new ParsedXbrlFact
        {
            Taxonomy = taxonomy,
            Tag = tag,
            Namespace = namespaces.GetValueOrDefault(taxonomy),
            Unit = unit,
            Value = value,
            IsInstant = context.IsInstant,
            PeriodStart = context.Start,
            PeriodEnd = context.End,
            Dimensions = context.Dimensions,
            ConsolidatedCik = context.ConsolidatedCik,
            ConsolidatedLei = context.ConsolidatedLei,
            Decimals = XbrlValueParser.ParseDecimals(element.GetAttribute("decimals")),
            FiledScale = TryReadScale(element, out var scale) ? scale : null,
            FiledFormat = format,
            FiledFormatIsRegistered = formatIsRegistered,
            LoneGroup = loneGroup,
            PrintedUnit =
                context.Dimensions.Count == 0 && PerShareScale.Judges(taxonomy, tag, unit)
                    ? PrintedPerShareUnitReader.Read(element, tag, unit)
                    : PrintedPerShareUnit.None,
            EarlierReadValue = earlierReadValue,
        };
        if (read)
            return true;
        unreadable = new UnreadableXbrlFigure(fact, element.TextContent.Trim());
        fact = null;
        return false;
    }

    private static (string LocalName, bool IsRegistered) ReadFormat(
        IElement element,
        Dictionary<string, string> namespaces
    )
    {
        var format = element.GetAttribute("format")?.Trim();
        if (string.IsNullOrEmpty(format))
            return (null, false);
        var parts = format.Split(':');
        if (parts.Length != 2)
            return (format, false);
        var formatNamespace =
            namespaces.GetValueOrDefault(parts[0]) ?? ResolveNamespace(element, parts[0]);
        return (
            parts[1],
            Uri.TryCreate(formatNamespace, UriKind.Absolute, out var uri)
                && TransformationRegistryHosts.Contains(uri.Host)
        );
    }

    private static bool TryDecodeValue(IElement element, out decimal value) =>
        TryDecodeValue(element, null, out value, out _, out _, out _);

    private static bool TryDecodeValue(
        IElement element,
        string unit,
        out decimal value,
        out LoneGroupSeparator loneGroup,
        out decimal? earlierReadValue,
        out bool isRefused
    )
    {
        value = 0m;
        loneGroup = LoneGroupSeparator.None;
        earlierReadValue = null;
        isRefused = false;

        var raw = element.TextContent?.Trim();
        if (string.IsNullOrEmpty(raw))
            return false;

        var format = element.GetAttribute("format") ?? string.Empty;

        // Format hints that the value is a hard-coded zero (numdash /
        // zerodash → "—", fixed-zero → literal 0). Every transformation
        // registry spells it differently (TR1 numdash, TR2/TR3 zerodash,
        // TR4+ fixed-zero); consumers expect 0, not a parse failure on the
        // dash glyph.
        if (
            format.EndsWith("numdash", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith("zerodash", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith("fixed-zero", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith("fixedzero", StringComparison.OrdinalIgnoreCase)
        )
        {
            return TryApplyScaleAndSign(0m, element, out value);
        }

        var parenthesised = raw.StartsWith('(') && raw.EndsWith(')');
        if (parenthesised)
            raw = raw.Substring(1, raw.Length - 2).Trim();

        // European decimal notation: TR2/TR3 call it "numcommadecimal", TR4+
        // renamed it "num-comma-decimal" (plus the "-apos" grouping variant).
        // Missing the hyphenated spellings routes "1.234,56" through the
        // comma-grouping path, silently misreading it as 1.23456.
        var commaDecimal =
            format.EndsWith("numcommadecimal", StringComparison.OrdinalIgnoreCase)
            || format.Contains("num-comma-decimal", StringComparison.OrdinalIgnoreCase);

        var digits = StripGlyphs(raw);
        var fit = SeparatorFit.AsDeclared;
        if (commaDecimal || IsDotDecimal(format))
        {
            // One separator left at the end ("1.234,") closes the figure and says nothing about its digits.
            if (digits.EndsWith('.') || digits.EndsWith(','))
                digits = digits[..^1];
            fit = FitSeparators(
                digits,
                raw,
                commaDecimal,
                unit,
                TryReadScale(element, out var filedScale) ? filedScale : 0,
                out loneGroup
            );
        }
        if (
            fit != SeparatorFit.AsDeclared
            && TryParseDigits(digits, commaDecimal, out var earlier)
            && TryApplyScaleAndSign(
                parenthesised && element.GetAttribute("sign") != "-" ? -earlier : earlier,
                element,
                out var earlierValue
            )
        )
            earlierReadValue = earlierValue;
        if (fit == SeparatorFit.Refused)
        {
            isRefused = true;
            return false;
        }
        var decimalIsComma = fit == SeparatorFit.GroupingIsDecimal ? !commaDecimal : commaDecimal;
        if (!TryParseDigits(digits, decimalIsComma, out var parsed))
            return false;

        // Accounting parentheses and the sign="-" attribute are two encodings of
        // the same negativity; applying both would double-negate into a positive.
        // Negate for parentheses only when sign="-" is absent (TryApplyScaleAndSign
        // applies the sign negation).
        var signNegative = string.Equals(
            element.GetAttribute("sign"),
            "-",
            StringComparison.Ordinal
        );
        if (parenthesised && !signNegative)
            parsed = -parsed;

        return TryApplyScaleAndSign(parsed, element, out value);
    }

    private enum SeparatorFit
    {
        AsDeclared,
        GroupingIsDecimal,
        Refused,
    }

    // The Indian formats ("-in") group by two and keep the tolerant path, as every format not named here does.
    private static bool IsDotDecimal(string format) =>
        format.EndsWith("numdotdecimal", StringComparison.OrdinalIgnoreCase)
        || format.EndsWith("num-dot-decimal", StringComparison.OrdinalIgnoreCase)
        || format.EndsWith("num-dot-decimal-apos", StringComparison.OrdinalIgnoreCase);

    // Filers declare a format their text does not follow: Martela's FY2020 report files a loss per share of 1,16 as
    // dot-decimal, and stripping the comma read 116. The digits around the separators say which reading is possible;
    // the rows below were each checked against other filings of the same figures. A shape that can only be a whole
    // number keeps the declared reading, one that can only be a decimal number is read as one, and one that can be
    // either or neither gives no fact.
    private static SeparatorFit FitSeparators(
        string text,
        string printed,
        bool commaDecimal,
        string unit,
        int scale,
        out LoneGroupSeparator loneGroup
    )
    {
        loneGroup = LoneGroupSeparator.None;
        var (grouping, point) = commaDecimal ? ('.', ',') : (',', '.');
        var unsigned = text.TrimStart('-', '+');
        // A word ("n.a.") is no number under either reading.
        if (unsigned.Any(c => !char.IsAsciiDigit(c) && c != grouping && c != point))
            return SeparatorFit.AsDeclared;
        var pointAt = unsigned.IndexOf(point);
        if (pointAt >= 0 && unsigned.AsSpan(pointAt + 1).IndexOfAny(grouping, point) >= 0)
            return SeparatorFit.Refused;
        var groups = (pointAt < 0 ? unsigned : unsigned[..pointAt]).Split(grouping);
        if (groups.Length == 1)
            return SeparatorFit.AsDeclared;
        if (pointAt < 0 && groups.Length == 2 && groups[0].Length > 0 && groups[1].Length != 3)
            return FitLoneSeparator(groups[0], groups[1], printed, unit, scale);

        // Digits are missing or doubled: the tag starts after the first digits (",241,133" on 2,241,133), ends before
        // the last ("3,086,17" on 3,086,172), or the number is a misprint ("9,9999,990" for 9,999,990). A group cut
        // short before a whole one is lakhs and crores ("12,34,567") or a slip that loses no digit ("1,0,700,955").
        if (groups[0].Length == 0 || groups[^1].Length != 3 || groups[1..^1].Any(g => g.Length > 3))
            return SeparatorFit.Refused;
        if (pointAt < 0 && groups.Length == 2)
            loneGroup = groups[0] switch
            {
                "0" => LoneGroupSeparator.AfterZero,
                { Length: <= 3 } => LoneGroupSeparator.AfterDigits,
                _ => LoneGroupSeparator.None,
            };
        return SeparatorFit.AsDeclared;
    }

    // One grouping separator that is not followed by three digits.
    private static SeparatorFit FitLoneSeparator(
        string before,
        string after,
        string printed,
        string unit,
        int scale
    )
    {
        var perShare = PerShareScale.IsMoneyPerShare(unit);
        // One or two digits are no group ("1,16"), nothing is grouped after a lone zero ("0,3128"), and "1,0748" on
        // a figure per share is more decimals, not ten thousand.
        if (after.Length <= 2 || before.All(c => c == '0') || perShare)
        {
            // Some filers knew their reader dropped the separator and chose the scale to make up for it: 22,21 at
            // scale -2, 738,2 at scale 5. A percentage is filed at scale -2 as a matter of course.
            if (!IsPercentageUnit(unit) && scale % 3 != 0 && (scale + after.Length) % 3 == 0)
                return SeparatorFit.AsDeclared;
            // "26, 27" on an amount in millions is the note column, tagged in place of the amount.
            if (scale != 0 && PerShareScale.IsMoney(unit) && NoteNumbers.IsMatch(printed))
                return SeparatorFit.Refused;
            return SeparatorFit.GroupingIsDecimal;
        }
        // Two whole groups that lost the separator between them: "28,311612".
        return after.Length == 6 ? SeparatorFit.AsDeclared : SeparatorFit.Refused;
    }

    private static readonly Regex NoteNumbers = new(
        @"^\d{1,2}[.,]\s+\d\s?\d$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
    );

    // "pure", or a single measure of the filer's own that is neither money nor shares.
    private static bool IsPercentageUnit(string unit) =>
        unit != null && !unit.Contains('/') && unit != "shares" && !PerShareScale.IsMoney(unit);

    // Collapses thousands separators and aligns the decimal one to '.' so InvariantCulture parsing succeeds
    // regardless of the document's locale.
    private static bool TryParseDigits(string digits, bool commaDecimal, out decimal value) =>
        decimal.TryParse(
            commaDecimal
                ? digits.Replace(".", string.Empty).Replace(',', '.')
                : digits.Replace(",", string.Empty),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out value
        );

    private static string StripGlyphs(string raw)
    {
        // Strip currency / spacing / apostrophe-grouping glyphs filers
        // routinely use ($, NBSP, narrow NBSP, thin spaces, Swiss-style
        // apostrophes).
        var buffer = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            switch (ch)
            {
                case ' ':
                case NoBreakSpace:
                case NarrowNoBreakSpace:
                case ThinSpace:
                case Apostrophe:
                case RightSingleQuote:
                case '$':
                case '€':
                case '£':
                case '¥':
                    continue;
            }
            buffer.Append(ch);
        }
        return buffer.ToString();
    }

    private static bool TryReadScale(IElement element, out int scale) =>
        int.TryParse(
            element.GetAttribute("scale"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out scale
        );

    private static bool TryApplyScaleAndSign(decimal parsed, IElement element, out decimal value)
    {
        value = 0m;
        if (TryReadScale(element, out var scale))
        {
            // Positive scale shifts the value up; negative shifts down.
            // We use Pow over a literal multiplier so non-trivial scales
            // (e.g. 6 for "in millions") survive without precision loss.
            // A scale large enough to drive Math.Pow(10, scale) — or the
            // subsequent multiply — past decimal.MaxValue (~7.92e28) is
            // malformed input; drop the fact instead of aborting the parse.
            try
            {
                parsed *= (decimal)Math.Pow(10, scale);
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        var signAttribute = element.GetAttribute("sign");
        if (string.Equals(signAttribute, "-", StringComparison.Ordinal))
        {
            parsed = -parsed;
        }

        value = parsed;
        return true;
    }
}
