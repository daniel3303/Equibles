using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>
/// The annual figures a host states (<see cref="IAnnualFinancialFactsReader"/>) as fact rows the tools read like any
/// other, keyed by issuer and metric, and the figure behind each row. A row is a copy made here, never stored; one
/// with no concept carries <see cref="Guid.Empty"/>, an id no stored concept has, so no concept-keyed rule claims it.
/// Empty, the default without a reader, changes nothing a tool reads. A row's own FiledDate is a placeholder where its
/// figure names no filing: read <see cref="FiledDateOf"/> and <see cref="Restate"/>, never the row's date.
/// </summary>
internal sealed class AnnualFactRows
{
    private readonly Dictionary<
        (Guid IssuerId, AnnualFactsMetric Metric),
        IReadOnlyList<FinancialFact>
    > _rows;
    private readonly Dictionary<FinancialFact, AnnualFact> _figures;
    private readonly Dictionary<FinancialFact, FinancialFact> _ownReport;

    private AnnualFactRows(
        Dictionary<(Guid IssuerId, AnnualFactsMetric Metric), IReadOnlyList<FinancialFact>> rows,
        Dictionary<FinancialFact, AnnualFact> figures,
        Dictionary<FinancialFact, FinancialFact> ownReport
    )
    {
        _rows = rows;
        _figures = figures;
        _ownReport = ownReport;
    }

    public static AnnualFactRows Empty { get; } =
        new([], new Dictionary<FinancialFact, AnnualFact>(ReferenceEqualityComparer.Instance), []);

    public bool IsEmpty => _rows.Count == 0;

    /// <summary>The rows of each issuer's reading, every metric it states.</summary>
    public static AnnualFactRows From(
        IEnumerable<(Guid IssuerId, AnnualFactsReading Reading)> readings
    )
    {
        var rows = new Dictionary<(Guid, AnnualFactsMetric), IReadOnlyList<FinancialFact>>();
        var figures = new Dictionary<FinancialFact, AnnualFact>(ReferenceEqualityComparer.Instance);
        var ownReport = new Dictionary<FinancialFact, FinancialFact>(
            ReferenceEqualityComparer.Instance
        );
        foreach (var (issuerId, reading) in readings)
        {
            if (reading == null)
                continue;
            foreach (var metric in reading.Metrics)
            {
                var history = reading
                    .History(metric)
                    .Select(figure => (Figure: figure, Row: Row(issuerId, figure)))
                    .ToList();
                foreach (var (figure, row) in history)
                {
                    figures.Add(row, figure);
                    if (figure.InOwnReport is { } own)
                    {
                        var ownRow = Row(issuerId, own);
                        figures.Add(ownRow, own);
                        ownReport.Add(row, ownRow);
                    }
                }
                rows[(issuerId, metric)] = history.Select(entry => entry.Row).ToList();
            }
        }
        return rows.Count == 0 ? Empty : new AnnualFactRows(rows, figures, ownReport);
    }

    /// <summary>
    /// Reads each distinct issuer once, one after another (a host reader may share one database scope); empty
    /// without a reader.
    /// </summary>
    public static async Task<AnnualFactRows> Read(
        IAnnualFinancialFactsReader reader,
        IEnumerable<EquityIssuer> issuers,
        CancellationToken cancellationToken = default
    )
    {
        if (reader == null)
            return Empty;
        var readings = new List<(Guid, AnnualFactsReading)>();
        foreach (var issuer in issuers.DistinctBy(issuer => issuer.Id))
            readings.Add((issuer.Id, await reader.Read(issuer, cancellationToken)));
        return From(readings);
    }

    /// <summary>Whether the issuer's reading states the metric, figures or none.</summary>
    public bool Overrides(Guid issuerId, AnnualFactsMetric metric) =>
        _rows.ContainsKey((issuerId, metric));

    /// <summary>The issuer's annual rows of the metric; null where its reading does not state the metric.</summary>
    public IReadOnlyList<FinancialFact> Annual(Guid issuerId, AnnualFactsMetric metric) =>
        _rows.GetValueOrDefault((issuerId, metric));

    /// <summary>
    /// The row as the year's own report states it (<see cref="AnnualFact.InOwnReport"/>), for a reader that shows it
    /// beside that report's other lines; the row itself where no later report restates it.
    /// </summary>
    public FinancialFact InOwnReport(FinancialFact row) =>
        row == null ? null : _ownReport.GetValueOrDefault(row, row);

    /// <summary>Whether the row is a later annual report's figure for the year.</summary>
    public bool IsRestated(FinancialFact row) => row != null && _ownReport.ContainsKey(row);

    /// <summary>The figure a row was made from; null for any other fact.</summary>
    public AnnualFact FigureOf(FinancialFact fact) =>
        fact == null ? null : _figures.GetValueOrDefault(fact);

    /// <summary>
    /// <paramref name="rows"/> with every annual row replaced by the issuer's stated ones, quarters kept as they are;
    /// the rows unchanged where the reading does not state the metric. A year's stated rows take the place of its
    /// first annual row, so a later sort that keeps ties in order (a year and its fourth quarter end on one day)
    /// orders them as it did the facts; a year the facts lack follows them, a withheld year leaves its place empty.
    /// </summary>
    public List<FinancialFact> ReplaceAnnual(
        Guid issuerId,
        AnnualFactsMetric metric,
        IEnumerable<FinancialFact> rows
    )
    {
        if (Annual(issuerId, metric) is not { } annual)
            return [.. rows];
        var pending = annual.ToLookup(row => row.FiscalYear);
        var placed = new HashSet<int>();
        var replaced = new List<FinancialFact>();
        foreach (var row in rows)
        {
            if (row.FiscalPeriod != SecFiscalPeriod.FullYear)
                replaced.Add(row);
            else if (placed.Add(row.FiscalYear))
                replaced.AddRange(pending[row.FiscalYear]);
        }
        replaced.AddRange(annual.Where(row => !placed.Contains(row.FiscalYear)));
        return replaced;
    }

    /// <summary>
    /// The issuer's comparable figure for a fiscal year, the one ending latest where a year is named twice (the host's
    /// first where two end on one day); null where the reading states none for that year.
    /// </summary>
    public FinancialFact ComparableFor(Guid issuerId, AnnualFactsMetric metric, int fiscalYear) =>
        (Annual(issuerId, metric) ?? [])
            .Where(row => row.FiscalYear == fiscalYear && _figures[row].IsComparable)
            .OrderByDescending(row => row.PeriodEnd)
            .FirstOrDefault();

    /// <summary>
    /// The issuer's figure for one fiscal year ending on <paramref name="periodEnd"/>, the period a statement shows;
    /// the host's first where it states two; null where the reading states none for it.
    /// </summary>
    public FinancialFact For(
        Guid issuerId,
        AnnualFactsMetric metric,
        int fiscalYear,
        DateOnly periodEnd
    ) =>
        (Annual(issuerId, metric) ?? []).FirstOrDefault(row =>
            row.FiscalYear == fiscalYear && row.PeriodEnd == periodEnd
        );

    /// <summary>How a split moves the fact: the host's classification for a stated row, else its concept's.</summary>
    public FactSplitKind SplitKind(
        FinancialFact fact,
        FinancialConceptAliases.ConceptRef concept
    ) => FigureOf(fact)?.SplitKind ?? FactSplitBasis.Classify(fact, concept);

    /// <summary>
    /// When the fact's filing was filed: the stated figure's own date, null where it names no filing; any other
    /// fact's filed date.
    /// </summary>
    public DateOnly? FiledDateOf(FinancialFact fact) =>
        FigureOf(fact) is { } figure ? figure.FiledDate : fact.FiledDate;

    /// <summary>
    /// Restates a fact onto today's share basis as <see cref="FactSplitBasis"/> does; a stated figure from the date
    /// the host names its share basis on. One a split moves whose basis it cannot name stays as filed, marked
    /// unresolved, unless no split of the listing could move it.
    /// </summary>
    public FactSplitRestatement Restate(
        FinancialFact fact,
        FactSplitKind kind,
        IReadOnlyCollection<StockSplit> splits,
        Guid listingId
    )
    {
        if (FigureOf(fact) is not { } figure)
            return FactSplitBasis.Restate(fact, kind, splits, listingId);
        // A count observed at its period end needs no basis date.
        if (figure.ShareBasisDate != null || kind == FactSplitKind.ObservedShareCount)
            return FactSplitBasis.Restate(
                fact.Value,
                kind,
                fact.PeriodEnd,
                figure.ShareBasisDate.GetValueOrDefault(),
                splits,
                listingId
            );
        // From the earliest basis every split of the listing applies: one that moves the figure there leaves its
        // restatement unknown.
        var fromEarliest = FactSplitBasis.Restate(
            fact.Value,
            kind,
            fact.PeriodEnd,
            DateOnly.MinValue,
            splits,
            listingId
        );
        return fromEarliest.Adjusted || fromEarliest.Unresolved
            ? new FactSplitRestatement(fact.Value, kind, Adjusted: false, Unresolved: true)
            : fromEarliest;
    }

    /// <summary>Whether the fact is a stated figure carrying the sign its filing proves.</summary>
    public bool IsSignCorrected(FinancialFact fact) =>
        FigureOf(fact)?.Flags.HasFlag(AnnualFactFlags.SignCorrected) == true;

    private static FinancialFact Row(Guid issuerId, AnnualFact figure) =>
        new()
        {
            EquityIssuerId = issuerId,
            FinancialConceptId = figure.FinancialConceptId ?? Guid.Empty,
            DocumentId = figure.DocumentId,
            Unit = figure.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = figure.PeriodStart,
            PeriodEnd = figure.PeriodEnd,
            Value = figure.FiledValue,
            FiscalYear = figure.FiscalYear,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = figure.Form,
            FiledDate = figure.FiledDate.GetValueOrDefault(),
            AccessionNumber = figure.AccessionNumber,
        };
}
