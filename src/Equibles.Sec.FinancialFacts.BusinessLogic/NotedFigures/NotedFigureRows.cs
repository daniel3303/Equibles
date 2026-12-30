using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;

/// <summary>
/// One issuer's noted figures as rows a table can print, and the figure behind each. The rows are made here for
/// printing alone and carry <see cref="Guid.Empty"/>, an id no stored concept has: a tool adds them once everything
/// it selects or works out is done. Empty without a source, which changes nothing a tool shows.
/// </summary>
internal sealed class NotedFigureRows
{
    private readonly bool _areBalances;
    private readonly Dictionary<FinancialFact, NotedFigure> _figures;

    // The rows the host proves to be one period dated apart (NotedFigure.PeriodGroup), by each of them.
    private readonly Dictionary<FinancialFact, List<FinancialFact>> _groups;

    // The groups that hold the same dates taken together, each set of dates by one of its own. Such a chain can reach
    // further than one period does, so two of its rows are one period only where they are near each other too.
    private readonly Dictionary<(DateOnly Start, DateOnly End), (DateOnly, DateOnly)> _chains = [];

    private readonly Dictionary<
        (DateOnly Start, DateOnly End),
        ((DateOnly Start, DateOnly End) First, (DateOnly Start, DateOnly End) Last)
    > _groupedSpans = [];

    // The first and the last day the period of a row ends on, for the rows that share theirs with a group.
    private readonly Dictionary<FinancialFact, (DateOnly First, DateOnly Last)> _ends;

    // The rows for which one filing gives different amounts for the same dates, where a group holds those dates.
    private readonly HashSet<FinancialFact> _ambiguous = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(FinancialFact Row, StatementLine Line)> _releaseCoveredLines = [];
    private IReadOnlyCollection<FinancialFact> _statementRows;

    private NotedFigureRows(
        bool areBalances,
        Dictionary<FinancialFact, NotedFigure> figures,
        IReadOnlyCollection<List<FinancialFact>> groups,
        ILogger logger
    )
    {
        _areBalances = areBalances;
        _figures = figures;
        _statementRows = figures.Keys;
        _groups = new(ReferenceEqualityComparer.Instance);
        _ends = new(ReferenceEqualityComparer.Instance);
        if (groups.Count == 0)
            return;
        foreach (var group in groups)
        {
            foreach (var row in group)
                _groups.Add(row, group);
        }
        // Many figures share their dates, so the ends near them are measured once for each start and end of a chain.
        var endsByDates = new Dictionary<(DateOnly, DateOnly), (DateOnly First, DateOnly Last)>();
        foreach (var chain in Chains(groups).Select(rows => rows.Select(DatesOf).ToHashSet()))
        {
            var first = chain.Min();
            foreach (var dates in chain)
            {
                var near = chain.Where(other => AreNear(other, dates)).ToList();
                _chains.Add(dates, first);
                var firstEnd = near.Min(other => other.End);
                var lastEnd = near.Max(other => other.End);
                endsByDates.Add(dates, (firstEnd, lastEnd));
                _groupedSpans.Add(
                    dates,
                    (
                        (near.Min(other => other.Start), firstEnd),
                        (near.Max(other => other.Start), lastEnd)
                    )
                );
            }
        }
        var endsByLabel =
            new Dictionary<((int, SecFiscalPeriod), DateOnly), (DateOnly First, DateOnly Last)>();
        foreach (var row in _groups.Keys)
        {
            var key = (LabelOf(row), row.PeriodEnd);
            var ends = endsByDates[DatesOf(row)];
            endsByLabel[key] = endsByLabel.TryGetValue(key, out var others)
                ? Joined(ends, others)
                : ends;
        }
        foreach (var row in figures.Keys)
        {
            // A row without the key is for a group's period where it has its dates, or its label and one of its ends.
            // What fills or states the period on any of the group's days then keeps this row out too. The end alone
            // proves nothing: another label's group can be for a period that starts on another day.
            var hasDates = endsByDates.TryGetValue(DatesOf(row), out var ofDates);
            var hasLabel = endsByLabel.TryGetValue((LabelOf(row), row.PeriodEnd), out var ofLabel);
            if (hasDates && hasLabel)
                _ends.Add(row, Joined(ofDates, ofLabel));
            else if (hasDates || hasLabel)
                _ends.Add(row, hasDates ? ofDates : ofLabel);
        }
        foreach (
            var stated in figures
                .Keys.Where(IsOfAGroup)
                .GroupBy(row =>
                    (
                        figures[row].Concept.Taxonomy,
                        figures[row].Concept.Tag,
                        LabelOf(row),
                        DatesOf(row),
                        row.Form,
                        row.FiledDate,
                        row.AccessionNumber
                    )
                )
        )
        {
            var amounts = stated.Select(row => (row.Value, row.Unit, figures[row].ShareBasisDate));
            if (amounts.Distinct().Count() == 1)
                continue;
            _ambiguous.UnionWith(stated);
            logger.LogWarning(
                "Left out the noted {Concept} figures of {AccessionNumber} for {PeriodStart} to {PeriodEnd}: the filing is given different amounts for the same dates",
                stated.Key.Tag,
                stated.Key.AccessionNumber,
                stated.First().PeriodStart,
                stated.First().PeriodEnd
            );
        }
    }

    public static NotedFigureRows Empty { get; } = new(false, [], [], NullLogger.Instance);

    /// <summary>
    /// The source's figures under the concepts. One whose dates do not measure its period has no cell of its own: it is
    /// left out with a warning, so that the host learns of a figure it chose to show and nobody sees.
    /// </summary>
    /// <param name="areBalances">Whether the concepts are dated balances; the others are flows over a period.</param>
    /// <param name="knownOn">
    /// The day the answer is given as of. The source is told it before it chooses, and what it gives is still held to it.
    /// </param>
    public static async Task<NotedFigureRows> Read(
        INotedFigureSource source,
        EquityIssuer issuer,
        IEnumerable<FinancialConceptAliases.ConceptRef> concepts,
        bool areBalances,
        ILogger logger,
        DateOnly? knownOn = null,
        CancellationToken cancellationToken = default
    )
    {
        if (source == null)
            return Empty;
        var asked = concepts.DistinctBy(concept => (concept.Taxonomy, concept.Tag)).ToList();
        var keys = asked.Select(concept => (concept.Taxonomy, concept.Tag)).ToHashSet();
        var figures = new Dictionary<FinancialFact, NotedFigure>(
            ReferenceEqualityComparer.Instance
        );
        var context = new NotedFigureReadContext { KnownOn = knownOn };
        foreach (var figure in await source.Read(issuer, asked, context, cancellationToken) ?? [])
        {
            if (
                !keys.Contains((figure.Concept.Taxonomy, figure.Concept.Tag))
                || figure.FiledDate > knownOn
            )
                continue;
            var row = Row(issuer.Id, figure);
            if (
                areBalances
                    ? row.PeriodType == FactPeriodType.Instant
                    : StatementLineFacts.MeasuresGranularity(row, row.FiscalPeriod)
            )
                figures.Add(row, figure);
            else
                logger.LogWarning(
                    "Left out a noted {Concept} figure of {AccessionNumber}: {PeriodStart} to {PeriodEnd} does not measure {FiscalPeriod} of {FiscalYear}",
                    figure.Concept.Tag,
                    figure.AccessionNumber,
                    figure.PeriodStart,
                    figure.PeriodEnd,
                    figure.FiscalPeriod,
                    figure.FiscalYear
                );
        }
        return new NotedFigureRows(
            areBalances,
            figures,
            areBalances ? [] : Groups(figures, logger),
            logger
        );
    }

    // Judged on every figure read, before a form or a line narrows them, so that every reading joins the same ones.
    private static List<List<FinancialFact>> Groups(
        Dictionary<FinancialFact, NotedFigure> figures,
        ILogger logger
    )
    {
        var groups = new List<List<FinancialFact>>();
        foreach (
            var group in figures
                .Where(entry => entry.Value.PeriodGroup != null)
                .GroupBy(
                    entry =>
                        (entry.Key.FiscalYear, entry.Key.FiscalPeriod, entry.Value.PeriodGroup),
                    entry => entry.Key
                )
        )
        {
            var rows = group.ToList();
            if (AreNear(rows, row => row.PeriodStart) && AreNear(rows, row => row.PeriodEnd))
                groups.Add(rows);
            else
                logger.LogWarning(
                    "Did not join the noted figures of {FiscalPeriod} of {FiscalYear} under one period group: they start from {FirstStart} to {LastStart} and end from {FirstEnd} to {LastEnd}",
                    group.Key.FiscalPeriod,
                    group.Key.FiscalYear,
                    rows.Min(row => row.PeriodStart),
                    rows.Max(row => row.PeriodStart),
                    rows.Min(row => row.PeriodEnd),
                    rows.Max(row => row.PeriodEnd)
                );
        }
        return groups;
    }

    private static List<List<FinancialFact>> Chains(IReadOnlyCollection<List<FinancialFact>> groups)
    {
        var chains = new List<List<FinancialFact>>();
        foreach (var group in groups)
        {
            var dates = group.Select(DatesOf).ToHashSet();
            var touching = chains
                .Where(chain => chain.Exists(row => dates.Contains(DatesOf(row))))
                .ToList();
            chains.RemoveAll(touching.Contains);
            chains.Add([.. touching.SelectMany(chain => chain), .. group]);
        }
        return chains;
    }

    private static (DateOnly Start, DateOnly End) DatesOf(FinancialFact row) =>
        (row.PeriodStart, row.PeriodEnd);

    private static (int FiscalYear, SecFiscalPeriod FiscalPeriod) LabelOf(FinancialFact row) =>
        (row.FiscalYear, row.FiscalPeriod);

    private static (DateOnly First, DateOnly Last) Joined(
        (DateOnly First, DateOnly Last) one,
        (DateOnly First, DateOnly Last) other
    ) =>
        (
            one.First < other.First ? one.First : other.First,
            one.Last > other.Last ? one.Last : other.Last
        );

    // Whether a group holds the row's dates, with the key or without it.
    private bool IsOfAGroup(FinancialFact row) => _chains.ContainsKey(DatesOf(row));

    private static bool AreNear(List<FinancialFact> rows, Func<FinancialFact, DateOnly> day) =>
        AreNear(rows.Min(day), rows.Max(day));

    private static bool AreNear(
        (DateOnly Start, DateOnly End) one,
        (DateOnly Start, DateOnly End) other
    ) => AreNear(one.Start, other.Start) && AreNear(one.End, other.End);

    private static bool AreNear(DateOnly one, DateOnly other) =>
        Math.Abs(one.DayNumber - other.DayNumber) <= NotedFigure.MaxPeriodGroupDays;

    public bool IsEmpty => _statementRows.Count == 0;

    /// <summary>
    /// The release rows already selected for this statement. A shared tag can still fill a line the release omits.
    /// </summary>
    public void ExcludeReleases(
        IReadOnlyList<StatementLine> statementLines,
        IReadOnlyCollection<(StatementLine Line, ReleaseStatementFigure Figure)> releases
    )
    {
        if (IsEmpty || releases.Count == 0)
            return;
        foreach (var line in releases.ToLookup(release => release.Line, release => release.Figure))
        {
            var named = _figures
                .Where(entry => RankOf(entry.Value.Concept, line.Key.Concepts) >= 0)
                .Select(entry => entry.Key)
                .ToList();
            var covered = named.Where(row => line.Any(release => Covers(release, row))).ToHashSet();
            if (covered.Count == 0)
                continue;
            // A covered winner cannot leave its losing alternatives to offer or date the same flow period.
            if (!_areBalances)
            {
                foreach (var period in named.GroupBy(LabelOf))
                {
                    var end = period.Max(row => row.PeriodEnd);
                    var candidates = Dated(period, end);
                    if (
                        covered.Contains(
                            Preferred(candidates, line.Key.Concepts, earliestFiled: false)
                        )
                    )
                        _releaseCoveredLines.UnionWith(period.Select(row => (row, line.Key)));
                }
            }
            _releaseCoveredLines.UnionWith(covered.Select(row => (row, line.Key)));
        }
        if (_releaseCoveredLines.Count > 0)
            _statementRows = _figures
                .Where(entry =>
                    statementLines.Any(line =>
                        RankOf(entry.Value.Concept, line.Concepts) >= 0
                        && !_releaseCoveredLines.Contains((entry.Key, line))
                    )
                )
                .Select(entry => entry.Key)
                .ToList();
    }

    private bool Covers(ReleaseStatementFigure release, FinancialFact row)
    {
        if (release.PeriodType != row.PeriodType)
            return false;
        if (_areBalances)
            return release.PeriodEnd == row.PeriodEnd;
        // A running total can carry a quarter's stamp. The release reader and the statement use elapsed days.
        if (
            row.FiscalPeriod is >= SecFiscalPeriod.Q1 and <= SecFiscalPeriod.Q4
            && release.PeriodEnd.DayNumber - release.PeriodStart.DayNumber
                > FiscalPeriodSpanDays.MaxQuarter
        )
            return false;

        var dates = DatesOf(row);
        // Dates can match across fiscal stamps. Any shift must be proved at both endpoints by the host's group.
        return (release.PeriodStart, release.PeriodEnd) == dates
            || _groupedSpans.TryGetValue(dates, out var span)
                && release.PeriodStart >= span.First.Start
                && release.PeriodStart <= span.Last.Start
                && release.PeriodEnd >= span.First.End
                && release.PeriodEnd <= span.Last.End;
    }

    /// <summary>The fiscal periods that have a figure.</summary>
    public IEnumerable<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> Periods =>
        _statementRows.Select(LabelOf).Distinct();

    /// <summary>The figure a row was made from; null for any other fact.</summary>
    public NotedFigure Of(FinancialFact fact) =>
        fact?.Unmodified(_figures.ContainsKey) is { } row ? _figures.GetValueOrDefault(row) : null;

    /// <summary>The latest day a figure of the fiscal period ends on; null where it has none.</summary>
    public DateOnly? EndOf(int fiscalYear, SecFiscalPeriod fiscalPeriod) =>
        _statementRows
            .Where(row => row.FiscalYear == fiscalYear && row.FiscalPeriod == fiscalPeriod)
            .Max(row => (DateOnly?)row.PeriodEnd);

    /// <summary>
    /// The first and the last day the figures end a fiscal period on, for a statement of it that ends on
    /// <paramref name="periodEnd"/>; that day alone where the host joins no other to it.
    /// </summary>
    public (DateOnly First, DateOnly Last) EndsAround(
        (int FiscalYear, SecFiscalPeriod FiscalPeriod) label,
        DateOnly periodEnd
    ) => Hull(DatedOnStatement(label, periodEnd, _statementRows), periodEnd);

    /// <summary>
    /// The row for one line of the statement of a fiscal period that ends on <paramref name="periodEnd"/>; null where
    /// there is none.
    /// </summary>
    public FinancialFact For(
        StatementLine line,
        (int FiscalYear, SecFiscalPeriod FiscalPeriod) label,
        DateOnly periodEnd
    )
    {
        var candidates = DatedOnStatement(label, periodEnd, _figures.Keys);
        if (_releaseCoveredLines.Count > 0)
            candidates = UncoveredOnStatement(candidates.ToList(), line);
        var row = Preferred(candidates, line.Concepts, earliestFiled: false);
        return row != null && !_ambiguous.Contains(row) ? row : null;
    }

    private IEnumerable<FinancialFact> UncoveredOnStatement(
        IReadOnlyList<FinancialFact> candidates,
        StatementLine line
    )
    {
        bool Covered(FinancialFact row) => _releaseCoveredLines.Contains((row, line));
        if (!candidates.Any(Covered))
            return candidates;
        // A stored fact can anchor a statement on an earlier day. Preserve the choice at that anchor
        // within each fiscal period, including when a distinct period ends on the same day.
        var coveredLabels = candidates
            .GroupBy(LabelOf)
            .Where(period => Covered(Preferred(period, line.Concepts, earliestFiled: false)))
            .Select(period => period.Key)
            .ToHashSet();
        return candidates.Where(row => !Covered(row) && !coveredLabels.Contains(LabelOf(row)));
    }

    // The rows that end on the statement's day, whatever label their report gives them, and those of a group of the
    // statement's own label that end near it. Another label's group says nothing of this period's days.
    private IEnumerable<FinancialFact> DatedOnStatement(
        (int FiscalYear, SecFiscalPeriod FiscalPeriod) label,
        DateOnly periodEnd,
        IEnumerable<FinancialFact> rows
    ) =>
        Dated(rows, periodEnd)
            .Where(row =>
                (row.PeriodEnd == periodEnd || LabelOf(row) == label)
                && (_areBalances || StatementLineFacts.MeasuresGranularity(row, label.FiscalPeriod))
            );

    private (DateOnly First, DateOnly Last) Hull(IEnumerable<FinancialFact> rows, DateOnly day)
    {
        var ends = rows.Select(EndsOf).Append((First: day, Last: day)).ToList();
        return (ends.Min(end => end.First), ends.Max(end => end.Last));
    }

    /// <summary>
    /// One row for each period no other figure is for: a flow has one a fiscal period, ending on the latest day stated
    /// for it or on another day of the same group, and a balance one a date, as the stored rows have.
    /// </summary>
    /// <param name="shown">Every row the reading shows, before any cut by date or number.</param>
    /// <param name="stored">Every fact stored for the line, shown or not.</param>
    /// <param name="concepts">The line's concepts, preferred first.</param>
    /// <param name="form">Keeps the figures filed on this form; null keeps all.</param>
    /// <param name="earliestFiled">Takes a period's first filed figure instead of its latest.</param>
    /// <param name="releases">The release figures this answer prints for the alias.</param>
    public List<FinancialFact> Beside(
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<FinancialFact> stored,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        DocumentType form,
        bool earliestFiled,
        IReadOnlyCollection<ReleaseStatementFigure> releases
    ) =>
        _figures
            .Keys.Where(row =>
                (form == null || StatementTableForms.Filed(row.Form) == form)
                && !shown.Any(fact => Fills(fact, row))
                && !stored.Any(fact => Measures(fact, row))
            )
            .GroupBy(row =>
                _areBalances
                    ? (row.PeriodEnd, 0, SecFiscalPeriod.FullYear)
                    : (default(DateOnly), row.FiscalYear, row.FiscalPeriod)
            )
            .Select(period =>
                Preferred(Dated(period, period.Max(row => row.PeriodEnd)), concepts, earliestFiled)
            )
            .Where(row => row != null && !_ambiguous.Contains(row))
            // A later report can restate the period under its own label; the earliest label is the period's own.
            .GroupBy(row => _chains.GetValueOrDefault(DatesOf(row), DatesOf(row)))
            .SelectMany(chain =>
                OnePerPeriod(chain.OrderBy(row => row.FiscalYear).ThenBy(row => row.FiscalPeriod))
            )
            // Choose the note and its fiscal label first so a release never promotes a losing note.
            .Where(row => !releases.Any(release => Covers(release, row)))
            .ToList();

    // The first of the rows that are near each other. Rows with the same dates always are.
    private static List<FinancialFact> OnePerPeriod(IEnumerable<FinancialFact> rows)
    {
        var kept = new List<FinancialFact>();
        // Asked of one row at a time, so each is compared with the rows kept before it.
        bool IsAnotherPeriod(FinancialFact row) =>
            !kept.Exists(other => AreNear(DatesOf(other), DatesOf(row)));
        foreach (var row in rows.Where(IsAnotherPeriod))
            kept.Add(row);
        return kept;
    }

    // The rows that end on the day, and those of their groups that end near it.
    private IEnumerable<FinancialFact> Dated(IEnumerable<FinancialFact> rows, DateOnly end) =>
        rows.Where(row =>
            row.PeriodEnd == end
            || _groups.TryGetValue(row, out var group)
                && group.Exists(other => other.PeriodEnd == end)
        );

    /// <summary>Whether a fact shown is a figure for the row's own period, by its dates or by its fiscal label.</summary>
    public bool Fills(FinancialFact fact, FinancialFact row) =>
        Measures(fact, row)
        || !_areBalances
            && StatementLineFacts.MeasuresGranularity(fact, row.FiscalPeriod)
            && (fact.FiscalYear, fact.FiscalPeriod) == (row.FiscalYear, row.FiscalPeriod);

    // A stored fact is judged by its dates alone: a report files its earlier columns under its own label too.
    private bool Measures(FinancialFact fact, FinancialFact row) =>
        Measures(fact, row, EndsOf(row));

    private bool Measures(
        FinancialFact fact,
        FinancialFact row,
        (DateOnly First, DateOnly Last) ends
    ) =>
        fact.PeriodEnd >= ends.First
        && fact.PeriodEnd <= ends.Last
        && (_areBalances || StatementLineFacts.MeasuresGranularity(fact, row.FiscalPeriod));

    private (DateOnly First, DateOnly Last) EndsOf(FinancialFact row) =>
        _ends.TryGetValue(row, out var ends) ? ends : (row.PeriodEnd, row.PeriodEnd);

    /// <summary>
    /// Whether a fact stored for the line, shown or not, is a figure for the period of the row or of the statement it
    /// is for: a report's column gives way to a fact on any day the statement's own group dates the period.
    /// </summary>
    public bool IsStored(
        FinancialFact row,
        StatementLine line,
        (int FiscalYear, SecFiscalPeriod FiscalPeriod) label,
        DateOnly periodEnd,
        IReadOnlyCollection<FinancialFact> stored,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        var ids = line
            .Concepts.Select(concept =>
                conceptIdByKey.GetValueOrDefault((concept.Taxonomy, concept.Tag))
            )
            .ToHashSet();
        var ends = Hull(
            DatedOnStatement(label, periodEnd, _statementRows)
                .Where(other => LabelOf(other) == label)
                .Append(row),
            periodEnd
        );
        return stored.Any(fact =>
            ids.Contains(fact.FinancialConceptId) && Measures(fact, row, ends)
        );
    }

    /// <summary>
    /// The figure's value for the table, on today's share basis only where the host states the basis it is on.
    /// </summary>
    public static FactSplitRestatement Restate(
        NotedFigure figure,
        FactSplitKind kind,
        IReadOnlyCollection<StockSplit> splits,
        Guid listingId
    ) =>
        figure.ShareBasisDate is { } basis
            // The host's date stands for a count on its own day too, which is otherwise read from its period end.
            ? FactSplitBasis.Restate(figure.Value, kind, basis, basis, splits, listingId)
            : new FactSplitRestatement(figure.Value, kind, Adjusted: false, Unresolved: false);

    // The order stored facts are picked in: a periodic report before any other filing that repeats the figure, then
    // the line's preferred concept, then the filing's day and its accession. Without a group, of what is left equal
    // the first one listed is taken. Where a group holds the dates, the host's order decides nothing: the later end,
    // the earlier start and the earlier label do, and then no figure is shown if the amounts differ.
    private FinancialFact Preferred(
        IEnumerable<FinancialFact> rows,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        bool earliestFiled
    )
    {
        var named = rows.Select(row => (Row: row, Rank: RankOf(_figures[row].Concept, concepts)))
            .Where(entry => entry.Rank >= 0)
            .ToList();
        var byReport = named
            .OrderBy(entry =>
                FinancialFactSourcePriority.Rank(
                    entry.Row.Form,
                    entry.Row.PeriodStart,
                    entry.Row.PeriodEnd
                )
            )
            .ThenBy(entry => entry.Rank);
        var ranked = earliestFiled
            ? byReport
                .ThenBy(entry => entry.Row.FiledDate)
                .ThenBy(entry => entry.Row.AccessionNumber, StringComparer.Ordinal)
            : byReport
                .ThenByDescending(entry => entry.Row.FiledDate)
                .ThenByDescending(entry => entry.Row.AccessionNumber, StringComparer.Ordinal);
        if (named.Exists(entry => IsOfAGroup(entry.Row)))
            ranked = ranked
                .ThenByDescending(entry => entry.Row.PeriodEnd)
                .ThenBy(entry => entry.Row.PeriodStart)
                .ThenBy(entry => entry.Row.FiscalYear)
                .ThenBy(entry => entry.Row.FiscalPeriod)
                .ThenBy(entry => _figures[entry.Row].Note, StringComparer.Ordinal)
                .ThenBy(entry => _figures[entry.Row].CardNote, StringComparer.Ordinal);
        return ranked.Select(entry => entry.Row).FirstOrDefault();
    }

    private static int RankOf(
        FinancialConceptAliases.ConceptRef concept,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    )
    {
        for (var rank = 0; rank < concepts.Count; rank++)
            if (concepts[rank].Taxonomy == concept.Taxonomy && concepts[rank].Tag == concept.Tag)
                return rank;
        return -1;
    }

    private static FinancialFact Row(Guid issuerId, NotedFigure figure) =>
        new()
        {
            EquityIssuerId = issuerId,
            FinancialConceptId = Guid.Empty,
            DocumentId = figure.DocumentId,
            Unit = figure.Unit,
            PeriodType =
                figure.PeriodStart == figure.PeriodEnd
                    ? FactPeriodType.Instant
                    : FactPeriodType.Duration,
            PeriodStart = figure.PeriodStart,
            PeriodEnd = figure.PeriodEnd,
            Value = figure.Value,
            FiscalYear = figure.FiscalYear,
            FiscalPeriod = figure.FiscalPeriod,
            Form = figure.Form,
            FiledDate = figure.FiledDate,
            AccessionNumber = figure.AccessionNumber,
        };
}
