using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

public partial class InlineXbrlParser
{
    private static readonly HashSet<string> PresentationAxes = new(RevenueBreakdownCore.AllAxes);

    private static readonly HashSet<string> GenericPresentationMembers =
    [
        "other",
        "allother",
        "miscellaneous",
        "misc",
        "total",
        "subtotal",
        "eliminations",
        "elimination",
        "corporate",
        "unallocated",
        "none",
        "general",
    ];

    private static bool IsPresentationCandidate(ParsedXbrlFact fact) =>
        !fact.IsInstant
        && !fact.HasUnparsedContext
        && fact.Dimensions.Any(dimension => PresentationAxes.Contains(dimension.Axis));

    private sealed record TableOccurrence(
        ParsedXbrlFact Fact,
        string ContextId,
        int Table,
        int Row,
        int Column,
        string Axis,
        string Member,
        string Label,
        string LabelKey,
        string MemberKey
    )
    {
        public bool CanProveCycle =>
            LabelKey != ""
            && MemberKey.Length >= 2
            && !GenericPresentationMembers.Contains(MemberKey);
        public string RegistrantKey =>
            XbrlDimensionsKey.Compute(
                Fact.Dimensions.Where(dimension =>
                        dimension.Axis == RegistrantOwnership.LegalEntityAxis
                    )
                    .ToArray()
            );
        public bool Agrees => LabelKey != "" && LabelKey == MemberKey;
        public (string Namespace, string Tag) Concept =>
            (Fact.Namespace ?? Fact.Taxonomy, Fact.Tag);
    }

    private sealed record CycleProof(string PresentedMember, IReadOnlyList<TableOccurrence> Group);

    private sealed record CellPlace(int Row, int Column, string Label);

    private static InlinePresentationReading ReadPresentation(
        IDocument document,
        string html,
        List<(ParsedXbrlFact Fact, IElement Element)> facts
    )
    {
        if (facts.Count == 0)
            return InlinePresentationReading.Empty;

        var tableOrdinals = document.QuerySelectorAll("table");
        var tables = tableOrdinals
            .Select((table, index) => (table, Ordinal: index + 1))
            .ToDictionary(item => item.table, item => item.Ordinal);
        var cellsByTable = new Dictionary<IElement, Dictionary<IElement, CellPlace>>();
        var occurrences = new List<TableOccurrence>();
        foreach (var (fact, element) in facts)
        {
            if (
                !IsPresentationVisible(element)
                || element.Closest("td, th") is not { } cell
                || element.Closest("table") is not { } table
                || cell.Closest("table") != table
            )
                continue;
            if (!cellsByTable.TryGetValue(table, out var cells))
                cellsByTable[table] = cells = ReadPresentationCells(table);
            if (!cells.TryGetValue(cell, out var place))
                continue;
            var contextId = element.GetAttribute("contextref");
            var labelKey = NormalizePresentationLabel(place.Label);
            foreach (var dimension in fact.Dimensions.Where(d => PresentationAxes.Contains(d.Axis)))
            {
                occurrences.Add(
                    new TableOccurrence(
                        fact,
                        contextId,
                        tables[table],
                        place.Row,
                        place.Column,
                        dimension.Axis,
                        dimension.Member,
                        place.Label,
                        labelKey,
                        NormalizePresentationLabel(
                            dimension.Member[(dimension.Member.IndexOf(':') + 1)..],
                            member: true
                        )
                    )
                );
            }
        }

        var direct = new Dictionary<TableOccurrence, CycleProof>();
        var proven =
            new Dictionary<(string Axis, string Member, string Registrant), List<CycleProof>>();
        var suspected = 0;
        foreach (
            var group in occurrences.GroupBy(row =>
                (
                    row.Table,
                    row.Axis,
                    row.Concept,
                    row.Fact.Unit,
                    row.Fact.PeriodStart,
                    row.Fact.PeriodEnd,
                    OtherDimensions: XbrlDimensionsKey.Compute(
                        row.Fact.Dimensions.Where(d => d.Axis != row.Axis).ToArray()
                    )
                )
            )
        )
        {
            var rows = group.ToList();
            var labeled = rows.Where(row => row.LabelKey != "" && row.MemberKey != "").ToList();
            var siblings = rows.Where(row => row.MemberKey != "")
                .Select(row => row.MemberKey)
                .ToHashSet();
            if (
                rows.Select(row => row.MemberKey).Distinct().Count() == rows.Count
                && labeled.Select(row => row.LabelKey).Distinct().Count() == labeled.Count
                && labeled.Select(row => row.Row).Distinct().Count() == labeled.Count
            )
            {
                var byMember = labeled
                    .Where(row => row.CanProveCycle)
                    .ToDictionary(row => row.MemberKey);
                var visited = new HashSet<TableOccurrence>();
                foreach (var start in byMember.Values.Where(row => !row.Agrees))
                {
                    var path = new List<TableOccurrence>();
                    var next = start;
                    while (next != null && !next.Agrees && visited.Add(next))
                    {
                        path.Add(next);
                        next = byMember.GetValueOrDefault(next.LabelKey);
                    }
                    if (next != start || path.Count < 2)
                        continue;
                    foreach (var row in path)
                    {
                        var proof = new CycleProof(byMember[row.LabelKey].Member, rows);
                        direct.Add(row, proof);
                        var key = (row.Axis, row.Member, row.RegistrantKey);
                        if (!proven.TryGetValue(key, out var proofs))
                            proven[key] = proofs = [];
                        proofs.Add(proof);
                    }
                }
            }

            suspected += labeled.Count(row =>
                !row.Agrees && siblings.Contains(row.LabelKey) && !direct.ContainsKey(row)
            );
        }

        var judged = 0;
        var matched = 0;
        var conflicts = new List<InlinePresentationConflict>();
        var fingerprints = new Dictionary<int, string>();
        Dictionary<string, string> contextXml = null;
        var described = new Dictionary<TableOccurrence, InlinePresentationOccurrence>();
        InlinePresentationOccurrence Describe(TableOccurrence row)
        {
            if (described.TryGetValue(row, out var evidence))
                return evidence;
            contextXml ??= OriginalPresentationContexts(html);
            if (!fingerprints.TryGetValue(row.Table, out var fingerprint))
                fingerprints[row.Table] = fingerprint = Convert.ToHexStringLower(
                    SHA256.HashData(Encoding.UTF8.GetBytes(tableOrdinals[row.Table - 1].OuterHtml))
                );
            return described[row] = new InlinePresentationOccurrence(
                row.Table,
                fingerprint,
                row.Row,
                row.Column,
                row.ContextId,
                contextXml.GetValueOrDefault(row.ContextId),
                $"{row.Fact.Taxonomy}:{row.Fact.Tag}",
                row.Fact.Unit,
                row.Fact.PeriodStart,
                row.Fact.PeriodEnd,
                row.Axis,
                row.Member,
                row.Label,
                row.Fact.Value,
                row.Agrees,
                direct.GetValueOrDefault(row)?.PresentedMember
            );
        }

        var groupEvidence =
            new Dictionary<
                IReadOnlyList<TableOccurrence>,
                IReadOnlyList<InlinePresentationOccurrence>
            >();
        foreach (
            var fact in occurrences.GroupBy(row =>
                (
                    row.Axis,
                    Concept: (row.Fact.Taxonomy.ToLowerInvariant(), row.Fact.Tag),
                    row.Fact.Unit,
                    row.Fact.PeriodStart,
                    row.Fact.PeriodEnd,
                    DimensionsKey: XbrlDimensionsKey.Compute(row.Fact.Dimensions)
                )
            )
        )
        {
            var labeled = fact.Where(row => row.LabelKey != "").ToList();
            if (labeled.Count > 0)
                judged++;
            var agrees = labeled.Any(row => row.Agrees);
            if (agrees)
                matched++;

            var supported = labeled.Where(direct.ContainsKey).ToList();
            var first = supported.FirstOrDefault() ?? labeled.FirstOrDefault() ?? fact.First();
            var disagrees =
                labeled.Select(row => row.LabelKey).Distinct().Skip(1).Any()
                || supported.Select(row => direct[row].PresentedMember).Distinct().Skip(1).Any();
            FactPresentationConflictKind kind;
            FactPresentationConflictReason reason;
            string presented = null;
            IEnumerable<CycleProof> proofs = supported.Select(row => direct[row]);
            if (disagrees)
            {
                kind = FactPresentationConflictKind.ContradictoryOccurrences;
                reason = FactPresentationConflictReason.DifferentOccurrenceLabels;
            }
            else if (supported.Count > 0)
            {
                kind = FactPresentationConflictKind.DirectCycle;
                reason = FactPresentationConflictReason.ClosedLabelCycle;
                presented = direct[first].PresentedMember;
            }
            else if (
                !agrees
                && proven.TryGetValue(
                    (first.Axis, first.Member, first.RegistrantKey),
                    out var established
                )
            )
            {
                kind = FactPresentationConflictKind.PropagatedUnverified;
                reason = FactPresentationConflictReason.UnverifiedLabelOnProvenMember;
                proofs = established;
            }
            else
                continue;

            var groups = proofs
                .Select(proof => proof.Group)
                .Distinct()
                .Select(group =>
                {
                    if (!groupEvidence.TryGetValue(group, out var evidence))
                        groupEvidence[group] = evidence = group.Select(Describe).ToArray();
                    return evidence;
                });
            conflicts.Add(
                new InlinePresentationConflict(
                    first.Fact,
                    first.Axis,
                    first.Member,
                    presented,
                    disagrees ? null : first.Label,
                    kind,
                    presented == null
                        ? FactPresentationConflictStatus.Withheld
                        : FactPresentationConflictStatus.Presented,
                    reason,
                    new InlinePresentationEvidence(
                        fact.Select(Describe).ToArray(),
                        groups.ToArray()
                    )
                )
            );
        }

        return new InlinePresentationReading(judged, matched, suspected, conflicts);
    }

    private static Dictionary<IElement, CellPlace> ReadPresentationCells(IElement table)
    {
        var places = new Dictionary<IElement, CellPlace>();
        var spans = new List<(int Start, int End, int LastRow, bool Label)>();
        var rowOrdinal = 0;
        IElement rowGroup = null;
        foreach (
            var row in table.QuerySelectorAll("tr").Where(row => row.Closest("table") == table)
        )
        {
            rowOrdinal++;
            if (row.ParentElement != rowGroup)
            {
                spans.Clear();
                rowGroup = row.ParentElement;
            }
            spans.RemoveAll(span => span.LastRow < rowOrdinal);
            var cells = row.Children.OfType<IHtmlTableCellElement>().ToList();
            var firstNumeric = cells.FindIndex(cell => IsPresentationNumericCell(cell, table));
            var stub = firstNumeric < 0 ? [] : cells.Take(firstNumeric).ToList();
            var label = CleanPresentationLabel(
                string.Join(" ", stub.Select(cell => ReadPresentationText(cell)))
            );
            var ambiguousStub = stub.Any(cell =>
                cell.RowSpan != 1
                || cell.QuerySelector("table, ix\\:nonfraction, ix\\:fraction") != null
            );
            if (
                firstNumeric >= 0
                && cells[firstNumeric].QuerySelector("ix\\:nonfraction, ix\\:fraction") != null
                && NormalizePresentationLabel(
                    CleanPresentationLabel(
                        ReadPresentationText(cells[firstNumeric], skipNumbers: true)
                    )
                ) != ""
            )
                ambiguousStub = true;

            var column = 1;
            for (var index = 0; index < cells.Count; index++)
            {
                var cell = cells[index];
                while (spans.Any(span => span.Start <= column && span.End >= column))
                    column++;
                var end = column + Math.Max(1, cell.ColumnSpan) - 1;
                if (cell.RowSpan != 1)
                    spans.Add(
                        (
                            column,
                            end,
                            cell.RowSpan == 0 ? int.MaxValue : rowOrdinal + cell.RowSpan - 1,
                            (firstNumeric < 0 || index < firstNumeric)
                                && NormalizePresentationLabel(
                                    CleanPresentationLabel(ReadPresentationText(cell))
                                ) != ""
                        )
                    );
                if (
                    firstNumeric >= 0
                    && index >= firstNumeric
                    && !ambiguousStub
                    && !spans.Any(span => span.Label && span.Start < column)
                    && cell.QuerySelector("table") == null
                )
                    places[cell] = new CellPlace(rowOrdinal, column, label);
                column = end + 1;
            }
        }
        return places;
    }

    private static bool IsPresentationNumericCell(IElement cell, IElement table) =>
        cell.QuerySelectorAll("ix\\:nonfraction, ix\\:fraction")
            .Any(fact => fact.Closest("table") == table)
        || PresentationNumber().IsMatch(CleanPresentationLabel(ReadPresentationText(cell)) ?? "");

    private static string ReadPresentationText(INode node, bool skipNumbers = false) =>
        node switch
        {
            IText text => text.Data,
            IElement element
                when element.LocalName is "sup" or "table"
                    || HidesPresentation(element)
                    || (
                        skipNumbers && element.LocalName is NonFractionLocalName or "ix:fraction"
                    ) => "",
            _ => string.Concat(
                node.ChildNodes.Select(child => ReadPresentationText(child, skipNumbers))
            ),
        };

    private static bool IsPresentationVisible(IElement element)
    {
        for (var current = element; current != null; current = current.ParentElement)
            if (current.LocalName == HiddenLocalName || HidesPresentation(current))
                return false;
        return true;
    }

    private static bool HidesPresentation(IElement element) =>
        element.HasAttribute("hidden")
        || PresentationHiddenStyle().IsMatch(element.GetAttribute("style") ?? "");

    private static string CleanPresentationLabel(string text) =>
        CollapseWhitespace(
            PresentationFootnote()
                .Replace(text, "")
                .Replace("$", "")
                .Replace("€", "")
                .Replace("£", "")
        )
            ?.TrimEnd(':')
            .TrimEnd();

    private static string NormalizePresentationLabel(string text, bool member = false)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var words = PresentationWords()
            .Matches(PresentationWordBoundary().Replace(text, " "))
            .Select(match => match.Value.ToLowerInvariant())
            .ToList();
        if (member && words.LastOrDefault() == "member")
            words.RemoveAt(words.Count - 1);
        return string.Concat(words.Where(word => word is not ("and" or "the" or "of")));
    }

    private static Dictionary<string, string> OriginalPresentationContexts(string html)
    {
        // HTML parsing folds XML attribute and tag casing. Keep the filed markup for evidence.
        var contexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in PresentationContext().Matches(html))
        {
            if (!match.Groups["context"].Success)
                continue;
            var id = PresentationContextId().Match(match.Groups["attributes"].Value).Groups["id"];
            if (id.Success)
                contexts.TryAdd(WebUtility.HtmlDecode(id.Value), match.Groups["context"].Value);
        }
        return contexts;
    }

    [GeneratedRegex(
        @"(?:^|;)\s*(?:-sec-ix-hidden\s*:|display\s*:\s*none\b|visibility\s*:\s*(?:hidden|collapse)\b)",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex PresentationHiddenStyle();

    [GeneratedRegex(@"\(\s*(?:\d+|[a-zA-Z])\s*\)")]
    private static partial Regex PresentationFootnote();

    [GeneratedRegex(@"^\(?[+−-]?[0-9][0-9.,'’\s]*\)?%?$")]
    private static partial Regex PresentationNumber();

    [GeneratedRegex(@"(?<=[\p{Ll}\p{Nd}])(?=\p{Lu})|(?<=\p{Lu})(?=\p{Lu}\p{Ll})")]
    private static partial Regex PresentationWordBoundary();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex PresentationWords();

    [GeneratedRegex(
        """<!--[\s\S]*?-->|(?<context><xbrli:context(?=\s|>)(?<attributes>(?:[^>"']|"[^"]*"|'[^']*')*)>[\s\S]*?</xbrli:context\s*>)""",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex PresentationContext();

    [GeneratedRegex(
        """(?:^|\s)id\s*=\s*(?<quote>["'])(?<id>.*?)\k<quote>""",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex PresentationContextId();
}
