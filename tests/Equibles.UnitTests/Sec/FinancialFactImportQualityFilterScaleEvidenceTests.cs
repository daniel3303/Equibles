using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Newtonsoft.Json;

namespace Equibles.UnitTests.Sec;

// Recorded Company Facts where a filer tagged a figure a thousand- or million-fold off in some of its
// filings (Sec/Fixtures/README.md). Balance-sheet shapes are BalanceSheetEvaluatorTests'.
public class FinancialFactImportQualityFilterScaleEvidenceTests
{
    private const string NationalHealthCareTenK = "0001437749-26-005910";

    private static readonly Guid Issuer = Guid.NewGuid();

    // The FY2025 10-K restated FY2023 and FY2024 a million-fold, and the year only it states goes
    // with them.
    [Fact]
    public void Apply_AnnualReportRestatesEveryEarlierYearAMillionFold_RefusesItsOwnYearToo()
    {
        var (facts, concepts) = Load(
            "companyfacts-national-healthcare-general-and-administrative.json"
        );

        var result = FinancialFactImportQualityFilter.Apply(facts, concepts);

        var misscaled = facts.Where(f => f.AccessionNumber == NationalHealthCareTenK).ToList();
        misscaled
            .Select(f => f.Value)
            .Should()
            .BeEquivalentTo([21_412_000_000_000m, 26_236_000_000_000m, 27_498_000_000_000m]);
        result.Rejected.Should().Contain(misscaled);
        result.Accepted.Should().Contain(f => f.Value == 26_236_000m);
    }

    private static (
        List<FinancialFact> Facts,
        Dictionary<(FactTaxonomy, string), Guid> Concepts
    ) Load(string name)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name))
        );
        var concepts = response
            .Facts["us-gaap"]
            .Keys.ToDictionary(tag => (FactTaxonomy.UsGaap, tag), _ => Guid.NewGuid());
        var facts = response
            .Facts["us-gaap"]
            .SelectMany(concept =>
                concept
                    .Value.Units["USD"]
                    .Select(value => new FinancialFact
                    {
                        EquityIssuerId = Issuer,
                        FinancialConceptId = concepts[(FactTaxonomy.UsGaap, concept.Key)],
                        Unit = "USD",
                        PeriodType =
                            value.Start == null ? FactPeriodType.Instant : FactPeriodType.Duration,
                        PeriodStart = value.Start ?? value.End,
                        PeriodEnd = value.End,
                        Value = value.Val,
                        FiscalYear = value.End.Year,
                        Form = DocumentType.FromDisplayName(value.Form) ?? DocumentType.Other,
                        FiledDate = value.Filed,
                        AccessionNumber = value.Accn,
                    })
            )
            .ToList();
        return (facts, concepts);
    }
}
