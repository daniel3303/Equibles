using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownDoubleCountingTests
{
    private const string Segments = "us-gaap:StatementBusinessSegmentsAxis";
    private const string IfrsSegments = "ifrs-full:SegmentsAxis";
    private const string Geography = "srt:StatementGeographicalAxis";
    private const string Products = "srt:ProductOrServiceAxis";
    private static readonly Guid Filing = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateOnly Filed = new(2026, 12, 3);

    [Fact]
    public void BuildAxisSeries_CibcReportsBothNamesForBanking_KeepsOneBankingMember()
    {
        const string banking = "cm:CanadianPersonalAndBusinessBankingMember";
        const string previousName = "cm:CanadianPersonalAndSmallBusinessBankingMember";
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        foreach (
            var (year, personal, commercial, wealth, capital, other, total) in new[]
            {
                (2025, 12031, 4966, 5185, 6148, 803, 29133),
                (2026, 13226, 5435, 5933, 7360, 1001, 32955),
            }
        )
        {
            var end = new DateOnly(year, 10, 31);
            rows.AddRange([
                Row(IfrsSegments, banking, end, personal, "CAD"),
                Row(IfrsSegments, previousName, end, personal, "CAD"),
                Row(IfrsSegments, "cm:CommercialBankingMember", end, commercial, "CAD"),
                Row(IfrsSegments, "cm:WealthManagementMember", end, wealth, "CAD"),
                Row(IfrsSegments, "cm:CapitalMarketsMember", end, capital, "CAD"),
                Row(IfrsSegments, "cm:CorporateAndOtherMember", end, other, "CAD"),
            ]);
            totals.Add(Total(end, total, "CAD"));
        }

        AssertAmounts(Build(rows, IfrsSegments, totals), [29133m, 32955m], 5);
        Build(rows, IfrsSegments, totals).Members.Should().Contain(m => m.Member == banking);
    }

    [Fact]
    public void BuildAxisSeries_CanopyReportsAnIdenticalMemberUnderAnotherConcept_UsesNetRevenue()
    {
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        foreach (
            var (year, cannabis, storz, thisWorks, other, net, gross) in new[]
            {
                (2024, 191.683m, 79.464m, 21.256m, 4.743m, 297.146m, 343.934m),
                (2025, 186.726m, 82.269m, 0m, 0m, 268.995m, 313.969m),
                (2026, 213.944m, 70.659m, 0m, 0m, 284.603m, 346.827m),
            }
        )
        {
            var end = new DateOnly(year, 3, 31);
            rows.AddRange([
                Row(Segments, "cgc:CannabisMember", end, cannabis, "CAD"),
                Row(Segments, "cgc:CannabisNetRevenueMember", end, cannabis, "CAD", rank: 1),
                Row(Segments, "cgc:StorzAndBickelMember", end, storz, "CAD"),
                Row(Segments, "cgc:ThisWorksMember", end, thisWorks, "CAD"),
                Row(Segments, "us-gaap:AllOtherSegmentsMember", end, other, "CAD"),
            ]);
            totals.Add(Total(end, net, "CAD"));
            totals.Add(Total(end, gross, "CAD", rank: 1));
        }

        var series = Build(rows, Segments, totals);
        AssertAmounts(series, [297.146m, 268.995m, 284.603m], 4);
        series.Members.Should().Contain(m => m.Member == "cgc:CannabisMember");
    }

    [Fact]
    public void BuildAxisSeries_CanadianNaturalResourcesReportsNetTotalAndElimination_KeepsTheElimination()
    {
        var end = new DateOnly(2025, 12, 31);
        var rows = new List<DimensionalRevenueRow>
        {
            Row(
                IfrsSegments,
                "cnq:TotalSegmentsAfterIntersegmentEliminationsMember",
                end,
                38762,
                "CAD"
            ),
            Row(
                IfrsSegments,
                "cnq:NorthAmericaExplorationAndProductionSegmentMember",
                end,
                18952,
                "CAD",
                qualified: true
            ),
            Row(
                IfrsSegments,
                "cnq:OilSandsMiningAndUpgradingSegmentMember",
                end,
                17449,
                "CAD",
                qualified: true
            ),
            Row(
                IfrsSegments,
                "cnq:MidstreamAndRefiningSegmentMember",
                end,
                761,
                "CAD",
                qualified: true
            ),
            Row(
                IfrsSegments,
                "cnq:NorthSeaExplorationAndProductionSegmentMember",
                end,
                337,
                "CAD",
                qualified: true
            ),
            Row(
                IfrsSegments,
                "cnq:OffshoreAfricaExplorationAndProductionSegmentMember",
                end,
                187,
                "CAD",
                qualified: true
            ),
        };
        var adjustments = new List<DimensionalRevenueRow>
        {
            Row(
                "ifrs-full:SegmentConsolidationItemsAxis",
                "cnq:EliminationOfIntersegmentAmountsAndOtherMember",
                end,
                1076,
                "CAD"
            ),
        };
        var totals = new List<ConsolidatedRevenueRow> { Total(end, 38762, "CAD") };

        var series = Build(rows, IfrsSegments, totals, adjustments);

        AssertAmounts(series, [38762m], 6);
        series
            .Members.Should()
            .Contain(m =>
                m.Member == "cnq:EliminationOfIntersegmentAmountsAndOtherMember"
                && m.Values[0] == 1076m
            );
        AssertAmounts(Build(rows, IfrsSegments, totals), [76448m], 6);
        AssertAmounts(
            Build(rows, IfrsSegments, [totals[0] with { DocumentId = Guid.Empty }], adjustments),
            [76448m],
            6
        );
        AssertAmounts(
            Build(rows, IfrsSegments, [totals[0] with { ConceptRank = 1 }], adjustments),
            [76448m],
            6
        );
        AssertAmounts(
            Build(rows, IfrsSegments, totals, [adjustments[0] with { Unit = "USD" }]),
            [76448m],
            6
        );
        AssertAmounts(
            Build(
                rows,
                IfrsSegments,
                totals,
                [
                    adjustments[0] with
                    {
                        Value = 1000m,
                    },
                    adjustments[0] with
                    {
                        Member = "ifrs-full:MaterialReconcilingItemsMember",
                        Value = 76m,
                    },
                ]
            ),
            [38762m],
            7
        );
        AssertAmounts(
            Build(
                rows,
                IfrsSegments,
                totals,
                [adjustments[0] with { PeriodStart = end.AddMonths(-3) }]
            ),
            [76448m],
            6
        );
    }

    [Fact]
    public void BuildAxisSeries_EnbridgeReportsBothEnergyServicesNames_KeepsOneWithSignedAdjustment()
    {
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        var adjustments = new List<DimensionalRevenueRow>();
        foreach (
            var (year, liquids, gas, distribution, renewables, energy, adjustment, total) in new[]
            {
                (2022, 12052, 5426, 6729, 582, 29175, -655, 53309),
                (2023, 12863, 5854, 5976, 477, 18989, -510, 43649),
            }
        )
        {
            var end = new DateOnly(year, 12, 31);
            foreach (
                var (member, value) in new[]
                {
                    ("enb:LiquidsPipelinesSegmentMember", liquids),
                    ("enb:GasTransmissionandMidstreamSegmentMember", gas),
                    ("enb:GasDistributionandStorageSegmentMember", distribution),
                    ("enb:RenewablePowerGenerationSegmentMember", renewables),
                    ("enb:EnergyServicesSegmentMember", energy),
                    ("enb:EnergyServicesConsolidateMember", energy),
                }
            )
            {
                rows.Add(Row(Segments, member, end, value, "CAD", qualified: true));
            }
            rows.Add(
                Row(
                    Segments,
                    "enb:EnergyServicesSegmentMember",
                    end,
                    0,
                    "CAD",
                    rank: 1,
                    qualified: true
                )
            );
            adjustments.Add(
                Row(
                    "srt:ConsolidationItemsAxis",
                    "enb:EliminationsAndReconcilingItemsMember",
                    end,
                    adjustment,
                    "CAD"
                )
            );
            totals.Add(Total(end, total, "CAD"));
        }

        var series = Build(rows, Segments, totals, adjustments);
        AssertAmounts(series, [53309m, 43649m], 6);
        series
            .Members.Single(m => m.Member == "enb:EnergyServicesSegmentMember")
            .Values.Should()
            .Equal(29175m, 18989m);
    }

    [Fact]
    public void BuildAxisSeries_OpenTextReportsBothRegionNamesAndATotal_KeepsTheNonOverlappingRegions()
    {
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        foreach (
            var (year, us, canada, other, emea, asia, americas, total) in new[]
            {
                (2025, 2646.797m, 221.627m, 70.285m, 1751.543m, 478.153m, 2938.709m, 5168.405m),
                (2026, 2617.334m, 207.276m, 71.433m, 1881.126m, 469.232m, 2896.043m, 5246.401m),
            }
        )
        {
            var end = new DateOnly(year, 6, 30);
            foreach (
                var (member, value) in new[]
                {
                    ("country:US", us),
                    ("country:CA", canada),
                    ("otex:AllOtherCountriesMember", other),
                    ("otex:RestofEMEAMember", emea),
                    ("us-gaap:EMEAMember", emea),
                    ("srt:AsiaPacificMember", asia),
                    ("otex:TotalAmericasMember", americas),
                    ("srt:AmericasMember", americas),
                }
            )
            {
                rows.Add(Row(Geography, member, end, value));
            }
            totals.Add(Total(end, total));
        }

        var series = Build(rows, Geography, totals);
        AssertAmounts(series, [5168.405m, 5246.401m], 5);
        series
            .Members.Single(m => m.Member == "us-gaap:EMEAMember")
            .Values.Should()
            .Equal(1751.543m, 1881.126m);
    }

    [Fact]
    public void BuildAxisSeries_OpenTextReportsTotalAsProductWithOverlappingBreakdowns_KeepsOneCompleteBreakdown()
    {
        var rows = new List<DimensionalRevenueRow>();
        foreach (
            var (member, fy25, fy26) in new[]
            {
                ("us-gaap:ProductMember", 5168.405m, 5246.401m),
                ("otex:CloudRevenuesAndCustomerSupportRevenuesMember", 4190.511m, 4246.003m),
                ("otex:CustomerSupportMember", 2334.037m, 2287.449m),
                ("otex:CloudServicesAndSubscriptionsMember", 1856.474m, 1958.554m),
                ("us-gaap:ServiceMember", 1856.474m, 1958.554m),
                ("us-gaap:LicenseMember", 625.614m, 678.465m),
                ("otex:ProfessionalServiceAndOtherMember", 352.280m, 321.933m),
                ("otex:AnalyticsProductMember", 235.251m, 199.183m),
                ("otex:ApplicationDeliveryManagementProductMember", 475.895m, 502.070m),
                ("otex:BusinessNetworkProductMember", 632.914m, 644.233m),
                ("otex:ContentProductMember", 2135.947m, 2240.193m),
                ("otex:CybersecurityEnterpriseProductMember", 692.269m, 689.733m),
                ("otex:CybersecuritySMBConsumerProductMember", 543.436m, 516.631m),
                ("otex:ITOperationsManagementProductMember", 452.693m, 454.358m),
                ("otex:AnalyticsCloudServicesAndSubscriptionsMember", 75.384m, 69.653m),
                (
                    "otex:ApplicationDeliveryManagementCloudServicesAndSubscriptionsMember",
                    106.016m,
                    118.482m
                ),
                ("otex:BusinessNetworkCloudServicesAndSubscriptionsMember", 595.005m, 611.610m),
                ("otex:ContentCloudServicesAndSubscriptionsMember", 481.396m, 578.203m),
                (
                    "otex:CybersecurityEnterpriseCloudServicesAndSubscriptionsMember",
                    83.767m,
                    75.460m
                ),
                (
                    "otex:CybersecuritySMBConsumerCloudServicesAndSubscriptionsMember",
                    494.266m,
                    467.773m
                ),
                (
                    "otex:ITOperationsManagementCloudServicesAndSubscriptionsMember",
                    20.640m,
                    37.373m
                ),
            }
        )
        {
            rows.Add(Row(Products, member, new DateOnly(2025, 6, 30), fy25));
            rows.Add(Row(Products, member, new DateOnly(2026, 6, 30), fy26));
        }

        var series = Build(
            rows,
            Products,
            [
                Total(new DateOnly(2025, 6, 30), 5168.405m),
                Total(new DateOnly(2026, 6, 30), 5246.401m),
            ]
        );

        AssertAmounts(series, [5168.405m, 5246.401m], 10);
        series.Members.Should().NotContain(m => m.Member == "us-gaap:ProductMember");
    }

    [Fact]
    public void BuildAxisSeries_EqualSegmentsReconcileWithStatedElimination_KeepsBothSegments()
    {
        var periods = new[] { new DateOnly(2024, 12, 31), new DateOnly(2025, 12, 31) };
        var rows = periods
            .SelectMany(end =>
                new[]
                {
                    Row(Segments, "x:ConsolidatedMember", end, 100),
                    Row(Segments, "x:MainMember", end, 90, qualified: true),
                    Row(Segments, "x:EastMember", end, 10, qualified: true),
                    Row(Segments, "x:WestMember", end, 10, qualified: true),
                }
            )
            .ToList();
        var adjustments = periods
            .Select(end =>
                Row(
                    RevenueBreakdownCore.ConsolidationItemsAxis,
                    "us-gaap:IntersegmentEliminationMember",
                    end,
                    -10
                )
            )
            .ToList();

        var series = Build(
            rows,
            Segments,
            periods.Select(end => Total(end, 100)).ToList(),
            adjustments
        );

        AssertAmounts(series, [100m, 100m], 4);
        series.Members.Single(m => m.Member == "x:MainMember").Values.Should().Equal(90m, 90m);
        series.Members.Single(m => m.Member == "x:EastMember").Values.Should().Equal(10m, 10m);
        series.Members.Single(m => m.Member == "x:WestMember").Values.Should().Equal(10m, 10m);
        series
            .Members.Single(m => m.Member == "us-gaap:IntersegmentEliminationMember")
            .Values.Should()
            .Equal(-10m, -10m);
    }

    [Fact]
    public void BuildAxisSeries_EqualOmissionsDisagreeInAnotherPeriod_KeepsBothMembers()
    {
        var periods = new[] { new DateOnly(2024, 12, 31), new DateOnly(2025, 12, 31) };
        var rows = periods
            .SelectMany(
                (end, index) =>
                    new[]
                    {
                        Row(Segments, "x:ConsolidatedMember", end, 100),
                        Row(Segments, "x:EastMember", end, 40),
                        Row(Segments, "x:WestMember", end, 40 + index),
                        Row(Segments, "x:OtherMember", end, 60),
                    }
            )
            .ToList();

        var series = Build(rows, Segments, periods.Select(end => Total(end, 100)).ToList());

        series.Members.Single(m => m.Member == "x:EastMember").Values.Should().Equal(40m, 40m);
        series.Members.Single(m => m.Member == "x:WestMember").Values.Should().Equal(40m, 41m);
        series.Members.Single(m => m.Member == "x:OtherMember").Values.Should().Equal(60m, 60m);
    }

    [Fact]
    public void BuildAxisSeries_AlreadyReconciledCountryPairOrSingleSegment_PreservesMembers()
    {
        var end = new DateOnly(2025, 12, 31);
        var rows = new List<DimensionalRevenueRow>
        {
            Row(Geography, "country:MX", end, 10),
            Row(Geography, "country:PL", end, 10),
            Row(Geography, "country:US", end, 80),
            Row(Segments, "cweb:ReportableSegmentMember", end, 100),
        };
        var prior = end.AddYears(-1);
        var totals = new List<ConsolidatedRevenueRow> { Total(prior, 100), Total(end, 100) };
        rows.AddRange(
            rows.Select(row =>
                    row with
                    {
                        PeriodStart = row.PeriodStart?.AddYears(-1),
                        PeriodEnd = prior,
                    }
                )
                .ToList()
        );

        AssertAmounts(Build(rows, Geography, totals), [100m, 100m], 3);
        AssertAmounts(Build(rows, Segments, totals), [100m, 100m], 1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void BuildAxisSeries_UnprovenAliasesOrDifferentFilings_KeepBothMembers(
        bool sameAmounts,
        bool differentSpan
    )
    {
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        for (var year = 2023; year <= 2025; year++)
        {
            var end = new DateOnly(year, 12, 31);
            var first = Row(Geography, "x:EastMember", end, 40);
            var second = Row(
                Geography,
                "x:WestMember",
                end,
                year == 2025 && !sameAmounts && !differentSpan ? 41 : 40
            );
            if (sameAmounts)
            {
                second = second with
                {
                    DocumentIds = [Guid.Parse("00000000-0000-0000-0000-000000000002")],
                };
            }
            if (differentSpan && year >= 2024)
            {
                second = second with { PeriodStart = end.AddMonths(-3) };
            }
            rows.AddRange([first, second, Row(Geography, "x:InternationalMember", end, 60)]);
            totals.Add(Total(end, 100));
        }

        var series = Build(rows, Geography, totals);
        var values = series.Members.Single(m => m.Member == "x:WestMember").Values;
        if (differentSpan)
        {
            values.Should().Equal(40m, null, null);
        }
        else
        {
            values.Should().Equal(40m, 40m, sameAmounts ? 40m : 41m);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildAxisSeries_ProductAliasWithAnotherProductCut_Reconciles(bool sharedCut)
    {
        var rows = new List<DimensionalRevenueRow>();
        var totals = new List<ConsolidatedRevenueRow>();
        if (sharedCut)
        {
            // DIRTT presents the same product sales by industry and by product, with service
            // and license revenue shared by those two presentations.
            AddProductLines(
                ("us-gaap:ProductMember", 169.660m, 164.058m),
                ("us-gaap:ServiceMember", 4.653m, 4.797m),
                ("drttf:LicenseFeesFromDistributionPartnersMember", 0.738m, 0.719m),
                ("us-gaap:LicenseMember", 0.738m, 0.719m),
                ("drttf:CommercialMember", 121.518m, 97.975m),
                ("drttf:EducationMember", 9.060m, 13.769m),
                ("us-gaap:GovernmentContractMember", 17.114m, 11.293m),
                ("us-gaap:HealthCareMember", 21.230m, 40.302m),
                ("drttf:ProductOneMember", 152.856m, 146.352m),
                ("drttf:TransportationMember", 16.066m, 16.987m)
            );
            AssertAmounts(Build(rows, Products, totals), [174.313m, 168.855m], 6);
        }
        else
        {
            // Bausch + Lomb's duplicate Other Revenue falls within the reading tolerance
            // after the old pivot removes the product subtotal.
            AddProductLines(
                ("us-gaap:ProductMember", 4774m, 5080m),
                ("blco:OtherRevenuesMember", 17m, 21m),
                ("us-gaap:ProductAndServiceOtherMember", 17m, 21m),
                ("blco:BrandedandOtherGenericProductsMember", 281m, 243m),
                ("blco:OvertheCounterProductsMember", 1724m, 1834m),
                ("blco:DeviceProductsMember", 1800m, 1922m),
                ("blco:PharmaceuticalProductsMember", 969m, 1081m)
            );
            AssertAmounts(Build(rows, Products, totals), [4791m, 5101m], 5);
        }

        void AddProductLines(params (string Member, decimal Fy24, decimal Fy25)[] lines)
        {
            var fy24 = new DateOnly(2024, 12, 31);
            var fy25 = new DateOnly(2025, 12, 31);
            foreach (var (member, prior, current) in lines)
            {
                rows.Add(Row(Products, member, fy24, prior));
                rows.Add(Row(Products, member, fy25, current));
            }
            totals.Add(Total(fy24, sharedCut ? 174.313m : 4791m));
            totals.Add(Total(fy25, sharedCut ? 168.855m : 5101m));
        }
    }

    [Fact]
    public void BuildAxisSeries_BauschHealthAliasesSomeProductsAcrossBases_KeepsCompleteQualifiedCut()
    {
        var fy24 = new DateOnly(2024, 12, 31);
        var fy25 = new DateOnly(2025, 12, 31);
        var rows = new List<DimensionalRevenueRow>();
        foreach (
            var (member, prior, current, qualified) in new[]
            {
                ("bhc:PharmaceuticalProductsMember", 4396m, 4747m, true),
                ("bhc:DeviceProductsMember", 2240m, 2439m, true),
                ("bhc:OvertheCounterProductsMember", 1903m, 2008m, true),
                ("bhc:BrandedandOtherGenericProductsMember", 979m, 962m, true),
                ("bhc:OtherRevenuesMember", 107m, 110m, true),
                ("us-gaap:ProductAndServiceOtherMember", 107m, 110m, false),
                ("us-gaap:ProductMember", 9518m, 10156m, false),
                ("bhc:PriceAppreciationCreditMember", 18m, 18m, false),
            }
        )
        {
            rows.Add(Row(Products, member, fy24, prior, qualified: qualified));
            rows.Add(Row(Products, member, fy25, current, qualified: qualified));
        }

        var series = Build(rows, Products, [Total(fy24, 9625m), Total(fy25, 10266m)]);

        AssertAmounts(series, [9625m, 10266m], 5);
        series.Members.Should().Contain(m => m.Member == "bhc:OtherRevenuesMember");
    }

    private static DimensionalRevenueRow Row(
        string axis,
        string member,
        DateOnly end,
        decimal value,
        string unit = "USD",
        int rank = 0,
        bool qualified = false
    ) =>
        new(axis, member, end, value, unit, Filed, end.AddDays(1).AddYears(-1), end.Year, rank)
        {
            IsOperatingSegmentsQualified = qualified,
            DocumentIds = [Filing],
        };

    private static ConsolidatedRevenueRow Total(
        DateOnly end,
        decimal value,
        string unit = "USD",
        int rank = 0
    ) => new(end.AddDays(1).AddYears(-1), end, unit, value, Filed, rank, DocumentId: Filing);

    private static AxisSeries Build(
        List<DimensionalRevenueRow> rows,
        string axis,
        List<ConsolidatedRevenueRow> totals,
        List<DimensionalRevenueRow> adjustments = null
    ) => RevenueBreakdownCore.BuildAxisSeries(rows, [axis], 10, null, new(totals, adjustments));

    private static void AssertAmounts(AxisSeries series, decimal[] totals, int members)
    {
        series.Members.Should().HaveCount(members);
        series
            .PeriodEnds.Select((_, i) => series.Members.Sum(m => m.Values[i] ?? 0m))
            .Should()
            .Equal(totals);
    }
}
