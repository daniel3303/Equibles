using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;

/// <summary>Projects rendered statements onto the registrant proven by the filing's cover.</summary>
public sealed class ReportedStatementProjection(
    RegistrantClaim claim,
    string filerCik,
    IReadOnlyCollection<ParsedXbrlFact> facts
)
{
    private readonly ILookup<
        (string Taxonomy, string Tag, DateOnly End, bool Instant),
        ParsedXbrlFact
    > _facts = facts.ToLookup(fact => (fact.Taxonomy, fact.Tag, fact.PeriodEnd, fact.IsInstant));

    private readonly string _memberReference = MemberReference(claim.Member, facts);

    public bool Keep(RFileStatement statement)
    {
        var payload = statement.Payload;
        var columns = Enumerable
            .Range(0, payload.Columns.Count)
            .Where(index => statement.PlainPeriodColumns[index])
            .ToList();
        if (columns.Count == 0)
            return false;

        var rows = new List<ReportedStatementRow>();
        var starts = new DateOnly?[columns.Count];
        var conflictingStarts = new bool[columns.Count];
        RFileHeading previousHeading = null;
        for (var index = 0; index < payload.Rows.Count; index++)
        {
            var heading = statement.RowHeadings[index];
            if (!OwnsHeading(heading))
                continue;

            var source = payload.Rows[index];
            var detail =
                heading != null
                && (
                    claim.Role == FilingRegistrantRole.Filer || heading.Label?.Contains('|') == true
                );
            var context = detail ? $"r-file-heading:{heading.Label}" : null;
            // SEC's drill-down names only the first dimension of a composite heading.
            // Keep the entire visible heading for direct reads, and keep it out of face-line reads.
            if (detail && !ReferenceEquals(heading, previousHeading))
            {
                rows.Add(
                    new ReportedStatementRow
                    {
                        Label = heading.Label,
                        IsAbstract = true,
                        PresentationContext = context,
                        Values = columns.Select(_ => (decimal?)null).ToList(),
                    }
                );
            }
            previousHeading = heading;
            source.Values =
                source.Values.Count == payload.Columns.Count
                    ? columns
                        .Select(
                            (column, position) =>
                                AcceptCell(
                                    position,
                                    ProvenCell(
                                        source,
                                        column,
                                        payload.Columns[column],
                                        statement.ShareScale,
                                        detail,
                                        heading
                                    )
                                )
                        )
                        .ToList()
                    : columns.Select(_ => (decimal?)null).ToList();
            source.PresentationContext = context;
            if (source.IsAbstract || source.Values.Any(value => value != null))
                rows.Add(source);
        }
        var face = rows.Where(row => row.PresentationContext == null).ToList();
        var provenColumns = Enumerable
            .Range(0, columns.Count)
            .Where(index => !conflictingStarts[index] && face.Any(row => row.Values[index] != null))
            .ToList();
        // The newest column is the statement's own period. Comparatives left without it would pass for this filing's
        // statement of the earlier period and, filed later, displace that period's own.
        if (
            !provenColumns.Exists(index =>
                payload.Columns[columns[index]].PeriodEnd == statement.PrimaryPeriodEnd
            )
        )
            return false;

        foreach (var row in rows)
            row.Values = provenColumns.Select(index => row.Values[index]).ToList();
        payload.Rows = rows.Where(row => row.IsAbstract || row.Values.Any(value => value != null))
            .ToList();
        payload.Columns = provenColumns.Select(index => payload.Columns[columns[index]]).ToList();
        for (var index = 0; index < provenColumns.Count; index++)
            payload.Columns[index].ProvenPeriodStart = starts[provenColumns[index]];
        RFileStatementParser.SetPrimaryPeriod(statement, payload.Columns);
        return true;

        decimal? AcceptCell(int column, (decimal Value, DateOnly Start)? cell)
        {
            if (cell is not { } proven)
                return null;
            // A rendered date is shared by the whole column. Conflicting instance starts
            // make its span ambiguous even where every individual cell is attributable.
            if (starts[column] is { } start && start != proven.Start)
                conflictingStarts[column] = true;
            starts[column] = proven.Start;
            return proven.Value;
        }
    }

    public static bool IsCoveredBy(RFileStatement mixed, RFileStatement standalone)
    {
        var left = mixed.Payload;
        var right = standalone.Payload;
        if (
            mixed.ShareScale != standalone.ShareScale
            || !left
                .Columns.Select(ColumnIdentity)
                .SequenceEqual(right.Columns.Select(ColumnIdentity))
        )
            return false;

        var stated = right.Rows.ToLookup(row =>
            (row.Taxonomy, row.Concept, row.PresentationContext)
        );
        return left
            .Rows.Where(row => row.Values.Any(value => value != null))
            .All(row =>
                stated[(row.Taxonomy, row.Concept, row.PresentationContext)]
                    .Any(other => other.Values.SequenceEqual(row.Values))
            );
    }

    private static (DateOnly?, DateOnly?, string, string, long?, long?) ColumnIdentity(
        ReportedStatementColumn column
    ) =>
        (
            column.ProvenPeriodStart,
            column.PeriodEnd,
            column.Duration,
            column.Currency,
            column.Scale,
            column.PerShareScale
        );

    private static string MemberReference(string member, IReadOnlyCollection<ParsedXbrlFact> facts)
    {
        if (member == null)
            return null;
        var rendered = member.Replace(':', '_');
        // SEC flattens the QName separator. The raw instance must rule out another
        // member with the same flattened spelling before the handle can attribute a group.
        return facts
            .SelectMany(fact => fact.Dimensions)
            .Any(dimension =>
                dimension.Axis == RegistrantOwnership.LegalEntityAxis
                && dimension.Member != member
                && dimension.Member.Replace(':', '_') == rendered
            )
            ? null
            : RFileStatementParser.LegalEntityReferencePrefix + rendered;
    }

    private bool OwnsHeading(RFileHeading heading) =>
        claim.Role switch
        {
            FilingRegistrantRole.Filer => heading == null
                || (
                    heading.Reference?.Contains('=') == true
                    && !heading.Reference.StartsWith(
                        RFileStatementParser.LegalEntityReferencePrefix,
                        StringComparison.Ordinal
                    )
                ),
            FilingRegistrantRole.CoRegistrant => _memberReference != null
                && heading?.Reference == _memberReference,
            _ => false,
        };

    private (decimal Value, DateOnly Start)? ProvenCell(
        ReportedStatementRow row,
        int index,
        ReportedStatementColumn column,
        long? shareScale,
        bool detail,
        RFileHeading heading
    )
    {
        if (
            index >= row.Values.Count
            || row.Values[index] is not { } value
            || column.PeriodEnd is not { } end
        )
            return null;

        var expectedStart = column.IsInstant
            ? end
            : RFileStatementParser.DurationStart(end, column.Duration);
        var candidates = _facts[(row.Taxonomy, row.Concept, end, column.IsInstant)]
            .Where(fact =>
                Math.Abs(fact.PeriodStart.DayNumber - expectedStart.DayNumber) <= 7
                && MatchesValue(fact, column, value, shareScale)
            )
            .Where(fact => CouldBelong(fact, heading))
            .ToList();
        // Equality corroborates the structurally attributed cell only. An equal value in a
        // different context is no proof that the renderer chose the consolidated one.
        return
            candidates.Count > 0
            && candidates.All(fact =>
                fact.PeriodStart == candidates[0].PeriodStart
                && fact.Unit == candidates[0].Unit
                && ProvesContext(fact, detail)
            )
            ? (value, candidates[0].PeriodStart)
            : null;
    }

    private bool CouldBelong(ParsedXbrlFact fact, RFileHeading heading)
    {
        var entities = fact.Dimensions.Where(dimension =>
            dimension.Axis == RegistrantOwnership.LegalEntityAxis
        );
        if (fact.HasUnparsedContext)
            return true;
        if (claim.Role == FilingRegistrantRole.CoRegistrant)
            return entities.Any(dimension => dimension.Member == claim.Member);
        // A non-entity handle may be the first member of a sibling's multi-axis context.
        return heading == null
            ? !entities.Any()
            : fact.Dimensions.Any(dimension =>
                $"defref_{dimension.Axis.Replace(':', '_')}={dimension.Member.Replace(':', '_')}"
                == heading.Reference
            );
    }

    private bool ProvesContext(ParsedXbrlFact fact, bool detail)
    {
        if (fact.HasUnparsedContext)
            return false;
        if (claim.Role == FilingRegistrantRole.Filer)
            return detail
                ? fact.FilerCik?.TrimStart('0') == filerCik
                    && fact.Dimensions.All(dimension =>
                        dimension.Axis != RegistrantOwnership.LegalEntityAxis
                    )
                : fact.Dimensions.Count == 0 && fact.ConsolidatedCik?.TrimStart('0') == filerCik;

        var entities = fact
            .Dimensions.Where(dimension => dimension.Axis == RegistrantOwnership.LegalEntityAxis)
            .ToList();
        return RegistrantOwnership.IsOwnMember(entities, claim.Member)
            && (detail ? fact.Dimensions.Count > 1 : fact.Dimensions.Count == 1);
    }

    private static bool MatchesValue(
        ParsedXbrlFact fact,
        ReportedStatementColumn column,
        decimal value,
        long? shareScale
    )
    {
        var scale =
            fact.Unit == column.Currency ? column.Scale
            : fact.Unit == $"{column.Currency}/shares" ? column.PerShareScale
            : fact.Unit == "shares" ? shareScale
            : fact.Unit == "pure" ? 1L
            : null;
        // Presentation can reverse the tag's sign. Account for both when looking for ambiguity.
        return scale is > 0 && Math.Abs(fact.Value / scale.Value) == Math.Abs(value);
    }
}
