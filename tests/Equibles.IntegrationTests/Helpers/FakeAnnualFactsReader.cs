using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// A host reader stating chosen annual histories per issuer; an issuer it was given nothing for reads as unhandled
/// (null). Counts its reads, so a test can tell the tools read each issuer once.
/// </summary>
internal sealed class FakeAnnualFactsReader : IAnnualFinancialFactsReader
{
    private readonly Dictionary<Guid, AnnualFactsReading> _readings = [];

    public int Reads { get; private set; }

    public FakeAnnualFactsReader States(
        Guid issuerId,
        AnnualFactsMetric metric,
        params AnnualFact[] figures
    )
    {
        var histories = _readings.TryGetValue(issuerId, out var reading)
            ? reading.Metrics.ToDictionary(m => m, m => reading.History(m))
            : new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>();
        histories[metric] = figures;
        _readings[issuerId] = new AnnualFactsReading(histories);
        return this;
    }

    public Task<AnnualFactsReading> Read(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    )
    {
        Reads++;
        return Task.FromResult(_readings.GetValueOrDefault(issuer.Id));
    }

    /// <summary>
    /// A calendar-year figure with no concept, form or accession, dated (and on the share basis of) 15 February of the
    /// next year.
    /// </summary>
    public static AnnualFact Figure(
        int year,
        decimal value,
        string unit = "USD",
        FactSplitKind split = FactSplitKind.None
    ) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Unit = unit,
            FiledValue = value,
            FiledDate = new DateOnly(year + 1, 2, 15),
            ShareBasisDate = new DateOnly(year + 1, 2, 15),
            SplitKind = split,
        };
}
