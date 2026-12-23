using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Extracts financial facts from a <strong>standalone</strong> XBRL instance
/// document — the dedicated <c>.xml</c> artifact older filings ship alongside
/// the human-readable HTML (e.g. <c>aapl-20180929.xml</c>). Resolves
/// <c>contextRef</c> to its <c>xbrli:context</c> (period + any
/// <c>xbrldi:explicitMember</c> dimensions) and <c>unitRef</c> to its
/// <c>xbrli:unit</c>; emits one <see cref="ParsedXbrlFact"/> per numeric fact
/// element under the root <c>xbrli:xbrl</c>.
///
/// <para>
/// Fed by the dimensional-fact extraction sweep
/// (<c>XbrlFactsExtractionWorker</c>) from the raw standalone-XBRL artifacts
/// captured on each document at ingest/backfill time (GH-1118) — no filing is
/// re-downloaded to parse it.
/// </para>
///
/// <para>
/// Scope: numeric facts only (elements with both <c>contextRef</c> and
/// <c>unitRef</c>). Narrative <c>nonNumeric</c> facts, the <c>scale</c>
/// attribute, and <c>typedMember</c> dimensions are out of scope for the
/// first iteration; <c>decimals="INF"</c> resolves to
/// <see cref="int.MaxValue"/>.
/// </para>
/// </summary>
[Service]
public class StandaloneXbrlParser
{
    private const string XbrliNamespace = "http://www.xbrl.org/2003/instance";
    private const string XbrldiNamespace = "http://xbrl.org/2006/xbrldi";
    private const string XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";

    private static readonly XName XbrlRoot = XName.Get("xbrl", XbrliNamespace);
    private static readonly XName ContextElement = XName.Get("context", XbrliNamespace);
    private static readonly XName UnitElement = XName.Get("unit", XbrliNamespace);
    private static readonly XName PeriodElement = XName.Get("period", XbrliNamespace);
    private static readonly XName InstantElement = XName.Get("instant", XbrliNamespace);
    private static readonly XName StartDateElement = XName.Get("startDate", XbrliNamespace);
    private static readonly XName EndDateElement = XName.Get("endDate", XbrliNamespace);
    private static readonly XName MeasureElement = XName.Get("measure", XbrliNamespace);
    private static readonly XName DivideElement = XName.Get("divide", XbrliNamespace);
    private static readonly XName NumeratorElement = XName.Get("unitNumerator", XbrliNamespace);
    private static readonly XName DenominatorElement = XName.Get("unitDenominator", XbrliNamespace);
    private static readonly XName ExplicitMemberElement = XName.Get(
        "explicitMember",
        XbrldiNamespace
    );
    private static readonly XName XsiNil = XName.Get("nil", XsiNamespace);

    public List<ParsedXbrlFact> Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];

        var root = LoadInstance(xml);
        if (root == null)
            return [];

        var contexts = BuildContextMap(root);
        var units = BuildUnitMap(root);

        var facts = new List<ParsedXbrlFact>();
        foreach (var element in root.Elements())
        {
            if (TryParseFact(element, contexts, units, out var fact))
                facts.Add(fact);
        }

        return facts;
    }

    // The one way an instance is read: a stored SEC TEXT body keeps the SGML <XBRL> wrapper around
    // the XML, whose inner declaration no XML reader accepts.
    private static XElement LoadInstance(string xml)
    {
        xml = xml.Trim();
        if (
            xml.StartsWith("<XBRL>", StringComparison.Ordinal)
            && xml.EndsWith("</XBRL>", StringComparison.Ordinal)
        )
            xml = xml[6..^7].Trim();
        try
        {
            using var reader = XmlReader.Create(
                new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }
            );
            var root = XDocument.Load(reader).Root;
            return root?.Name == XbrlRoot ? root : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public List<ParsedFiscalYearEnd> ParseFiscalYearEnds(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];
        var root = LoadInstance(xml);
        if (root == null)
            return [];
        var contexts = BuildContextMap(root);
        var observations = new List<ParsedFiscalYearEnd>();
        foreach (var element in root.Elements())
        {
            if (
                element.Name.LocalName != "CurrentFiscalYearEndDate"
                || !IsSecDeiNamespace(element.Name.NamespaceName)
                || (string)element.Attribute(XsiNil) is "true" or "1"
                || !contexts.TryGetValue(
                    (string)element.Attribute("contextRef") ?? "",
                    out var context
                )
                || string.IsNullOrWhiteSpace(context.ConsolidatedCik)
                || !FiscalYearEndValueParser.TryParse(element.Value, out var date)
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
        return observations;
    }

    /// <summary>
    /// The registrants the instance's <c>dei:EntityCentralIndexKey</c> and <c>dei:EntityFileNumber</c> facts name:
    /// the filer on the contexts without a segment, each co-registrant under its legal-entity member.
    /// </summary>
    public FilingRegistrants ParseRegistrants(string xml)
    {
        var root = string.IsNullOrWhiteSpace(xml) ? null : LoadInstance(xml);
        if (root == null)
            return new FilingRegistrants();
        var contexts = BuildContextMap(root);
        var filerCiks = new HashSet<string>(StringComparer.Ordinal);
        var filerFileNumbers = new HashSet<string>(StringComparer.Ordinal);
        var memberCiks = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var memberFileNumbers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var element in root.Elements())
        {
            var isCik = element.Name.LocalName == "EntityCentralIndexKey";
            if (
                (!isCik && element.Name.LocalName != "EntityFileNumber")
                || !IsSecDeiNamespace(element.Name.NamespaceName)
                || (string)element.Attribute(XsiNil) is "true" or "1"
                || !contexts.TryGetValue(
                    (string)element.Attribute("contextRef") ?? "",
                    out var context
                )
            )
                continue;
            var value = isCik ? CikNormalizer.Canonicalize(element.Value) : element.Value.Trim();
            if (string.IsNullOrEmpty(value))
                continue;
            if (context.Dimensions.Count == 0)
                (isCik ? filerCiks : filerFileNumbers).Add(value);
            else if (context.Dimensions is [{ Axis: "dei:LegalEntityAxis" } entity])
            {
                var values = isCik ? memberCiks : memberFileNumbers;
                if (!values.TryGetValue(entity.Member, out var stated))
                    values[entity.Member] = stated = new HashSet<string>(StringComparer.Ordinal);
                stated.Add(value);
            }
        }
        return CoverRegistrants.BuildFiling(
            filerCiks.Count == 1 ? filerCiks.Single() : null,
            filerFileNumbers,
            memberCiks,
            memberFileNumbers
        );
    }

    private static bool IsSecDeiNamespace(string namespaceName) =>
        Uri.TryCreate(namespaceName, UriKind.Absolute, out var ns)
        && ns.Host == "xbrl.sec.gov"
        && ns.AbsolutePath.StartsWith("/dei/", StringComparison.Ordinal);

    private static Dictionary<string, ParsedContext> BuildContextMap(XElement root)
    {
        var contexts = new Dictionary<string, ParsedContext>(StringComparer.Ordinal);

        foreach (var contextElement in root.Elements(ContextElement))
        {
            var id = (string)contextElement.Attribute("id");
            if (string.IsNullOrEmpty(id))
                continue;

            var period = contextElement.Element(PeriodElement);
            if (period == null)
                continue;

            if (!TryParsePeriod(period, out var isInstant, out var start, out var end))
                continue;

            var dimensions = ExtractDimensions(contextElement);
            var identifier = contextElement
                .Element(XName.Get("entity", XbrliNamespace))
                ?.Element(XName.Get("identifier", XbrliNamespace));
            var unqualified =
                !contextElement.Descendants(XName.Get("segment", XbrliNamespace)).Any()
                && !contextElement.Descendants(XName.Get("scenario", XbrliNamespace)).Any();
            var scheme = (string)identifier?.Attribute("scheme");
            var cik =
                unqualified && scheme == "http://www.sec.gov/CIK" ? identifier?.Value.Trim() : null;
            // A European report states the same unqualified identity under the ISO 17442 scheme.
            var lei =
                unqualified && scheme == "http://standards.iso.org/iso/17442"
                    ? identifier?.Value.Trim()
                    : null;
            if (contexts.ContainsKey(id))
            {
                cik = null;
                lei = null;
            }
            contexts[id] = new ParsedContext(isInstant, start, end, dimensions, cik, lei);
        }

        return contexts;
    }

    private static bool TryParsePeriod(
        XElement period,
        out bool isInstant,
        out DateOnly start,
        out DateOnly end
    )
    {
        var instant = period.Element(InstantElement);
        if (instant != null && TryParseInvariantDate(instant.Value, out var instantDate))
        {
            isInstant = true;
            start = instantDate;
            end = instantDate;
            return true;
        }

        var startElement = period.Element(StartDateElement);
        var endElement = period.Element(EndDateElement);
        if (
            startElement != null
            && endElement != null
            && TryParseInvariantDate(startElement.Value, out var startDate)
            && TryParseInvariantDate(endElement.Value, out var endDate)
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

    private static bool TryParseInvariantDate(string value, out DateOnly date) =>
        DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static List<ParsedXbrlDimension> ExtractDimensions(XElement contextElement)
    {
        // Per the XBRL spec, explicitMember can appear under entity/segment
        // and/or under scenario — both are valid and both contribute dimensions
        // to the same fact. A descendant scan picks up either placement
        // without depending on the filer's structural choice.
        var dimensions = new List<ParsedXbrlDimension>();
        foreach (var member in contextElement.Descendants(ExplicitMemberElement))
        {
            var axis = (string)member.Attribute("dimension");
            var memberValue = member.Value?.Trim();
            if (string.IsNullOrEmpty(axis) || string.IsNullOrEmpty(memberValue))
                continue;

            dimensions.Add(new ParsedXbrlDimension { Axis = axis, Member = memberValue });
        }

        return dimensions;
    }

    private static Dictionary<string, string> BuildUnitMap(XElement root)
    {
        var units = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var unitElement in root.Elements(UnitElement))
        {
            var id = (string)unitElement.Attribute("id");
            if (string.IsNullOrEmpty(id))
                continue;

            var resolved = ResolveUnit(unitElement);
            if (resolved == null)
                continue;

            units[id] = resolved;
        }

        return units;
    }

    private static string ResolveUnit(XElement unitElement)
    {
        var divide = unitElement.Element(DivideElement);
        if (divide != null)
        {
            var numerator = divide.Element(NumeratorElement);
            var denominator = divide.Element(DenominatorElement);
            var numeratorMeasure = numerator?.Element(MeasureElement)?.Value?.Trim();
            var denominatorMeasure = denominator?.Element(MeasureElement)?.Value?.Trim();
            if (string.IsNullOrEmpty(numeratorMeasure) || string.IsNullOrEmpty(denominatorMeasure))
                return null;
            var numeratorLocal = XbrlValueParser.StripPrefix(numeratorMeasure);
            var denominatorLocal = XbrlValueParser.StripPrefix(denominatorMeasure);
            if (numeratorLocal == null || denominatorLocal == null)
                return null;
            return $"{numeratorLocal}/{denominatorLocal}";
        }

        var measure = unitElement.Element(MeasureElement);
        var measureValue = measure?.Value?.Trim();
        if (string.IsNullOrEmpty(measureValue))
            return null;
        return XbrlValueParser.StripPrefix(measureValue);
    }

    private static bool TryParseFact(
        XElement element,
        Dictionary<string, ParsedContext> contexts,
        Dictionary<string, string> units,
        out ParsedXbrlFact fact
    )
    {
        fact = null;

        // xbrli: namespace elements (context, unit, …) are XBRL machinery, not facts.
        if (element.Name.NamespaceName == XbrliNamespace)
            return false;

        var contextRef = (string)element.Attribute("contextRef");
        var unitRef = (string)element.Attribute("unitRef");
        if (string.IsNullOrEmpty(contextRef) || string.IsNullOrEmpty(unitRef))
            return false;

        var nilAttribute = (string)element.Attribute(XsiNil);
        if (string.Equals(nilAttribute, "true", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!contexts.TryGetValue(contextRef, out var context))
            return false;
        if (!units.TryGetValue(unitRef, out var unit))
            return false;

        if (
            !decimal.TryParse(
                element.Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value
            )
        )
            return false;

        var taxonomy = element.GetPrefixOfNamespace(element.Name.Namespace);
        if (string.IsNullOrEmpty(taxonomy))
            return false;

        fact = new ParsedXbrlFact
        {
            Taxonomy = taxonomy,
            Tag = element.Name.LocalName,
            Namespace = element.Name.NamespaceName,
            Unit = unit,
            Value = value,
            IsInstant = context.IsInstant,
            PeriodStart = context.Start,
            PeriodEnd = context.End,
            Dimensions = context.Dimensions,
            ConsolidatedCik = context.ConsolidatedCik,
            ConsolidatedLei = context.ConsolidatedLei,
            Decimals = XbrlValueParser.ParseDecimals((string)element.Attribute("decimals")),
        };
        return true;
    }
}
