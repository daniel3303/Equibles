using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>
/// The annual figures a host states (<see cref="IAnnualFinancialFactsReader"/>) as fact rows the tools read like any
/// other, keyed by issuer and metric, and the figure behind each row. A row is a copy made here, never stored; one
/// with no concept carries <see cref="Guid.Empty"/>, an id no stored concept has, so no concept-keyed rule claims it.
/// Empty, the default without a reader, changes nothing a tool reads.
/// </summary>
public sealed class AnnualFactRows
{
    private readonly Dictionary<
        (Guid IssuerId, AnnualFactsMetric Metric),
        IReadOnlyList<FinancialFact>
    > _rows;
    private readonly Dictionary<FinancialFact, AnnualFact> _figures;

    private AnnualFactRows(
        Dictionary<(Guid IssuerId, AnnualFactsMetric Metric), IReadOnlyList<FinancialFact>> rows,
        Dictionary<FinancialFact, AnnualFact> figures
    )
    {
        _rows = rows;
        _figures = figures;
    }

    public static AnnualFactRows Empty { get; } =
        new([], new Dictionary<FinancialFact, AnnualFact>(ReferenceEqualityComparer.Instance));

    public bool IsEmpty => _rows.Count == 0;

    /// <summary>The rows of each issuer's reading, every metric it states.</summary>
    public static AnnualFactRows From(
        IEnumerable<(Guid IssuerId, AnnualFactsReading Reading)> readings
    )
    {
        var rows = new Dictionary<(Guid, AnnualFactsMetric), IReadOnlyList<FinancialFact>>();
        var figures = new Dictionary<FinancialFact, AnnualFact>(ReferenceEqualityComparer.Instance);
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
                    figures.Add(row, figure);
                rows[(issuerId, metric)] = history.Select(entry => entry.Row).ToList();
            }
        }
        return rows.Count == 0 ? Empty : new AnnualFactRows(rows, figures);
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

    /// <summary>The figure a row was made from; null for any other fact.</summary>
    public AnnualFact FigureOf(FinancialFact fact) =>
        fact == null ? null : _figures.GetValueOrDefault(fact);

    /// <summary>
    /// <paramref name="rows"/> with every annual row replaced by the issuer's stated ones, quarters kept as they are;
    /// the rows unchanged where the reading does not state the metric.
    /// </summary>
    public List<FinancialFact> ReplaceAnnual(
        Guid issuerId,
        AnnualFactsMetric metric,
        IEnumerable<FinancialFact> rows
    ) =>
        Annual(issuerId, metric) is { } annual
            ? [.. rows.Where(row => row.FiscalPeriod != SecFiscalPeriod.FullYear), .. annual]
            : [.. rows];

    /// <summary>
    /// The issuer's comparable figure for a fiscal year, the one ending latest where a year is named twice; null
    /// where the reading states none for that year.
    /// </summary>
    public FinancialFact ComparableFor(Guid issuerId, AnnualFactsMetric metric, int fiscalYear) =>
        (Annual(issuerId, metric) ?? [])
            .Where(row => row.FiscalYear == fiscalYear && _figures[row].IsComparable)
            .OrderByDescending(row => row.PeriodEnd)
            .ThenByDescending(row => row.FiledDate)
            .FirstOrDefault();

    /// <summary>
    /// The issuer's figure for one fiscal year ending on <paramref name="periodEnd"/>, the period a statement shows;
    /// null where the reading states none for it.
    /// </summary>
    public FinancialFact For(
        Guid issuerId,
        AnnualFactsMetric metric,
        int fiscalYear,
        DateOnly periodEnd
    ) =>
        (Annual(issuerId, metric) ?? [])
            .Where(row => row.FiscalYear == fiscalYear && row.PeriodEnd == periodEnd)
            .OrderByDescending(row => row.FiledDate)
            .FirstOrDefault();

    /// <summary>How a split moves the fact: the host's classification for a stated row, else its concept's.</summary>
    public FactSplitKind SplitKind(
        FinancialFact fact,
        FinancialConceptAliases.ConceptRef concept
    ) => FigureOf(fact)?.SplitKind ?? FactSplitBasis.Classify(fact, concept);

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
            FiledDate = figure.FiledDate,
            AccessionNumber = figure.AccessionNumber,
        };
}
