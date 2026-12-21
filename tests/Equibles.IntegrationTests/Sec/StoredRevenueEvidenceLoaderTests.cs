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
