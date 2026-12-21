using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.Sec;

// The read correlates facts with their dimension set by key, which only real Postgres runs.
[Collection(ParadeDbCollection.Name)]
public class StoredRevenueEvidenceLoaderTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string ProductAxis = "srt:ProductOrServiceAxis";
    private const string QuarterAccession = "0000000001-25-000010";
    private const string AnnualAccession = "0000000001-25-000004";

    private static readonly DateOnly QuarterStart = new(2025, 1, 1);
    private static readonly DateOnly QuarterEnd = new(2025, 3, 31);
    private static readonly DateOnly YearStart = new(2024, 1, 1);
    private static readonly DateOnly YearEnd = new(2024, 12, 31);

    [Fact]
    public async Task Load_StoredFacts_ReturnsExactSpansIdsUnitsAndPrecision()
    {
        var (issuer, facts) = await Seed(decimals: -6);

        var evidence = await Loader().Load(issuer.Id);

        evidence.Direct.Should().HaveCount(4);
        evidence.Parents.Should().HaveCount(2);
        var hardware = facts.Single(f => f.Value == 600_000_000m);
        var direct = evidence.Direct.Single(d => d.Fact.InputId == hardware.Id.ToString());
        direct.DimensionIndex.Should().Be(0);
        direct
            .Fact.Should()
            .BeEquivalentTo(
                new RevenueFactEvidence(
                    InputId: hardware.Id.ToString(),
                    IssuerId: issuer.Id.ToString(),
                    Concept: "us-gaap:Revenues",
                    Measure: RevenueBreakdownMeasure.Revenue,
                    Dimensions: null,
                    Unit: "USD",
                    Value: 600_000_000m,
                    PeriodEnd: QuarterEnd,
                    FiledDate: new DateOnly(2025, 5, 1),
                    AccessionNumber: QuarterAccession,
                    DocumentId: hardware.DocumentId.ToString(),
                    PeriodStart: QuarterStart,
                    FiscalYear: 2025,
                    FiscalPeriod: SecFiscalPeriod.Q1,
                    Decimals: -6
                ),
                options => options.Excluding(f => f.Dimensions)
            );
        direct.Fact.Dimensions.Should().ContainSingle();
        direct.Fact.Dimensions![0].Axis.Should().Be(ProductAxis);
        direct.Fact.Dimensions[0].Member.Should().Be("acme:HardwareMember");

        // Both a quarterly and an annual span come back, each exactly as stored.
        evidence
            .Direct.Select(d => (d.Fact.PeriodStart, d.Fact.PeriodEnd))
            .Distinct()
            .Should()
            .BeEquivalentTo(new[] { (QuarterStart, QuarterEnd), (YearStart, YearEnd) });
        evidence
            .Parents.Should()
            .OnlyContain(p =>
                p.Scope == RevenueParentScope.Consolidated
                && p.Fact.Dimensions!.Count == 0
                && p.Fact.Decimals == -6
            );
    }

    [Fact]
    public async Task Resolve_FactsWithPrecision_ProveOnePartitionPerSpan()
    {
        var (issuer, _) = await Seed(decimals: -6);

        var resolution = await Loader().Resolve(issuer.Id);

        resolution.DirectDiagnostics.Should().BeEmpty();
        resolution.ParentDiagnostics.Should().BeEmpty();
        resolution
            .Schemes.Select(s =>
                (s.Axis, s.Members[0].Fact.PeriodStart, s.Members.Sum(m => m.Fact.Value))
            )
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (ProductAxis, (DateOnly?)QuarterStart, 1_000_000_000m),
                    (ProductAxis, (DateOnly?)YearStart, 3_800_000_000m),
                }
            );
    }

    [Fact]
    public async Task Resolve_FactsWithoutPrecision_StayUnresolvedForMissingPrecision()
    {
        var (issuer, _) = await Seed(decimals: null);

        var evidence = await Loader().Load(issuer.Id);
        var resolution = await Loader().Resolve(issuer.Id);

        evidence.Direct.Should().OnlyContain(d => d.Fact.Decimals == null);
        resolution.Schemes.Should().BeEmpty();
        resolution.DirectDiagnostics.Should().HaveCount(4);
        resolution
            .DirectDiagnostics.Should()
            .OnlyContain(d => d.Reason == RevenueResolutionReason.MissingPrecision);
    }

    [Fact]
    public async Task Load_TwoAxisFacts_ReachTheResolverAsCrossCutsAndDeriveMembers()
    {
        const string segmentAxis = "us-gaap:StatementBusinessSegmentsAxis";
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ACME");
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(issuer, concept, annual);
        await DbContext.SaveChangesAsync();
        FinancialFact Leg(string product, string segment, decimal value)
        {
            var leg = Fact(annual, concept, YearStart, YearEnd, value, -6);
            leg.DimensionsKey = FinancialDimensionSeed.Key(
                DbContext,
                (ProductAxis, $"acme:{product}Member"),
                (segmentAxis, $"acme:{segment}Member")
            );
            return leg;
        }
        DbContext.AddRange(
            Fact(annual, concept, YearStart, YearEnd, 1_000_000_000m, -6),
            Leg("Hardware", "Consumer", 300_000_000m),
            Leg("Hardware", "Enterprise", 200_000_000m),
            Leg("Services", "Enterprise", 500_000_000m)
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var evidence = await Loader().Load(issuer.Id);
        var resolution = RevenueBreakdownResolver.ResolveWithDerivations(
            ProductAxis,
            evidence.Direct,
            evidence.CrossCuts,
            evidence.Parents
        );

        evidence.Direct.Should().BeEmpty();
        evidence.CrossCuts.Should().HaveCount(3);
        var scheme = resolution.Schemes.Should().ContainSingle().Subject;
        scheme.PartnerAxis.Should().Be(segmentAxis);
        scheme
            .Members.Select(m => (m.Member, m.Value, Legs: m.CrossCuts.Count))
            .Should()
            .Equal(
                ("acme:HardwareMember", 500_000_000m, 2),
                ("acme:ServicesMember", 500_000_000m, 1)
            );
        resolution.CrossCutDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveOperatingIncome_SignedMembersWithPrecision_ResolveAndReportTheDifference()
    {
        var (issuer, _) = await SeedOperatingIncome(decimals: -6);

        var resolution = await Loader().ResolveOperatingIncome(issuer.Id);

        var group = resolution.Groups.Should().ContainSingle().Subject;
        group.Axis.Should().Be(SegmentAxis);
        group
            .Schemes.Should()
            .ContainSingle()
            .Which.Select(m => (m.Fact.Dimensions![m.DimensionIndex].Member, m.Fact.Value))
            .Should()
            .Equal(("acme:AlphaMember", 260_000_000m), ("acme:BetaMember", -60_000_000m));
        group.SubtotalEvidence.Should().ContainSingle().Which.Fact.Value.Should().Be(200_000_000m);
        group
            .ConsolidatedEvidence.Should()
            .ContainSingle()
            .Which.Fact.Value.Should()
            .Be(150_000_000m);
        group.UnallocatedAmount.Should().Be(-50_000_000m);
        group.ComparisonDiagnostic.Should().BeNull();
        resolution.DirectDiagnostics.Should().BeEmpty();
        resolution.ParentDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveOperatingIncome_FactsWithoutPrecision_StayUnresolvedForMissingPrecision()
    {
        var (issuer, _) = await SeedOperatingIncome(decimals: null);

        var resolution = await Loader().ResolveOperatingIncome(issuer.Id);

        resolution.Groups.Should().BeEmpty();
        resolution.DirectDiagnostics.Should().HaveCount(2);
        resolution
            .DirectDiagnostics.Should()
            .OnlyContain(d => d.Reason == RevenueResolutionReason.MissingPrecision);
    }

    [Fact]
    public async Task LoadOperatingIncome_CorporateAndEliminationLines_ReturnSignedAndOutsideEveryGroup()
    {
        var (issuer, facts) = await SeedOperatingIncome(decimals: -6);
        var corporate = facts.Single(f => f.Value == -70_000_000m);
        var elimination = facts.Single(f => f.Value == 20_000_000m);

        var evidence = await Loader().Load(issuer.Id, RevenueBreakdownMeasure.OperatingIncome);
        var resolution = await Loader().ResolveOperatingIncome(issuer.Id);

        evidence
            .ReconcilingLines.Select(l =>
                (
                    l.Axis,
                    l.Member,
                    l.Fact.Value,
                    l.Fact.InputId,
                    l.Fact.DocumentId,
                    l.Fact.AccessionNumber,
                    l.Fact.Unit,
                    l.Fact.PeriodStart,
                    l.Fact.PeriodEnd,
                    l.Fact.Measure
                )
            )
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        ConsolidationAxis,
                        "us-gaap:CorporateNonSegmentMember",
                        -70_000_000m,
                        corporate.Id.ToString(),
                        corporate.DocumentId.ToString(),
                        AnnualAccession,
                        "USD",
                        (DateOnly?)YearStart,
                        YearEnd,
                        RevenueBreakdownMeasure.OperatingIncome
                    ),
                    (
                        ConsolidationAxis,
                        "us-gaap:IntersegmentEliminationMember",
                        20_000_000m,
                        elimination.Id.ToString(),
                        elimination.DocumentId.ToString(),
                        AnnualAccession,
                        "USD",
                        (DateOnly?)YearStart,
                        YearEnd,
                        RevenueBreakdownMeasure.OperatingIncome
                    ),
                }
            );
        var reconcilingIds = new[] { corporate.Id.ToString(), elimination.Id.ToString() };
        evidence.Direct.Should().NotContain(d => reconcilingIds.Contains(d.Fact.InputId));
        evidence.Parents.Should().NotContain(p => reconcilingIds.Contains(p.Fact.InputId));
        resolution
            .Groups.SelectMany(g => g.Schemes.SelectMany(s => s))
            .Should()
            .NotContain(m => reconcilingIds.Contains(m.Fact.InputId));
    }

    [Fact]
    public async Task LoadOperatingIncome_CutsOfAWithheldTotal_NeverReachTheResolver()
    {
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ACME");
        var revenue = Concept("Revenues");
        var expenses = Concept("OperatingExpenses");
        var income = Concept("OperatingIncomeLoss");
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(issuer, revenue, expenses, income, annual);
        await DbContext.SaveChangesAsync();
        // The filing tagged its operating income with its own operating expense total.
        DbContext.AddRange(
            Fact(annual, revenue, YearStart, YearEnd, 1_000_000_000m, -6),
            Fact(annual, expenses, YearStart, YearEnd, 300_000_000m, -6),
            Fact(annual, income, YearStart, YearEnd, 300_000_000m, -6),
            Cut(annual, income, 300_000_000m, -6, Qualifier),
            Cut(annual, income, 200_000_000m, -6, Segment("Alpha"), Qualifier),
            Cut(annual, income, 100_000_000m, -6, Segment("Beta"), Qualifier)
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var evidence = await Loader().Load(issuer.Id, RevenueBreakdownMeasure.OperatingIncome);
        var resolution = await Loader().ResolveOperatingIncome(issuer.Id);

        evidence.Direct.Should().BeEmpty();
        evidence.Parents.Should().BeEmpty();
        resolution.Groups.Should().BeEmpty();
        resolution.DirectDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveSigned_StoredGrossProfitAndTotalAssets_ResolveAgainstTheirSubtotals()
    {
        var issuer = await SeedSigned(decimals: -6);

        var assetEvidence = await Loader().Load(issuer.Id, RevenueBreakdownMeasure.TotalAssets);
        var grossProfit = await Loader()
            .ResolveSigned(issuer.Id, RevenueBreakdownMeasure.GrossProfit);
        var assets = await Loader().ResolveSigned(issuer.Id, RevenueBreakdownMeasure.TotalAssets);

        // Total assets come from the instant facts alone, each passed on without a start.
        assetEvidence.Direct.Should().HaveCount(2);
        assetEvidence.Parents.Should().HaveCount(2);
        assetEvidence
            .Direct.Select(d => d.Fact)
            .Concat(assetEvidence.Parents.Select(p => p.Fact))
            .Should()
            .OnlyContain(f =>
                f.PeriodStart == null
                && f.PeriodEnd == YearEnd
                && f.Measure == RevenueBreakdownMeasure.TotalAssets
            );
        var gross = grossProfit.Groups.Should().ContainSingle().Which;
        gross
            .Schemes.Should()
            .ContainSingle()
            .Which.Select(m => m.Fact.Value)
            .Should()
            .Equal(260_000_000m, -60_000_000m);
        gross.UnallocatedAmount.Should().Be(-50_000_000m);
        var asset = assets.Groups.Should().ContainSingle().Which;
        asset
            .Schemes.Should()
            .ContainSingle()
            .Which.Select(m => m.Fact.Value)
            .Should()
            .Equal(700_000_000m, 300_000_000m);
        asset
            .SubtotalEvidence.Should()
            .ContainSingle()
            .Which.Fact.Value.Should()
            .Be(1_000_000_000m);
        asset.UnallocatedAmount.Should().Be(100_000_000m);
        grossProfit.DirectDiagnostics.Should().BeEmpty();
        grossProfit.ParentDiagnostics.Should().BeEmpty();
        assets.DirectDiagnostics.Should().BeEmpty();
        assets.ParentDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveSigned_StoredFactsWithoutPrecision_StayUnresolvedForMissingPrecision()
    {
        var issuer = await SeedSigned(decimals: null);

        foreach (
            var measure in new[]
            {
                RevenueBreakdownMeasure.GrossProfit,
                RevenueBreakdownMeasure.TotalAssets,
            }
        )
        {
            var resolution = await Loader().ResolveSigned(issuer.Id, measure);

            resolution.Groups.Should().BeEmpty();
            resolution.DirectDiagnostics.Should().HaveCount(2);
            resolution
                .DirectDiagnostics.Should()
                .OnlyContain(d => d.Reason == RevenueResolutionReason.MissingPrecision);
        }
    }

    private const string SegmentAxis = "us-gaap:StatementBusinessSegmentsAxis";
    private const string ConsolidationAxis = "srt:ConsolidationItemsAxis";
    private static readonly (string, string) Qualifier = (
        ConsolidationAxis,
        "us-gaap:OperatingSegmentsMember"
    );

    private static (string, string) Segment(string name) => (SegmentAxis, $"acme:{name}Member");

    private static FinancialConcept Concept(string tag) =>
        new() { Taxonomy = FactTaxonomy.UsGaap, Tag = tag };

    // Two signed segments (260 and -60) prove the reported segment subtotal of 200; the
    // consolidated 150 differs by the corporate (-70) and elimination (+20) lines.
    private async Task<(EquityIssuer Issuer, List<FinancialFact> Facts)> SeedOperatingIncome(
        int? decimals
    )
    {
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ACME");
        var income = Concept("OperatingIncomeLoss");
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(issuer, income, annual);
        await DbContext.SaveChangesAsync();

        var facts = new List<FinancialFact>
        {
            Fact(annual, income, YearStart, YearEnd, 150_000_000m, decimals),
            Cut(annual, income, 200_000_000m, decimals, Qualifier),
            Cut(annual, income, 260_000_000m, decimals, Segment("Alpha"), Qualifier),
            Cut(annual, income, -60_000_000m, decimals, Segment("Beta"), Qualifier),
            Cut(
                annual,
                income,
                -70_000_000m,
                decimals,
                (ConsolidationAxis, "us-gaap:CorporateNonSegmentMember")
            ),
            Cut(
                annual,
                income,
                20_000_000m,
                decimals,
                (ConsolidationAxis, "us-gaap:IntersegmentEliminationMember")
            ),
        };
        DbContext.AddRange(facts);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return (issuer, facts);
    }

    // Gross profit for the year: signed segments 260 and -60 prove the subtotal of 200 against a
    // consolidated 150. Total assets at year end: segments 700 and 300 prove the subtotal of
    // 1,000 against a consolidated 1,100.
    private async Task<EquityIssuer> SeedSigned(int? decimals)
    {
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ACME");
        var gross = Concept("GrossProfit");
        var assets = Concept("Assets");
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(issuer, gross, assets, annual);
        await DbContext.SaveChangesAsync();

        DbContext.AddRange(
            Fact(annual, gross, YearStart, YearEnd, 150_000_000m, decimals),
            Cut(annual, gross, 200_000_000m, decimals, Qualifier),
            Cut(annual, gross, 260_000_000m, decimals, Segment("Alpha"), Qualifier),
            Cut(annual, gross, -60_000_000m, decimals, Segment("Beta"), Qualifier),
            AtYearEnd(Fact(annual, assets, YearStart, YearEnd, 1_100_000_000m, decimals)),
            AtYearEnd(Cut(annual, assets, 1_000_000_000m, decimals, Qualifier)),
            AtYearEnd(Cut(annual, assets, 700_000_000m, decimals, Segment("Alpha"), Qualifier)),
            AtYearEnd(Cut(annual, assets, 300_000_000m, decimals, Segment("Beta"), Qualifier))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return issuer;
    }

    private static FinancialFact AtYearEnd(FinancialFact fact)
    {
        // Storage keeps an instant's start equal to its end.
        fact.PeriodType = FactPeriodType.Instant;
        fact.PeriodStart = fact.PeriodEnd;
        return fact;
    }

    private FinancialFact Cut(
        Document filing,
        FinancialConcept concept,
        decimal value,
        int? decimals,
        params (string Axis, string Member)[] dimensions
    )
    {
        var fact = Fact(filing, concept, YearStart, YearEnd, value, decimals);
        fact.DimensionsKey = FinancialDimensionSeed.Key(DbContext, dimensions);
        return fact;
    }

    private StoredRevenueEvidenceLoader Loader() =>
        new(new FinancialFactRepository(DbContext), new FinancialConceptRepository(DbContext));

    private async Task<(EquityIssuer Issuer, List<FinancialFact> Facts)> Seed(int? decimals)
    {
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "ACME");
        var concept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        var quarter = Filing(issuer, DocumentType.TenQ, QuarterAccession, new(2025, 5, 1));
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(issuer, concept, quarter, annual);
        await DbContext.SaveChangesAsync();

        var facts = new List<FinancialFact>
        {
            Fact(quarter, concept, QuarterStart, QuarterEnd, 1_000_000_000m, decimals),
            Fact(quarter, concept, QuarterStart, QuarterEnd, 600_000_000m, decimals, "Hardware"),
            Fact(quarter, concept, QuarterStart, QuarterEnd, 400_000_000m, decimals, "Services"),
            Fact(annual, concept, YearStart, YearEnd, 3_800_000_000m, decimals),
            Fact(annual, concept, YearStart, YearEnd, 2_500_000_000m, decimals, "Hardware"),
            Fact(annual, concept, YearStart, YearEnd, 1_300_000_000m, decimals, "Services"),
        };
        DbContext.AddRange(facts);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return (issuer, facts);
    }

    private static Document Filing(
        EquityIssuer issuer,
        DocumentType form,
        string accession,
        DateOnly filed
    )
    {
        var filing = FactDocumentSeed.Filing(issuer, form, "filing");
        filing.AccessionNumber = accession;
        filing.ReportingDate = filed;
        filing.ReportingForDate = filed;
        return filing;
    }

    private FinancialFact Fact(
        Document filing,
        FinancialConcept concept,
        DateOnly start,
        DateOnly end,
        decimal value,
        int? decimals,
        string member = null
    ) =>
        new()
        {
            EquityIssuerId = filing.EquityIssuerId,
            FinancialConceptId = concept.Id,
            DocumentId = filing.Id,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
            Decimals = decimals,
            FiscalYear = end.Year,
            FiscalPeriod =
                filing.DocumentType == DocumentType.TenQ
                    ? SecFiscalPeriod.Q1
                    : SecFiscalPeriod.FullYear,
            Form = filing.DocumentType,
            FiledDate = filing.ReportingDate,
            AccessionNumber = filing.AccessionNumber,
            DimensionsKey = member is null
                ? ""
                : FinancialDimensionSeed.Key(DbContext, (ProductAxis, $"acme:{member}Member")),
            Source = FinancialFactSource.FilingXbrl,
        };
}
