using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Newtonsoft.Json;

namespace Equibles.UnitTests.Sec;

// Recorded Company Facts where a filer tagged a figure a thousand- or million-fold off in some of its
// filings (Sec/Fixtures/README.md), and the balance-sheet shapes the scale rules must leave alone.
public class FinancialFactImportQualityFilterScaleEvidenceTests
{
    private const string SolitronTenK = "0001437749-26-018779";
    private const string XcelTenK = "0001104659-26-043348";
    private const string NationalHealthCareTenK = "0001437749-26-005910";

    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid LongTermDebtId = Guid.NewGuid();
    private static readonly Guid LiabilitiesId = Guid.NewGuid();
    private static readonly Guid AssetsId = Guid.NewGuid();

    private static readonly IReadOnlyDictionary<(FactTaxonomy, string), Guid> BalanceSheetConcepts =
        new Dictionary<(FactTaxonomy, string), Guid>
        {
            [(FactTaxonomy.UsGaap, "LongTermDebt")] = LongTermDebtId,
            [(FactTaxonomy.UsGaap, "Liabilities")] = LiabilitiesId,
            [(FactTaxonomy.UsGaap, "Assets")] = AssetsId,
        };

    [Fact]
    public void Apply_QuarterlyReportsRepeatAThousandFoldDebt_KeepsTheAnnualReportsFigure()
    {
        var (facts, concepts) = Load("companyfacts-solitron-long-term-debt.json");
        var debt = facts
            .Where(f => f.FinancialConceptId == concepts[(FactTaxonomy.UsGaap, "LongTermDebt")])
            .ToList();

        var result = FinancialFactImportQualityFilter.Apply(facts, concepts);

        var annual = debt.Single(f =>
            f.AccessionNumber == SolitronTenK && f.PeriodEnd == new DateOnly(2026, 2, 28)
        );
        annual.Value.Should().Be(3_765_000m);
        result.Accepted.Should().Contain(annual);
        result
            .Rejected.Where(debt.Contains)
            .Should()
            .BeEquivalentTo(debt.Where(f => f.Value >= 1_000_000_000m))
            .And.HaveCount(5);
        result.Accepted.Should().Contain(debt.Where(f => f.Value < 1_000_000_000m));
    }

    [Fact]
    public void Apply_ProxiesRestateNetIncomeAMillionFold_KeepsTheAnnualReportAndRefusesTheProxies()
    {
        var (facts, concepts) = Load("companyfacts-xcel-brands-net-income.json");
        var netIncome = facts
            .Where(f =>
                f.FinancialConceptId == concepts[(FactTaxonomy.UsGaap, "NetIncomeLoss")]
                && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber > 350
                && f.PeriodEnd.Year >= 2024
            )
            .ToList();

        var result = FinancialFactImportQualityFilter.Apply(facts, concepts);

        var annual = netIncome.Where(f => f.AccessionNumber == XcelTenK).ToList();
        annual.Select(f => f.Value).Should().BeEquivalentTo([-22_395_000m, -17_461_000m]);
        result.Accepted.Should().Contain(annual);
        var proxies = netIncome.Where(f => FinancialFactSourcePriority.Rank(f.Form) > 0).ToList();
        proxies.Should().HaveCount(6);
        result.Rejected.Should().Contain(proxies);
    }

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

    [Fact]
    public void Apply_DebtRestatedByAnOrdinaryAmount_KeepsBothFilings()
    {
        var end = new DateOnly(2026, 2, 28);
        var original = SheetOf("original", DocumentType.TenK, end, debt: 3_765_000m);
        var restated = SheetOf(
            "restated",
            DocumentType.TenQ,
            end,
            debt: 4_120_000m,
            filed: new DateOnly(2026, 7, 13)
        );

        var result = FinancialFactImportQualityFilter.Apply(
            [.. original, .. restated],
            BalanceSheetConcepts
        );

        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Apply_InsolventFilerWithDebtFarAboveItsAssets_KeepsTheDebt()
    {
        var facts = SheetOf(
            "insolvent",
            DocumentType.TenQ,
            new DateOnly(2026, 9, 30),
            debt: 41_422_000m,
            liabilities: 52_100_000m,
            assets: 2_166_000m
        );

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result.Rejected.Should().BeEmpty();
    }

    // Alpha Investment's 10-Q for March 31, 2024: a shell with assets of 297 states current liabilities
    // 100 above its total liabilities, a typo rather than a scale error.
    [Fact]
    public void Apply_LineJustAboveItsTotalLiabilities_KeepsTheLine()
    {
        var facts = SheetOf(
            "typo",
            DocumentType.TenQ,
            new DateOnly(2024, 3, 31),
            debt: 5_019_540m,
            liabilities: 5_019_440m,
            assets: 297m
        );

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result.Rejected.Should().BeEmpty();
    }

    // The filer's own liabilities total is the mis-tagged figure: the debt passes it, but stays under
    // ten times total assets, so the correct debt line is kept and the wrong total is never judged.
    [Fact]
    public void Apply_LiabilitiesTotalTaggedFarTooSmall_KeepsTheDebt()
    {
        var facts = SheetOf(
            "small-total",
            DocumentType.TenK,
            new DateOnly(2012, 12, 31),
            debt: 2_325_500_000m,
            liabilities: 10_800_000m,
            assets: 4_631_600_000m
        );

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result.Rejected.Should().BeEmpty();
    }

    // A foreign filer's 6-Ks are its only interim reports, so they still outvote one another (Kamada).
    [Fact]
    public void Apply_InterimReportsWithNoPeriodicReportDisagreeAThousandFold_RefusesTheOutnumberedOne()
    {
        var quarter = new DateOnly(2023, 3, 31);
        FinancialFact[] facts =
        [
            Instant(LongTermDebtId, "first-6k", DocumentType.SixK, quarter, 27_120_000m, null),
            Instant(
                LongTermDebtId,
                "second-6k",
                DocumentType.SixK,
                quarter,
                27_120_000m,
                new DateOnly(2024, 5, 1)
            ),
            Instant(
                LongTermDebtId,
                "thousands-6k",
                DocumentType.SixK,
                quarter,
                27_120m,
                new DateOnly(2024, 8, 1)
            ),
        ];

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result.Rejected.Should().ContainSingle().Which.AccessionNumber.Should().Be("thousands-6k");
    }

    // Atrion's FY2023 10-K tagged both totals in thousands beside lines in dollars; its earlier 10-K
    // states the comparative date's assets a thousand-fold larger, so its totals judge none of its
    // lines.
    [Fact]
    public void Apply_BothTotalsAThousandFoldBelowAnotherFilings_KeepsTheLines()
    {
        var yearEnd = new DateOnly(2023, 12, 31);
        var priorYearEnd = new DateOnly(2022, 12, 31);
        FinancialFact[] facts =
        [
            .. SheetOf(
                "earlier-10k",
                DocumentType.TenK,
                priorYearEnd,
                debt: 75_000_000m,
                liabilities: 25_171_000m,
                assets: 264_712_000m
            ),
            .. SheetOf(
                "thousands-10k",
                DocumentType.TenK,
                priorYearEnd,
                debt: 75_000_000m,
                liabilities: 25_171m,
                assets: 264_712m,
                filed: new DateOnly(2024, 2, 29)
            ),
            .. SheetOf(
                "thousands-10k",
                DocumentType.TenK,
                yearEnd,
                debt: 25_000_000m,
                liabilities: 17_936m,
                assets: 260_825m,
                filed: new DateOnly(2024, 2, 29)
            ),
        ];

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result.Accepted.Where(f => f.FinancialConceptId == LongTermDebtId).Should().HaveCount(3);
    }

    // With no other filing to show its totals are the mis-scaled figures, a filing whose totals are
    // both a thousand-fold low loses a correct line: the date reads no debt rather than a wrong one.
    [Fact]
    public void Apply_BothTotalsAThousandFoldLowAndNothingToCompare_RefusesTheLine()
    {
        var facts = SheetOf(
            "thousands-10k",
            DocumentType.TenK,
            new DateOnly(2023, 12, 31),
            debt: 25_000_000m,
            liabilities: 17_936m,
            assets: 260_825m
        );

        var result = FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts);

        result
            .Rejected.Should()
            .ContainSingle()
            .Which.FinancialConceptId.Should()
            .Be(LongTermDebtId);
    }

    private static FinancialFact[] SheetOf(
        string accession,
        DocumentType form,
        DateOnly end,
        decimal debt,
        decimal liabilities = 6_137_000m,
        decimal assets = 25_940_000m,
        DateOnly? filed = null
    ) =>
        [
            Instant(LongTermDebtId, accession, form, end, debt, filed),
            Instant(LiabilitiesId, accession, form, end, liabilities, filed),
            Instant(AssetsId, accession, form, end, assets, filed),
        ];

    private static FinancialFact Instant(
        Guid conceptId,
        string accession,
        DocumentType form,
        DateOnly end,
        decimal value,
        DateOnly? filed
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = conceptId,
            Unit = "USD",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = end,
            PeriodEnd = end,
            Value = value,
            FiscalYear = end.Year,
            Form = form,
            FiledDate = filed ?? end.AddDays(60),
            AccessionNumber = accession,
        };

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
