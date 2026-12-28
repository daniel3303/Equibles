using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Reads what a cover page proves about its 12(b) registrations and share counts. It stands apart from the readers of
/// the latest title of each symbol and of the facts, which recover what they can from a flawed page: here every name
/// is resolved by the namespace in scope, a context counts only when it is valid and read whole, and whatever is
/// missing, contradictory or malformed is returned as that.
/// </summary>
internal sealed partial class CoverEvidenceReader
{
    private const string InstanceNamespace = "http://www.xbrl.org/2003/instance";
    private const string DimensionsNamespace = "http://xbrl.org/2006/xbrldi";
    private const string CikScheme = "http://www.sec.gov/CIK";
    private const int MaxCikLength = 10;
    private const int MaxContinuationHops = 100;

    private const string TitleTag = "Security12bTitle";
    private const string SymbolTag = "TradingSymbol";
    private const string ExchangeTag = "SecurityExchangeName";
    private const string CountTag = "EntityCommonStockSharesOutstanding";
    private const string CikTag = "EntityCentralIndexKey";
    private const string FileNumberTag = "EntityFileNumber";
    private static readonly string[] Tags =
    [
        TitleTag,
        SymbolTag,
        ExchangeTag,
        CountTag,
        CikTag,
        FileNumberTag,
    ];

    private readonly XbrlNameScope _names;
    private readonly Func<IElement, string> _readFullTitle;
    private readonly Dictionary<string, List<IElement>> _contexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IElement>> _units = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IElement>> _continuations = new(
        StringComparer.Ordinal
    );
    private readonly List<(string Tag, string ContextRef, IElement Element)> _facts = [];
    private readonly Dictionary<string, CoverStatementContext> _read = new(StringComparer.Ordinal);
    private readonly CoverRegistrantStatements _registrants = new();

    /// <param name="readFullTitle">
    /// The title read to its end by the latest-title reader, with the untagged words a filer leaves around the tag; null
    /// when its continuations do not lead to one.
    /// </param>
    private CoverEvidenceReader(
        IDocument document,
        string source,
        Func<IElement, string> readFullTitle
    )
    {
        _names = new XbrlNameScope(source);
        _readFullTitle = readFullTitle;
        foreach (var element in document.All)
            Collect(element);
    }

    public static (
        List<ParsedCoverRegistration> Registrations,
        List<ParsedCoverShareCount> ShareCounts
    ) Read(IDocument document, string source, Func<IElement, string> readFullTitle)
    {
        // Most documents carry no cover, and nothing below is worth its cost for them.
        if (
            !source.Contains(TitleTag, StringComparison.Ordinal)
            && !source.Contains(CountTag, StringComparison.Ordinal)
        )
            return ([], []);
        var reader = new CoverEvidenceReader(document, source, readFullTitle);
        reader.ReadRegistrants();
        return (reader.ReadRegistrations(), reader.ReadShareCounts());
    }

    private void Collect(IElement element)
    {
        switch (XbrlNameScope.LocalOf(element))
        {
            case "context":
                AddById(_contexts, element);
                break;
            case "unit":
                AddById(_units, element);
                break;
            case "continuation" when IsInline(element):
                AddById(_continuations, element);
                break;
            case "nonnumeric" or "nonfraction":
                CollectFact(element);
                break;
        }
    }

    private void CollectFact(IElement element)
    {
        // A fact with a target belongs to another report than the one filed.
        if (!CanNameACoverFact(element) || element.GetAttribute("target") != null)
            return;
        if (!IsInline(element) || CoverTagOf(element) is not { } tag)
            return;
        // Only the count is a number, and a tag of the other kind is not valid.
        if ((tag == CountTag) != (XbrlNameScope.LocalOf(element) == "nonfraction"))
            return;
        var contextRef = element.GetAttribute("contextref")?.Trim();
        if (!string.IsNullOrEmpty(contextRef))
            _facts.Add((tag, contextRef, element));
    }

    // A page holds thousands of facts; the spelling rules nearly all of them out before any name is resolved.
    private static bool CanNameACoverFact(IElement element) =>
        element.GetAttribute("name")?.TrimEnd() is { } name
        && Tags.Any(tag => name.EndsWith(tag, StringComparison.Ordinal));

    private string CoverTagOf(IElement element) =>
        _names.Read(element, element.GetAttribute("name")) is { } concept
        && DeiNamespace().IsMatch(concept.Namespace)
        && Tags.Contains(concept.Local)
            ? concept.Local
            : null;

    private static void AddById(Dictionary<string, List<IElement>> elements, IElement element)
    {
        var id = element.GetAttribute("id")?.Trim();
        if (string.IsNullOrEmpty(id))
            return;
        if (!elements.TryGetValue(id, out var same))
            elements[id] = same = [];
        same.Add(element);
    }

    private bool IsInline(IElement element) =>
        _names.NamespaceOf(element)
            is "http://www.xbrl.org/2013/inlineXBRL"
                or "http://www.xbrl.org/2008/inlineXBRL";

    // ── Contexts ────────────────────────────────────────────────────────────

    private CoverStatementContext Context(string contextRef)
    {
        if (!_read.TryGetValue(contextRef, out var context))
            _read[contextRef] = context = _contexts.GetValueOrDefault(contextRef) is [var only]
                ? ReadContext(only)
                : null;
        return context;
    }

    private CoverStatementContext ReadContext(IElement element)
    {
        if (!Is(element, "context") || !Holds(element, "entity", "period", "scenario"))
            return null;
        if (Only(element, "entity") is not { } entity || Only(element, "period") is not { } period)
            return null;
        if (!Holds(entity, "identifier", "segment") || Only(entity, "identifier") is not { } filer)
            return null;
        if (Count(entity, "segment") > 1 || Count(element, "scenario") > 1)
            return null;
        if (filer.GetAttribute("scheme")?.Trim() != CikScheme)
            return null;
        if (
            ReadCik(filer.TextContent) is not { } cik
            || !TryReadPeriod(period, out var start, out var end, out var isInstant)
        )
            return null;

        var dimensions = new List<(ParsedXbrlDimension, XbrlName, XbrlName)>();
        var hasUnread = false;
        foreach (
            var qualifier in entity
                .Children.Concat(element.Children)
                .Where(child => Is(child, "segment", "scenario"))
        )
        {
            // Bare text beside the members qualifies the context too.
            hasUnread |= qualifier.ChildNodes.Any(node =>
                node is IText text && !string.IsNullOrWhiteSpace(text.Data)
            );
            foreach (var member in qualifier.Children)
            {
                if (ReadDimension(member) is { } dimension)
                    dimensions.Add(dimension);
                else
                    hasUnread = true;
            }
        }
        // A valid context states an axis once.
        hasUnread |=
            dimensions.DistinctBy(dimension => dimension.Item2).Count() != dimensions.Count;
        return new CoverStatementContext(cik, start, end, isInstant, dimensions, hasUnread);
    }

    private (ParsedXbrlDimension, XbrlName, XbrlName)? ReadDimension(IElement element)
    {
        if (
            XbrlNameScope.LocalOf(element) != "explicitmember"
            || _names.NamespaceOf(element) != DimensionsNamespace
            || element.ChildElementCount > 0
        )
            return null;
        var axis = element.GetAttribute("dimension")?.Trim();
        var member = element.TextContent.Trim();
        return
            _names.Read(element, axis) is { } axisName
            && _names.Read(element, member) is { } memberName
            ? (new ParsedXbrlDimension { Axis = axis, Member = member }, axisName, memberName)
            : null;
    }

    private bool TryReadPeriod(
        IElement period,
        out DateOnly start,
        out DateOnly end,
        out bool isInstant
    )
    {
        end = default;
        isInstant = period.ChildElementCount == 1 && Only(period, "instant") != null;
        if (isInstant)
        {
            var isDay = TryReadDay(Only(period, "instant"), out start);
            end = start;
            return isDay;
        }
        start = default;
        if (
            period.ChildElementCount != 2
            || Only(period, "startdate") is not { } from
            || Only(period, "enddate") is not { } to
        )
            return false;
        return TryReadDay(from, out start) && TryReadDay(to, out end) && start <= end;
    }

    private static bool TryReadDay(IElement element, out DateOnly day) =>
        DateOnly.TryParseExact(
            element.TextContent.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out day
        );

    private bool Is(IElement element, params string[] locals) =>
        locals.Contains(XbrlNameScope.LocalOf(element))
        && _names.NamespaceOf(element) == InstanceNamespace;

    private bool Holds(IElement parent, params string[] locals) =>
        parent.Children.All(child => Is(child, locals));

    private int Count(IElement parent, string local)
    {
        var count = 0;
        foreach (var child in parent.Children)
            count += Is(child, local) ? 1 : 0;
        return count;
    }

    private IElement Only(IElement parent, string local) =>
        Count(parent, local) == 1 ? parent.Children.First(child => Is(child, local)) : null;

    private static string ReadCik(string text) =>
        text.Trim() is { Length: <= MaxCikLength } digits
            ? CikNormalizer.Canonicalize(digits)
            : null;

    // ── Registrants ─────────────────────────────────────────────────────────

    private void ReadRegistrants()
    {
        foreach (
            var (tag, contextRef, element) in _facts.Where(fact =>
                fact.Tag is (CikTag or FileNumberTag) && !IsNil(fact.Element)
            )
        )
        {
            var text = ReadText(element, out var isWhole);
            // Whom an unreadable statement names is unknown, so it may be another registrant.
            if (Context(contextRef) is not { HasUnreadQualifier: false } context || !isWhole)
            {
                _registrants.HasUnreadStatement = true;
                continue;
            }
            var entity = context.Dimensions.FirstOrDefault(d => IsLegalEntityAxis(d.Axis));
            var member = entity.Filed == null ? (XbrlName?)null : entity.Member;
            // One on another axis alone says nothing about the filer as a whole.
            if (text == null || member == null && context.Dimensions.Count > 0)
                continue;
            if (tag == CikTag)
                _registrants.AddCik(member, ReadCik(text));
            else
                _registrants.AddFileNumber(member, text);
        }
        _registrants.Settle(
            _facts
                .Select(fact => Context(fact.ContextRef)?.EntityCik)
                .Where(cik => cik != null)
                .Distinct(StringComparer.Ordinal)
                .ToList()
        );
    }

    private (CoverRegistrantEvidence Evidence, string Cik) RegistrantOf(
        CoverStatementContext context,
        bool isShareCount
    )
    {
        var entities = context
            .Dimensions.Where(dimension => IsLegalEntityAxis(dimension.Axis))
            .Select(dimension => dimension.Member)
            .ToList();
        if (context.HasUnreadQualifier || entities.Count > 1 || _registrants.FilerCik == null)
            return (CoverRegistrantEvidence.Unresolved, null);
        var isFilers = context.EntityCik == _registrants.FilerCik;
        if (entities.Count == 1)
        {
            var cik = _registrants.CikOf(entities[0]);
            if (cik != null && (isFilers || context.EntityCik == cik))
                return (CoverRegistrantEvidence.Stated, cik);
            return isFilers && _registrants.IsSoleCoRegistrantWithoutCik(entities[0])
                ? (CoverRegistrantEvidence.SoleCoRegistrant, null)
                : (CoverRegistrantEvidence.Unresolved, null);
        }
        // A combined cover tags every registrant's 12(b) rows on class axes alone, so there such a row names no one.
        // A share count on the unqualified context is the filer's own.
        return
            isFilers
            && (!_registrants.NamesCoRegistrants || isShareCount && context.Dimensions.Count == 0)
            ? (CoverRegistrantEvidence.Stated, _registrants.FilerCik)
            : (CoverRegistrantEvidence.Unresolved, null);
    }

    // ── What one context proves ─────────────────────────────────────────────

    private ParsedCoverContext Describe(string contextRef, bool isShareCount)
    {
        if (Context(contextRef) is not { } context)
            return new ParsedCoverContext { ContextId = contextRef };
        var classes = context
            .Dimensions.Where(dimension => IsClassOfStockAxis(dimension.Axis))
            .ToList();
        var evidence = classes.Count switch
        {
            > 1 => CoverClassEvidence.Ambiguous,
            _ when context.HasUnreadQualifier => CoverClassEvidence.Unresolved,
            1 => CoverClassEvidence.Stated,
            _ => CoverClassEvidence.NotStated,
        };
        var stated = evidence == CoverClassEvidence.Stated ? classes[0].Filed : null;
        var registrant = RegistrantOf(context, isShareCount);
        var entities = context
            .Dimensions.Where(dimension => IsLegalEntityAxis(dimension.Axis))
            .ToList();
        return new ParsedCoverContext
        {
            ContextId = contextRef,
            PeriodStart = context.Start,
            PeriodEnd = context.End,
            IsInstant = context.IsInstant,
            Dimensions = context.HasUnreadQualifier
                ? null
                : context.Dimensions.Select(dimension => dimension.Filed).ToList(),
            FilerCik = context.EntityCik,
            LegalEntityMember = entities is [var entity] ? entity.Filed.Member : null,
            RegistrantEvidence = registrant.Evidence,
            RegistrantCik = registrant.Cik,
            ClassEvidence = evidence,
            ClassAxis = stated?.Axis,
            ClassMember = stated?.Member,
        };
    }

    // Two contexts that say the same are one in XBRL, whatever their IDs. A context that was not read equals no other.
    private string SameStatementKey(string contextRef, string registrantCik = null)
    {
        if (Context(contextRef) is not { HasUnreadQualifier: false } context)
            return "id " + contextRef;
        // Two members that name one registrant speak of the same one.
        var qualifiers = context
            .Dimensions.Where(dimension =>
                registrantCik == null || !IsLegalEntityAxis(dimension.Axis)
            )
            .Select(dimension => $"{dimension.Axis}={dimension.Member}")
            .Order(StringComparer.Ordinal);
        return $"{registrantCik ?? "entity " + context.EntityCik}|{context.Start:O}|{context.End:O}|{context.IsInstant}|"
            + string.Join('|', qualifiers);
    }

    private static bool IsLegalEntityAxis(XbrlName axis) =>
        axis.Local == "LegalEntityAxis" && DeiNamespace().IsMatch(axis.Namespace);

    // The axes SharesOutstandingProvider.ClassOfStockAxes lists by prefix.
    private static bool IsClassOfStockAxis(XbrlName axis) =>
        axis.Local switch
        {
            "StatementClassOfStockAxis" => UsGaapNamespace().IsMatch(axis.Namespace),
            "ClassesOfShareCapitalAxis" or "ClassesOfOrdinarySharesAxis" => IfrsNamespace()
                .IsMatch(axis.Namespace),
            _ => false,
        };

    // ── Registrations ───────────────────────────────────────────────────────

    private sealed class Row
    {
        public string ContextRef { get; init; }
        public Dictionary<string, List<(string Tagged, string Full)>> Texts { get; } = [];
        public CoverFieldConflict Conflicts { get; set; }

        public string First(string tag) =>
            Texts.GetValueOrDefault(tag) is { Count: > 0 } texts ? texts[0].Full : null;
    }

    private List<ParsedCoverRegistration> ReadRegistrations()
    {
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        var ordered = new List<Row>();
        foreach (var (tag, contextRef, element) in _facts)
        {
            if (tag is not (TitleTag or SymbolTag or ExchangeTag) || IsNil(element))
                continue;
            if (!rows.TryGetValue(contextRef, out var row))
            {
                rows[contextRef] = row = new Row { ContextRef = contextRef };
                ordered.Add(row);
            }
            if (!TryReadField(tag, element, out var tagged, out var full))
                row.Conflicts |= FieldOf(tag);
            if (tagged == null)
                continue;
            if (!row.Texts.TryGetValue(tag, out var texts))
                row.Texts[tag] = texts = [];
            texts.Add((tagged, full));
        }

        var registrations = new List<ParsedCoverRegistration>();
        foreach (
            var group in ordered
                .GroupBy(row => SameStatementKey(row.ContextRef))
                .Select(same => same.ToList())
        )
        {
            var conflicts = group.Aggregate(
                CoverFieldConflict.None,
                (all, row) => all | row.Conflicts
            );
            foreach (var tag in new[] { TitleTag, SymbolTag, ExchangeTag })
            {
                var texts = group
                    .SelectMany(row => row.Texts.GetValueOrDefault(tag) ?? [])
                    .ToList();
                if (texts.Skip(1).Any(text => !Agree(tag, texts[0], text)))
                    conflicts |= FieldOf(tag);
            }
            // Statements that agree are one row; ones that do not are each kept, and each marked.
            if (conflicts == CoverFieldConflict.None)
                registrations.Add(
                    Build(
                        group[0].ContextRef,
                        tag => group.Select(row => row.First(tag)).FirstOrDefault(t => t != null),
                        conflicts
                    )
                );
            else
                registrations.AddRange(
                    group.Select(row => Build(row.ContextRef, row.First, conflicts))
                );
        }
        // A symbol without a title is also filed outside the 12(b) table.
        return registrations.Where(registration => registration.Title != null).ToList();
    }

    private ParsedCoverRegistration Build(
        string contextRef,
        Func<string, string> text,
        CoverFieldConflict conflicts
    ) =>
        new()
        {
            Context = Describe(contextRef, isShareCount: false),
            Title = text(TitleTag),
            TradingSymbol = text(SymbolTag),
            ExchangeName = text(ExchangeTag),
            Conflicts = conflicts,
        };

    private static CoverFieldConflict FieldOf(string tag) =>
        tag switch
        {
            TitleTag => CoverFieldConflict.Title,
            SymbolTag => CoverFieldConflict.TradingSymbol,
            _ => CoverFieldConflict.ExchangeName,
        };

    private static bool Agree(
        string tag,
        (string Tagged, string Full) first,
        (string Tagged, string Full) other
    )
    {
        if (SameText(first.Full, other.Full))
            return true;
        return tag switch
        {
            // One rendering can carry the untagged end of the title where the other does not.
            TitleTag => SameText(first.Tagged, other.Tagged)
                && (StartsWith(first.Full, other.Full) || StartsWith(other.Full, first.Full)),
            SymbolTag => TickerNormalizer.NormalizeIdentity(first.Full) is { } symbol
                && symbol == TickerNormalizer.NormalizeIdentity(other.Full),
            _ => false,
        };
    }

    private static bool SameText(string first, string other) =>
        string.Equals(first, other, StringComparison.OrdinalIgnoreCase);

    private static bool StartsWith(string text, string start) =>
        text.StartsWith(start, StringComparison.OrdinalIgnoreCase);

    // False when the tag's text cannot be read as filed: a broken continuation or a transformation of its own.
    private bool TryReadField(string tag, IElement element, out string tagged, out string full)
    {
        tagged = full = null;
        var format = element.GetAttribute("format");
        if (!string.IsNullOrWhiteSpace(format))
        {
            var name = _names.Read(element, format);
            if (
                name is { Local: "nocontent" or "fixed-empty" } empty
                && CoverShareCountReader.StandardTransformations().IsMatch(empty.Namespace)
            )
                return true;
            // The exchange keeps its printed name beside the code its transformation gives.
            if (
                tag != ExchangeTag
                || name is not { Local: "exchnameen" } exchange
                || !CoverShareCountReader.SecTransformations().IsMatch(exchange.Namespace)
            )
            {
                tagged = full = ReadText(element, out _);
                return false;
            }
        }
        tagged = full = ReadText(element, out var isWhole);
        if (tagged == null || !isWhole)
            return isWhole;
        if (tag != TitleTag)
            return true;
        // That reader also refuses a blank reference and a fragment inside the tag. The first words are no title then.
        if (_readFullTitle(element) is not { } recovered)
            return false;
        full = recovered;
        return true;
    }

    // A fact's text with its continuations and without what the filer excludes from it.
    private string ReadText(IElement element, out bool isWhole)
    {
        var text = new StringBuilder();
        AppendText(element, text);
        var next = element.GetAttribute("continuedat")?.Trim();
        isWhole = true;
        for (var hop = 0; !string.IsNullOrEmpty(next); hop++)
        {
            if (
                hop == MaxContinuationHops
                || _continuations.GetValueOrDefault(next) is not [var fragment]
            )
            {
                isWhole = false;
                break;
            }
            text.Append(' ');
            AppendText(fragment, text);
            next = fragment.GetAttribute("continuedat")?.Trim();
        }
        var words = text.ToString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? null : string.Join(' ', words);
    }

    private void AppendText(INode node, StringBuilder text)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText piece)
                text.Append(piece.Data);
            else if (
                child is IElement element
                && !(XbrlNameScope.LocalOf(element) == "exclude" && IsInline(element))
            )
                AppendText(element, text);
        }
    }

    private static bool IsNil(IElement element) =>
        element.Attributes.Any(attribute =>
            (attribute.Name == "nil" || attribute.Name.EndsWith(":nil", StringComparison.Ordinal))
            && attribute.Value.Trim() is not ("false" or "0")
        );

    // ── Share counts ────────────────────────────────────────────────────────

    private List<ParsedCoverShareCount> ReadShareCounts()
    {
        var statements = _facts
            .Where(fact => fact.Tag == CountTag)
            .Select(fact =>
            {
                var context = Describe(fact.ContextRef, isShareCount: true);
                var isShares = IsShares(fact.Element);
                var (isValid, number) = IsNil(fact.Element)
                    ? (true, null)
                    : CoverShareCountReader.Read(fact.Element, _names);
                return (
                    Key: SameStatementKey(fact.ContextRef, context.RegistrantCik),
                    Context: context,
                    Number: isShares && isValid ? number : null,
                    IsShares: isShares,
                    IsValid: isShares && isValid
                );
            })
            .ToList();

        var counts = new List<ParsedCoverShareCount>();
        foreach (
            var group in statements
                .GroupBy(statement => statement.Key)
                .Select(same => same.ToList())
        )
        {
            var numbers = group.Where(statement => statement.Number != null).ToList();
            var isOne =
                group.All(statement => statement.IsValid)
                && (numbers.Count == 0 || numbers.Count == group.Count);
            // One amount can be printed at several precisions; otherwise only document order could choose.
            var agreed =
                isOne && numbers.Count > 0
                    ? XbrlDuplicateFacts.MostPreciseConsistent(
                        numbers.Select(statement => statement.Number).ToList(),
                        number => number
                    )
                    : null;
            if (agreed != null)
                counts.Add(Build(group[0].Context, agreed, true, CoverFieldConflict.None));
            else if (isOne && numbers.Count == 0)
                counts.Add(Build(group[0].Context, null, true, CoverFieldConflict.None));
            else
                counts.AddRange(
                    group
                        .DistinctBy(statement =>
                            (
                                statement.Context.ContextId,
                                statement.Number?.Value,
                                statement.IsShares
                            )
                        )
                        .Select(statement =>
                            Build(
                                statement.Context,
                                statement.Number,
                                statement.IsShares,
                                CoverFieldConflict.ShareCount
                            )
                        )
                );
        }
        return counts;
    }

    private static ParsedCoverShareCount Build(
        ParsedCoverContext context,
        ParsedXbrlFact number,
        bool isShares,
        CoverFieldConflict conflicts
    ) =>
        new()
        {
            Context = context,
            Value = number?.Value,
            Unit = isShares ? "shares" : null,
            Decimals = number?.Decimals,
            Conflicts = conflicts,
        };

    private bool IsShares(IElement count)
    {
        var unitRef = count.GetAttribute("unitref")?.Trim() ?? "";
        if (_units.GetValueOrDefault(unitRef) is not [var unit] || !Is(unit, "unit"))
            return false;
        return unit.ChildElementCount == 1
            && Only(unit, "measure") is { ChildElementCount: 0 } measure
            && _names.Read(measure, measure.TextContent)
                is { Namespace: InstanceNamespace, Local: "shares" };
    }

    [GeneratedRegex(
        @"^http://xbrl\.sec\.gov/dei/[0-9]{4}(?:q[1-4]|-[0-9]{2}-[0-9]{2})?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DeiNamespace();

    [GeneratedRegex(
        @"^http://fasb\.org/us-gaap/[0-9]{4}(?:-[0-9]{2}-[0-9]{2})?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex UsGaapNamespace();

    [GeneratedRegex(
        @"^https?://xbrl\.ifrs\.org/taxonomy/[0-9]{4}-[0-9]{2}-[0-9]{2}/ifrs-full$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex IfrsNamespace();
}
