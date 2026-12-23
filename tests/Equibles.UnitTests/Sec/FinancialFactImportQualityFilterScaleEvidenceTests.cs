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

    // Two 10-Qs repeat the debt a thousand-fold beside totals it cannot fit, so neither votes against the 10-K that
    // states it right. Refusing them is the evaluator's.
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

    // A line its own totals make impossible only loses its vote: which of them is off is the evaluator's to say.
    [Fact]
    public void Apply_LineFarAboveItsOwnTotals_RefusesNothing()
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

        result.Rejected.Should().BeEmpty();
    }

    // Two filings state the debt a thousand-fold high beside one that is right. Once the evaluator has refused both,
    // neither votes; before it has, they outvote the right one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_MajorityTheEvaluatorRefused_OutvotesNobody(bool evaluated)
    {
        var end = new DateOnly(2026, 2, 28);
        var right = Instant(LongTermDebtId, "10k", DocumentType.TenK, end, 3_765_000m, null);
        FinancialFact[] wrong =
        [
            Instant(
                LongTermDebtId,
                "10q-1",
                DocumentType.TenQ,
                end,
                3_765_000_000m,
                end.AddDays(130)
            ),
            Instant(
                LongTermDebtId,
                "10q-2",
                DocumentType.TenQ,
                end,
                3_765_000_000m,
                end.AddDays(220)
            ),
        ];

        var result = FinancialFactImportQualityFilter.Apply(
            [right, .. wrong],
            BalanceSheetConcepts,
            evaluated ? wrong.Select(FactKey.Of).ToHashSet() : null
        );

        result.Rejected.Should().BeEquivalentTo(evaluated ? wrong : [right]);
        result.Outvoted.Keys.Should().BeEquivalentTo(evaluated ? [] : new[] { right });
    }

    // The ledger reads the vote back from this: the figure, both camps' sizes and the first filings of the majority.
    [Fact]
    public void Apply_OutvotedBalance_NamesTheFilingsThatOutvotedIt()
    {
        var end = new DateOnly(2026, 2, 28);
        var outvoted = Instant(LongTermDebtId, "10k", DocumentType.TenK, end, 3_765_000_000m, null);
        var majority = new[] { "10q-1", "10q-2", "10q-3" }
            .Select(
                (accession, index) =>
                    Instant(
                        LongTermDebtId,
                        accession,
                        DocumentType.TenQ,
                        end,
                        3_765_000m,
                        end.AddDays(130 + 90 * index)
                    )
            )
            .ToList();

        var result = FinancialFactImportQualityFilter.Apply(
            [outvoted, .. majority],
            BalanceSheetConcepts
        );

        var period = result.Outvoted[outvoted].Periods.Should().ContainSingle().Subject;
        period.Fact.Should().BeSameAs(outvoted);
        period.StatedBy.Should().Be(1);
        period.OutvotedBy.Should().Be(3);
        period.Witnesses.Select(fact => fact.AccessionNumber).Should().Equal("10q-1", "10q-2");
    }

    // A structured-notes issuer restates one date in over a thousand filings, each with other series of its own: the
    // vote counts distinct values, not pairs of filings.
    [Fact(Timeout = 20_000)]
    public async Task Apply_ThousandsOfFilingsRestatingOneDate_CountsTheVoteOnce()
    {
        var end = new DateOnly(2026, 2, 28);
        var facts = Enumerable
            .Range(0, 4_000)
            .Select(filing =>
                Instant(
                    AssetsId,
                    $"filing-{filing}",
                    DocumentType.EightK,
                    end,
                    filing == 7 ? 100_000m : 100_000_000m,
                    end.AddDays(1 + filing % 300)
                )
            )
            .ToList();

        var result = await Task.Run(() =>
            FinancialFactImportQualityFilter.Apply(facts, BalanceSheetConcepts)
        );

        result.Rejected.Should().ContainSingle().Which.Value.Should().Be(100_000m);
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
