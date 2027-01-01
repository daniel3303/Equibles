using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>A host that holds one figure of a fourth quarter outside its facts.</summary>
internal sealed class NotedRevenueHost(
    string tag,
    decimal millions,
    int year = 2023,
    DocumentType form = null
) : INotedFigureSource
{
    public const string Marker = "(unsettled)";

    public Task<IReadOnlyCollection<NotedFigure>> Read(
        EquityIssuer issuer,
        IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult<IReadOnlyCollection<NotedFigure>>([
            new()
            {
                Concept = new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, tag),
                PeriodStart = new DateOnly(year, 10, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                FiscalYear = year,
                FiscalPeriod = SecFiscalPeriod.Q4,
                Value = millions * 1_000_000m,
                Unit = "USD",
                Form = form ?? DocumentType.TenK,
                FiledDate = new DateOnly(year + 1, 2, 14),
                AccessionNumber = "noted",
                Note = "Two pages of the filing give this amount differently.",
                CardNote = "One amount is not settled.",
                Basis = "Unsettled",
                Marker = Marker,
            },
        ]);
}
