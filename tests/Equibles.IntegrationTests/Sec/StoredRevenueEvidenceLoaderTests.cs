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

    // Snap-on's FY2025 10-K tags its one capital expenditures line, its segments and their subtotal as payments for
    // capital improvements, so the alias's own tags answered nothing for any of them.
    [Fact]
    public async Task ResolveSigned_SegmentsOfPresentedCapitalImprovements_ReconcileUnderTheirOwnTag()
    {
        var (issuer, filing) = await SeedImprovements();
        await Save();
        var stored = DbContext.Set<FinancialFact>().ToDictionary(f => f.Id.ToString());

        var evidence = await Loader().Load(issuer.Id, Capex);
        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        var group = resolution.Groups.Should().ContainSingle().Subject;
        group
            .Schemes.Should()
            .ContainSingle()
            .Which.Select(m => m.Fact.Value)
            .Should()
            .BeEquivalentTo([20_800_000m, 20_800_000m, 30_900_000m, 1_000_000m]);
        group.SubtotalEvidence.Should().ContainSingle().Which.Fact.Value.Should().Be(73_500_000m);
        group
            .ConsolidatedEvidence.Should()
            .ContainSingle()
            .Which.Fact.Value.Should()
            .Be(76_000_000m);
        group.UnallocatedAmount.Should().Be(2_500_000m);
        evidence.ReconcilingLines.Should().ContainSingle().Which.Fact.Value.Should().Be(2_500_000m);
        resolution.DirectDiagnostics.Should().BeEmpty();
        resolution.ParentDiagnostics.Should().BeEmpty();

        var all = AllFacts(evidence);
        all.Should().HaveCount(stored.Count).And.OnlyHaveUniqueItems(f => f.InputId);
        foreach (var fact in all)
        {
            var source = stored[fact.InputId];
            fact.Concept.Should().Be("us-gaap:" + Improvements);
            (fact.Value, fact.Decimals, fact.Unit, fact.PeriodStart, fact.PeriodEnd)
                .Should()
                .Be((source.Value, -5, "USD", SnapOnStart, SnapOnEnd));
            fact.AccessionNumber.Should().Be(filing.AccessionNumber);
            fact.DocumentId.Should().Be(filing.Id.ToString());
        }
    }

    // Where the statements would not read the tag as capital expenditures, or the filing cuts the alias's own lines, the
    // evidence holds no figure of the tag.
    [Theory]
    [InlineData("another payment for property beside it")]
    [InlineData("no statement")]
    [InlineData("figure the statement does not show")]
    [InlineData("alias total in the same filing")]
    [InlineData("alias total in another filing")]
    [InlineData("alias quarter ending with the half-year")]
    [InlineData("alias segments of the same period")]
    [InlineData("alias segments of the same period in euros")]
    [InlineData("alias segments of the same period on the IFRS axes")]
    [InlineData("no segment cut of the tag")]
    public async Task Load_CapitalImprovementsThatProveNothing_StayOut(string because)
    {
        var (issuer, filing) = await SeedImprovements(
            statement: because switch
            {
                "another payment for property beside it" => "metc-10k-2025-cashflow",
                "no statement" => null,
                _ => "sna-10k-2025-cashflow",
            },
            // Ramaco's own figure for its year, so only the line beside it refuses the tag.
            consolidated: because switch
            {
                "another payment for property beside it" => 62_781_000m,
                "figure the statement does not show" => 73_500_000m,
                _ => 76_000_000m,
            },
            end: because == "another payment for property beside it" ? new(2025, 12, 31) : null,
            segments: because != "no segment cut of the tag"
        );
        var purchases = Concept("PaymentsToAcquirePropertyPlantAndEquipment");
        var other = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2026, 3, 1));
        DbContext.AddRange(purchases, other);
        await DbContext.SaveChangesAsync();
        FinancialFact[] alias = because switch
        {
            "alias total in the same filing" =>
            [
                Fact(filing, purchases, SnapOnStart, SnapOnEnd, 76_000_000m, -5),
            ],
            "alias total in another filing" =>
            [
                Fact(other, purchases, SnapOnStart, SnapOnEnd, 80_000_000m, -5),
            ],
            "alias quarter ending with the half-year" =>
            [
                Fact(filing, purchases, new(2025, 10, 1), SnapOnEnd, 20_000_000m, -5),
            ],
            "alias segments of the same period" =>
            [
                ImprovementCut(filing, purchases, 40_000_000m, Segment("Alpha"), Qualifier),
            ],
            "alias segments of the same period in euros" =>
            [
                InEuros(
                    ImprovementCut(filing, purchases, 40_000_000m, Segment("Alpha"), Qualifier)
                ),
            ],
            "alias segments of the same period on the IFRS axes" =>
            [
                ImprovementCut(filing, purchases, 40_000_000m, IfrsSegment, IfrsQualifier),
            ],
            _ => [],
        };
        DbContext.AddRange(alias);
        await Save();

        var evidence = await Loader().Load(issuer.Id, Capex);

        AllFacts(evidence)
            .Select(f => f.InputId)
            .Should()
            .BeEquivalentTo(alias.Select(f => f.Id.ToString()));
    }

    // The statement shows 76.0M for twelve months in dollars. A figure of that amount on another span, currency,
    // period type or filing is not the one it shows, alone or beside it.
    [Theory]
    [InlineData("three months", true)]
    [InlineData("three months", false)]
    [InlineData("nine months", true)]
    [InlineData("a year in euros", true)]
    [InlineData("a year in euros", false)]
    [InlineData("an instant", true)]
    [InlineData("a filing without a statement", true)]
    public async Task ResolveSigned_TheShownAmountOnAnotherBasis_StaysOut(
        string basis,
        bool besideTheYear
    )
    {
        var (issuer, filing) = await SeedImprovements();
        var improvements = DbContext.Set<FinancialConcept>().Local.Single();
        var year = DbContext.ChangeTracker.Entries<FinancialFact>().Select(e => e.Entity).ToList();
        var other = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2026, 3, 1));
        DbContext.Add(other);
        await DbContext.SaveChangesAsync();
        foreach (var source in year)
        {
            var copy = source.Restamped(source.FiscalYear, source.FiscalPeriod);
            copy.FinancialConceptId = improvements.Id;
            switch (basis)
            {
                case "three months":
                    copy.PeriodStart = new(2025, 9, 28);
                    break;
                case "nine months":
                    copy.PeriodStart = new(2025, 3, 30);
                    break;
                case "a year in euros":
                    copy.Unit = "EUR";
                    break;
                case "an instant":
                    copy.PeriodType = FactPeriodType.Instant;
                    copy.PeriodStart = copy.PeriodEnd;
                    break;
                default:
                    copy.AccessionNumber = other.AccessionNumber;
                    copy.DocumentId = other.Id;
                    copy.FiledDate = other.ReportingDate;
                    break;
            }
            DbContext.Add(copy);
        }
        if (!besideTheYear)
            DbContext.RemoveRange(year);
        await Save();

        var evidence = await Loader().Load(issuer.Id, Capex);
        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        AllFacts(evidence)
            .Select(f => f.InputId)
            .Should()
            .BeEquivalentTo(besideTheYear ? year.Select(f => f.Id.ToString()) : []);
        resolution.Groups.Should().HaveCount(besideTheYear ? 1 : 0);
    }

    // One column cannot name two spans: 53 weeks and a calendar year ending the same day both fit "12 Months Ended".
    [Fact]
    public async Task Load_TwoSpansThatFitTheStatementsColumn_StayOut()
    {
        var (issuer, filing) = await SeedImprovements();
        var improvements = DbContext.Set<FinancialConcept>().Local.Single();
        var other = Fact(filing, improvements, new(2025, 1, 4), SnapOnEnd, 76_000_000m, -5);
        DbContext.Add(other);
        await Save();

        var evidence = await Loader().Load(issuer.Id, Capex);

        AllFacts(evidence).Should().BeEmpty();
    }

    // The same filing stored under another company, whose own statement was not captured.
    [Fact]
    public async Task Load_AnotherIssuersCopyOfTheFiling_StaysOut()
    {
        var (issuer, _) = await SeedImprovements();
        var other = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "SUBS");
        DbContext.Add(other);
        await DbContext.SaveChangesAsync();
        foreach (var fact in DbContext.Set<FinancialFact>().Local.ToList())
        {
            var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
            copy.EquityIssuerId = other.Id;
            copy.DocumentId = null;
            DbContext.Add(copy);
        }
        await Save();

        AllFacts(await Loader().Load(other.Id, Capex)).Should().BeEmpty();
        AllFacts(await Loader().Load(issuer.Id, Capex)).Should().NotBeEmpty();
    }

    // Alias facts in the filing that form no segment group of the period leave the tag's own group as it is.
    [Theory]
    [InlineData("corporate line of an older year")]
    [InlineData("corporate line of the same year")]
    [InlineData("segments without the qualifier")]
    [InlineData("acquisition")]
    [InlineData("segments of an older year")]
    [InlineData("operating segments on the segment axis")]
    [InlineData("US segment with the IFRS qualifier")]
    [InlineData("IFRS segment with the US qualifier")]
    [InlineData("segment with both qualifiers")]
    [InlineData("two segments")]
    [InlineData("US and IFRS segments")]
    [InlineData("corporate line of a segment")]
    public async Task ResolveSigned_AliasFactsThatFormNoGroupOfThePeriod_KeepTheImprovementsGroup(
        string beside
    )
    {
        var (issuer, filing) = await SeedImprovements();
        var purchases = Concept("PaymentsToAcquirePropertyPlantAndEquipment");
        DbContext.Add(purchases);
        await DbContext.SaveChangesAsync();
        (string, string) corporate = (ConsolidationAxis, "us-gaap:CorporateNonSegmentMember");
        FinancialFact Beside(params (string, string)[] dimensions) =>
            ImprovementCut(filing, purchases, 60_000_000m, dimensions);
        FinancialFact[] alias = beside switch
        {
            "corporate line of an older year" =>
            [
                Cut(filing, purchases, 4_300_000m, -5, corporate),
            ],
            "corporate line of the same year" =>
            [
                ImprovementCut(filing, purchases, 4_300_000m, corporate),
            ],
            "segments without the qualifier" =>
            [
                ImprovementCut(filing, purchases, 60_000_000m, Segment("Alpha")),
            ],
            "operating segments on the segment axis" =>
            [
                Beside((SegmentAxis, "us-gaap:OperatingSegmentsMember")),
            ],
            "US segment with the IFRS qualifier" => [Beside(Segment("Alpha"), IfrsQualifier)],
            "IFRS segment with the US qualifier" => [Beside(IfrsSegment, Qualifier)],
            "segment with both qualifiers" => [Beside(Segment("Alpha"), Qualifier, IfrsQualifier)],
            "two segments" => [Beside(Segment("Alpha"), Segment("Beta"), Qualifier)],
            "US and IFRS segments" => [Beside(Segment("Alpha"), IfrsSegment, Qualifier)],
            "corporate line of a segment" => [Beside(Segment("Alpha"), corporate, IfrsQualifier)],
            "acquisition" =>
            [
                ImprovementCut(
                    filing,
                    purchases,
                    60_000_000m,
                    ("us-gaap:BusinessAcquisitionAxis", "acme:AlphaMember")
                ),
            ],
            _ =>
            [
                Cut(filing, purchases, 100_000_000m, -5, Qualifier),
                Cut(filing, purchases, 60_000_000m, -5, Segment("Alpha"), Qualifier),
                Cut(filing, purchases, 40_000_000m, -5, Segment("Beta"), Qualifier),
            ],
        };
        DbContext.AddRange(alias);
        await Save();

        var evidence = await Loader().Load(issuer.Id, Capex);
        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        resolution
            .Groups.Single(g => g.SubtotalEvidence[0].Fact.PeriodEnd == SnapOnEnd)
            .UnallocatedAmount.Should()
            .Be(2_500_000m);
        // The alias's facts load as before; only a member on an axis the measure never reads stays out.
        var aliasIds = alias.Select(f => f.Id.ToString()).ToHashSet();
        AllFacts(evidence)
            .Count(f => aliasIds.Contains(f.InputId))
            .Should()
            .Be(beside == "acquisition" ? 0 : alias.Length);
        // An older group still has no total of its own span, on any tag.
        foreach (var older in resolution.Groups.Where(g => g.UnallocatedAmount == null))
        {
            var subtotal = older.SubtotalEvidence[0].Fact;
            older
                .ComparisonDiagnostic.Should()
                .Be(RevenueResolutionReason.MissingMatchingConsolidated);
            evidence
                .Parents.Should()
                .NotContain(p =>
                    p.Scope == RevenueParentScope.Consolidated
                    && p.Fact.PeriodEnd == subtotal.PeriodEnd
                );
        }
        resolution.Groups.Should().HaveCount(beside == "segments of an older year" ? 2 : 1);
    }

    // The tag's segments never move a year another filing states under the alias's own lines.
    [Fact]
    public async Task ResolveSigned_AliasSegmentsBesidePresentedImprovements_KeepTheirOwnGroup()
    {
        var (issuer, _) = await SeedImprovements();
        var purchases = Concept("PaymentsToAcquirePropertyPlantAndEquipment");
        var annual = Filing(issuer, DocumentType.TenK, AnnualAccession, new(2025, 2, 1));
        DbContext.AddRange(purchases, annual);
        await DbContext.SaveChangesAsync();
        DbContext.AddRange(
            Cut(annual, purchases, 100_000_000m, -5, Qualifier),
            Cut(annual, purchases, 60_000_000m, -5, Segment("Alpha"), Qualifier),
            Cut(annual, purchases, 40_000_000m, -5, Segment("Beta"), Qualifier)
        );
        await Save();

        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        resolution.Groups.Should().HaveCount(2);
        var alias = resolution.Groups.Single(g =>
            g.SubtotalEvidence[0].Fact.AccessionNumber == AnnualAccession
        );
        alias.ConsolidatedEvidence.Should().BeEmpty();
        alias.ComparisonDiagnostic.Should().Be(RevenueResolutionReason.MissingMatchingConsolidated);
    }

    [Fact]
    public async Task ResolveSigned_ImprovementSegmentsWithoutASubtotal_StayUnresolved()
    {
        var (issuer, _) = await SeedImprovements(subtotal: false);
        await Save();

        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        resolution.Groups.Should().BeEmpty();
        resolution
            .DirectDiagnostics.Should()
            .HaveCount(4)
            .And.OnlyContain(d => d.Reason == RevenueResolutionReason.MissingMatchingParent);
    }

    [Fact]
    public async Task ResolveSigned_ImprovementsWithoutPrecision_StayUnresolvedForMissingPrecision()
    {
        var (issuer, _) = await SeedImprovements(decimals: null);
        await Save();

        var resolution = await Loader().ResolveSigned(issuer.Id, Capex);

        resolution.Groups.Should().BeEmpty();
        resolution
            .DirectDiagnostics.Should()
            .HaveCount(4)
            .And.OnlyContain(d => d.Reason == RevenueResolutionReason.MissingPrecision);
    }

    // The statement's proof reads a payment's size; the evidence keeps the sign each fact was tagged with.
    [Fact]
    public async Task Load_ImprovementsTaggedBelowZero_KeepTheirSign()
    {
        var (issuer, _) = await SeedImprovements(consolidated: -76_000_000m);
        await Save();

        var evidence = await Loader().Load(issuer.Id, Capex);

        evidence
            .Parents.Single(p => p.Scope == RevenueParentScope.Consolidated)
            .Fact.Value.Should()
            .Be(-76_000_000m);
    }

    private static readonly (string, string) IfrsSegment = (
        "ifrs-full:SegmentsAxis",
        "acme:AlphaMember"
    );
    private static readonly (string, string) IfrsQualifier = (
        "ifrs-full:SegmentConsolidationItemsAxis",
        "ifrs-full:OperatingSegmentsMember"
    );

    private static FinancialFact InEuros(FinancialFact fact)
    {
        fact.Unit = "EUR";
        return fact;
    }

    private const RevenueBreakdownMeasure Capex = RevenueBreakdownMeasure.CapitalExpenditures;
    private const string Improvements = "PaymentsForCapitalImprovements";
    private static readonly DateOnly SnapOnStart = new(2024, 12, 29);
    private static readonly DateOnly SnapOnEnd = new(2026, 1, 3);

    private static RevenueFactEvidence[] AllFacts(StoredRevenueEvidence evidence) =>
        [
            .. evidence.Direct.Select(d => d.Fact),
            .. evidence.CrossCuts.Select(c => c.Fact),
            .. evidence.Parents.Select(p => p.Fact),
            .. evidence.ReconcilingLines.Select(l => l.Fact),
        ];

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task<(EquityIssuer Issuer, Document Filing)> SeedImprovements(
        string statement = "sna-10k-2025-cashflow",
        decimal consolidated = 76_000_000m,
        DateOnly? end = null,
        bool segments = true,
        bool subtotal = true,
        int? decimals = -5
    )
    {
        var periodEnd = end ?? SnapOnEnd;
        var issuer = EquityIssuerSeed.Create(Id: Guid.NewGuid(), Ticker: "SNA");
        var improvements = Concept(Improvements);
        var filing = Filing(issuer, DocumentType.TenK, "0000091440-26-000045", new(2026, 2, 12));
        DbContext.AddRange(issuer, improvements, filing);
        await DbContext.SaveChangesAsync();
        FinancialFact At(decimal value, params (string, string)[] dimensions)
        {
            var fact = ImprovementCut(filing, improvements, value, dimensions);
            fact.PeriodEnd = periodEnd;
            fact.Decimals = decimals;
            return fact;
        }
        DbContext.Add(At(consolidated));
        if (subtotal)
            DbContext.Add(At(73_500_000m, Qualifier));
        if (segments)
            DbContext.AddRange(
                At(20_800_000m, Segment("CommercialAndIndustrialGroup"), Qualifier),
                At(30_900_000m, Segment("ToolsGroup"), Qualifier),
                At(20_800_000m, Segment("RepairSystemsAndInformationGroup"), Qualifier),
                At(1_000_000m, Segment("FinancialServices"), Qualifier)
            );
        DbContext.Add(At(2_500_000m, (ConsolidationAxis, "us-gaap:CorporateNonSegmentMember")));
        if (statement != null)
            DbContext.Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    DocumentId = filing.Id,
                    AccessionNumber = filing.AccessionNumber,
                    Kind = ReportedStatementKind.CashFlow,
                    RoleUri = "http://example.com/role/CashFlow",
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = periodEnd,
                    Form = DocumentType.TenK,
                    FiledDate = filing.ReportingDate,
                    Scale = 1,
                    Payload = File.ReadAllText(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "TestAssets",
                            "ReportedStatements",
                            "Presented",
                            statement + ".json"
                        )
                    ),
                }
            );
        return (issuer, filing);
    }

    private FinancialFact ImprovementCut(
        Document filing,
        FinancialConcept concept,
        decimal value,
        params (string Axis, string Member)[] dimensions
    )
    {
        var fact = Fact(filing, concept, SnapOnStart, SnapOnEnd, value, -5);
        fact.DimensionsKey = FinancialDimensionSeed.Key(DbContext, dimensions);
        return fact;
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
