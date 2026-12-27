using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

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

    /// <summary>The source's figures under the concepts, without any whose dates do not measure its period.</summary>
    /// <param name="areBalances">Whether the concepts are dated balances; the others are flows over a period.</param>
    /// <param name="knownOn">Keeps the figures filed by that day.</param>
    public static async Task<NotedFigureRows> Read(
        INotedFigureSource source,
        EquityIssuer issuer,
        IEnumerable<FinancialConceptAliases.ConceptRef> concepts,
        bool areBalances,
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
            var row = Row(issuer.Id, figure);
            if (
                keys.Contains((figure.Concept.Taxonomy, figure.Concept.Tag))
                && (knownOn == null || figure.FiledDate <= knownOn)
                && (
                    areBalances
                        ? row.PeriodType == FactPeriodType.Instant
                        : StatementLineFacts.MeasuresGranularity(row, row.FiscalPeriod)
                )
            )
                figures.Add(row, figure);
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

    /// <summary>One row for each period none of <paramref name="shown"/> fills.</summary>
    /// <param name="shown">Every row the reading shows, before any cut by date or number.</param>
    /// <param name="concepts">The line's concepts, preferred first.</param>
    /// <param name="form">Keeps the figures filed on this form; null keeps all.</param>
    /// <param name="earliestFiled">Takes a period's first filed figure instead of its latest.</param>
    public List<FinancialFact> Beside(
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        DocumentType form,
        bool earliestFiled
    ) =>
        _figures
            .Keys.Where(row =>
                (form == null || StatementTableForms.Filed(row.Form) == form)
                && !shown.Any(fact => Fills(fact, row))
            )
            .GroupBy(row => (row.PeriodEnd, Length: _areBalances ? null : LengthOf(row)))
            .Select(period => Preferred(period, concepts, earliestFiled))
            .ToList();

    /// <summary>Whether the fact is a figure for the row's own period, by its dates or by its fiscal label.</summary>
    public bool Fills(FinancialFact fact, FinancialFact row) =>
        _areBalances
            ? fact.PeriodEnd == row.PeriodEnd
            : StatementLineFacts.MeasuresGranularity(fact, row.FiscalPeriod)
                && (
                    fact.PeriodEnd == row.PeriodEnd
                    || (fact.FiscalYear, fact.FiscalPeriod) == (row.FiscalYear, row.FiscalPeriod)
                );

    private FinancialFact Preferred(
        IEnumerable<FinancialFact> rows,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        bool earliestFiled
    ) =>
        rows.Select(row => (Row: row, Rank: RankOf(_figures[row].Concept, concepts)))
            .Where(entry => entry.Rank >= 0)
            .OrderBy(entry => entry.Rank)
            .ThenBy(entry =>
                earliestFiled ? entry.Row.FiledDate.DayNumber : -entry.Row.FiledDate.DayNumber
            )
            .ThenByDescending(entry => entry.Row.AccessionNumber, StringComparer.Ordinal)
            .Select(entry => entry.Row)
            .FirstOrDefault();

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

    // A year, a half-year and a quarter can end on one day, and each has a row of its own.
    private static SecFiscalPeriod? LengthOf(FinancialFact row) =>
        row.FiscalPeriod switch
        {
            SecFiscalPeriod.FullYear => SecFiscalPeriod.FullYear,
            SecFiscalPeriod.H1 or SecFiscalPeriod.H2 => SecFiscalPeriod.H1,
            _ => SecFiscalPeriod.Q1,
        };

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
