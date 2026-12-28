using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.Extensions.Logging;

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

    private NotedFigureRows(bool areBalances, Dictionary<FinancialFact, NotedFigure> figures)
    {
        _areBalances = areBalances;
        _figures = figures;
    }

    public static NotedFigureRows Empty { get; } = new(false, []);

    /// <summary>
    /// The source's figures under the concepts. One whose dates do not measure its period has no cell of its own: it is
    /// left out with a warning, so that the host learns of a figure it chose to show and nobody sees.
    /// </summary>
    /// <param name="areBalances">Whether the concepts are dated balances; the others are flows over a period.</param>
    /// <param name="knownOn">Keeps the figures filed by that day.</param>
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
        foreach (var figure in await source.Read(issuer, asked, cancellationToken) ?? [])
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
        return new NotedFigureRows(areBalances, figures);
    }

    public bool IsEmpty => _figures.Count == 0;

    /// <summary>The fiscal periods that have a figure.</summary>
    public IEnumerable<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> Periods =>
        _figures.Keys.Select(row => (row.FiscalYear, row.FiscalPeriod)).Distinct();

    /// <summary>The figure a row was made from; null for any other fact.</summary>
    public NotedFigure Of(FinancialFact fact) =>
        fact?.Unmodified(_figures.ContainsKey) is { } row ? _figures.GetValueOrDefault(row) : null;

    /// <summary>The latest day a figure of the fiscal period ends on; null where it has none.</summary>
    public DateOnly? EndOf(int fiscalYear, SecFiscalPeriod fiscalPeriod) =>
        _figures
            .Keys.Where(row => row.FiscalYear == fiscalYear && row.FiscalPeriod == fiscalPeriod)
            .Max(row => (DateOnly?)row.PeriodEnd);

    /// <summary>
    /// The row for one statement line, in the period of that length ending on <paramref name="periodEnd"/>; null
    /// where there is none.
    /// </summary>
    public FinancialFact For(
        StatementLine line,
        SecFiscalPeriod fiscalPeriod,
        DateOnly periodEnd
    ) =>
        Preferred(
            _figures.Keys.Where(row =>
                row.PeriodEnd == periodEnd
                && (_areBalances || StatementLineFacts.MeasuresGranularity(row, fiscalPeriod))
            ),
            line.Concepts,
            earliestFiled: false
        );

    /// <summary>
    /// One row for each period no other figure is for: a flow has one a fiscal period, ending on the latest day stated
    /// for it, and a balance one a date, as the stored rows have.
    /// </summary>
    /// <param name="shown">Every row the reading shows, before any cut by date or number.</param>
    /// <param name="stored">Every fact stored for the line, shown or not.</param>
    /// <param name="concepts">The line's concepts, preferred first.</param>
    /// <param name="form">Keeps the figures filed on this form; null keeps all.</param>
    /// <param name="earliestFiled">Takes a period's first filed figure instead of its latest.</param>
    public List<FinancialFact> Beside(
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<FinancialFact> stored,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        DocumentType form,
        bool earliestFiled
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
            {
                var end = period.Max(row => row.PeriodEnd);
                return Preferred(
                    period.Where(row => row.PeriodEnd == end),
                    concepts,
                    earliestFiled
                );
            })
            // A later report can restate the period under its own label; the earliest label is the period's own.
            .GroupBy(row => (row.PeriodStart, row.PeriodEnd))
            .Select(span =>
                span.OrderBy(row => row.FiscalYear).ThenBy(row => row.FiscalPeriod).First()
            )
            .ToList();

    /// <summary>Whether a fact shown is a figure for the row's own period, by its dates or by its fiscal label.</summary>
    public bool Fills(FinancialFact fact, FinancialFact row) =>
        Measures(fact, row)
        || !_areBalances
            && StatementLineFacts.MeasuresGranularity(fact, row.FiscalPeriod)
            && (fact.FiscalYear, fact.FiscalPeriod) == (row.FiscalYear, row.FiscalPeriod);

    // A stored fact is judged by its dates alone: a report files its earlier columns under its own label too.
    private bool Measures(FinancialFact fact, FinancialFact row) =>
        fact.PeriodEnd == row.PeriodEnd
        && (_areBalances || StatementLineFacts.MeasuresGranularity(fact, row.FiscalPeriod));

    /// <summary>Whether a fact stored for the line, shown or not, is a figure for the row's own period.</summary>
    public bool IsStored(
        FinancialFact row,
        StatementLine line,
        IReadOnlyCollection<FinancialFact> stored,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        var ids = line
            .Concepts.Select(concept =>
                conceptIdByKey.GetValueOrDefault((concept.Taxonomy, concept.Tag))
            )
            .ToHashSet();
        return stored.Any(fact => ids.Contains(fact.FinancialConceptId) && Measures(fact, row));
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
    // the line's preferred concept, then the filing's day and its accession.
    private FinancialFact Preferred(
        IEnumerable<FinancialFact> rows,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        bool earliestFiled
    )
    {
        var ranked = rows.Select(row => (Row: row, Rank: RankOf(_figures[row].Concept, concepts)))
            .Where(entry => entry.Rank >= 0)
            .OrderBy(entry =>
                FinancialFactSourcePriority.Rank(
                    entry.Row.Form,
                    entry.Row.PeriodStart,
                    entry.Row.PeriodEnd
                )
            )
            .ThenBy(entry => entry.Rank);
        return (
            earliestFiled
                ? ranked
                    .ThenBy(entry => entry.Row.FiledDate)
                    .ThenBy(entry => entry.Row.AccessionNumber, StringComparer.Ordinal)
                : ranked
                    .ThenByDescending(entry => entry.Row.FiledDate)
                    .ThenByDescending(entry => entry.Row.AccessionNumber, StringComparer.Ordinal)
        )
            .Select(entry => entry.Row)
            .FirstOrDefault();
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
