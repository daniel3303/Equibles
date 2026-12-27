using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownColumnBasisTests
{
    private static readonly string[] Segments = RevenueBreakdownCore.SegmentAxes;

    [Fact]
    public void BuildAxisSeries_RecordedSameRankAlternatives_SelectsTheReconciledColumnInEveryOrder()
    {
        // GFL FY2019 and Emera FY2019, filings dated 2021-02-26 and 2021-03-31, amounts in millions.
        var gfl = Pairs(
            2019,
            new DateOnly(2021, 2, 26),
            "CAD",
            Segments[1],
            ("gfl:SolidWasteMember", 2461.3m, 2778.2m),
            ("gfl:LiquidWasteMember", 350.6m, 386.7m),
            ("gfl:InfrastructureAndSoilRemediationMember", 535m, 541m)
        );
        var ema = Emera2019();
        AssertBasis(gfl, Totals(Total(2019, "CAD", 3346.9m)), false, 3346.9m);
        AssertBasis(ema, Totals(Total(2019, "CAD", 6111m)), true, 6111m);

        foreach (var rows in Orders(gfl))
        {
            var totals = Totals(Total(2019, "CAD", 3346.9m));
            Json(RevenueBreakdownCore.ReconcileToTotal(rows, "CAD", null, totals))
                .Should()
                .Be(Json(RevenueBreakdownCore.ReconcileToTotal(gfl, "CAD", null, totals)));
            Json(RevenueBreakdownCore.SelectAxisRows(rows, Segments, null, totals).Rows)
                .Should()
                .Be(Json(RevenueBreakdownCore.SelectAxisRows(gfl, Segments, null, totals).Rows));
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public void BuildAxisSeries_NewerAxonAmountWinsBeforeBareFallbackOrConceptRank(int olderRank)
    {
        const string member = "axon:SoftwareAndSensorsSegmentMember";
        var newer = new DateOnly(2026, 2, 25);
        var rows = new List<DimensionalRevenueRow>
        {
            Row(
                2024,
                new DateOnly(2025, 5, 7),
                "USD",
                Segments[0],
                member,
                1_263_853_000m,
                false
            ) with
            {
                ConceptRank = olderRank,
            },
            Row(2024, newer, "USD", Segments[0], member, 861_234_000m, true) with
            {
                ConceptRank = 3,
            },
        };

        foreach (var order in Orders(rows))
        {
            var selected = RevenueBreakdownCore
                .SelectAxisRows(order, Segments, null)
                .Rows.Should()
                .ContainSingle()
                .Which;
            selected.Should().Be(rows[1]);
            Build(order, null).Members.Single().Values.Should().Equal(861_234_000m);
        }
    }

    [Fact]
    public void BuildAxisSeries_NewerGBasisCannotBeReplacedByABareVoteFromAnotherYear()
    {
        const string data = "g:DataTechAIMember";
        const string operations = "g:DigitalOperationsMember";
        var older = new DateOnly(2023, 3, 1);
        var newer = new DateOnly(2025, 3, 3);
        // An independent test period establishes a bare vote for the column ladder.
        var anchor = Pairs(
            2023,
            newer,
            "USD",
            Segments[0],
            (data, 1_959_889_000m, 2_049_442_000m),
            (operations, 2_411_283_000m, 2_800_000_000m)
        );
        List<DimensionalRevenueRow> rows =
        [
            .. anchor,
            Row(2022, older, "USD", Segments[0], data, 1_959_889_000m, false),
            Row(2022, older, "USD", Segments[0], operations, 2_411_283_000m, false),
            Row(2022, newer, "USD", Segments[0], data, 2_049_442_000m, true),
            Row(2022, newer, "USD", Segments[0], operations, 2_321_730_000m, true),
        ];
        var totals = Totals(Total(2023, "USD", 4_371_172_000m));
        foreach (var order in Orders(rows))
        {
            var series = Build(order, totals);
            series
                .Members.Single(member => member.Member == data)
                .Values.Should()
                .Equal(2_049_442_000m, 1_959_889_000m);
            series
                .Members.Single(member => member.Member == operations)
                .Values.Should()
                .Equal(2_321_730_000m, 2_411_283_000m);
            series
                .Members.Should()
                .OnlyContain(member =>
                    member.QualifiedByPeriod[0] == true && member.QualifiedByPeriod[1] == false
                );
        }
    }

    [Fact]
    public void BuildAxisSeries_AVOReconciliationCannotReviveAnOlderFiling()
    {
        var older = new DateOnly(2024, 12, 19);
        var newer = new DateOnly(2026, 12, 17);
        var start = new DateOnly(2023, 11, 1);
        var end = new DateOnly(2024, 10, 31);
        var earlierSource = new Guid("fd785aec-d458-45c1-8c37-6592bf1605b6");
        var laterSource = new Guid("278ae19e-a7f1-4082-8cf9-ee87cc511990");
        const string farming = "avo:InternationalFarmingMember";
        const string blueberry = "avo:BlueberryMember";
        const string marketing = "avo:MarketingAndDistributionMember";
        const string prepared = "avo:PreparedFoodsMember";
        var rows = new List<DimensionalRevenueRow>
        {
            Avo(older, farming, 6_400_000m, false),
            Avo(older, blueberry, 75_700_000m, false),
            Avo(older, marketing, 1_152_600_000m, false),
            Avo(newer, farming, 64_900_000m, true),
            Avo(newer, blueberry, 75_700_000m, true),
            Avo(newer, marketing, 1_152_600_000m, true),
            Avo(newer, prepared, 0m, true),
        };
        var totals = Totals(
            new ConsolidatedRevenueRow(start, end, "USD", 1_234_700_000m, older, 3)
        );

        foreach (var order in Orders(rows))
        {
            var series = Build(order, totals);
            series
                .Members.Single(member => member.Member == farming)
                .Values.Should()
                .Equal(64_900_000m);
            var sameAmount = series.Members.Single(member => member.Member == blueberry);
            sameAmount.Values.Should().Equal(75_700_000m);
            sameAmount.DocumentIdsByPeriod.Single().Should().Equal(laterSource);
            series.Members.Single(member => member.Member == prepared).Values.Should().Equal(0m);
            var selected = RevenueBreakdownCore.SelectAxisRows(order, Segments, null, totals).Rows;
            selected.Should().OnlyContain(row => row.FiledDate == newer);
        }

        DimensionalRevenueRow Avo(DateOnly filed, string member, decimal amount, bool qualified) =>
            Row(2024, filed, "USD", Segments[0], member, amount, qualified) with
            {
                PeriodStart = start,
                PeriodEnd = end,
                ConceptRank = 3,
                DocumentIds = [filed == newer ? laterSource : earlierSource],
            };
    }

    [Fact]
    public void BuildAxisSeries_OneDirectDecision_InheritsItAndCarriesUnamendedMembers()
    {
        var ema = Emera2019();
        var comparative = ema.Select(row =>
            row with
            {
                PeriodStart = Start(2020),
                PeriodEnd = End(2020),
                FiscalYear = 2020,
                FiledDate =
                    row.Member == "ema:FloridaElectricUtilityMember"
                        ? new DateOnly(2022, 2, 1)
                        : row.FiledDate,
            }
        );
        var series = Build([.. ema, .. comparative], Totals(Total(2019, "CAD", 6111m)));
        series.Members.Should().HaveCount(5);
        series
            .Members.SelectMany(member => member.QualifiedByPeriod)
            .Should()
            .OnlyContain(value => value == true);
        series.Members.Sum(member => member.Values[1]).Should().Be(6111m);
        var selected = RevenueBreakdownCore
            .SelectAxisRows(
                [.. ema, .. comparative],
                Segments,
                null,
                Totals(Total(2019, "CAD", 6111m))
            )
            .Rows;
        selected
            .Count(row => row.PeriodEnd == End(2020) && row.FiledDate == ema[0].FiledDate)
            .Should()
            .Be(4);
    }

    [Fact]
    public void BuildAxisSeries_DirectPeriodsDisagree_FallsBackToBareForTheThirdPeriod()
    {
        var ema = Emera2019();
        var history = ema.SelectMany(row =>
                new[]
                {
                    row with
                    {
                        PeriodStart = Start(2018),
                        PeriodEnd = End(2018),
                        FiscalYear = 2018,
                    },
                    row with
                    {
                        PeriodStart = Start(2020),
                        PeriodEnd = End(2020),
                        FiscalYear = 2020,
                    },
                    row,
                }
            )
            .ToList();
        var series = Build(history, Totals(Total(2018, "CAD", 6182m), Total(2019, "CAD", 6111m)));
        series
            .Members.Select(member => member.QualifiedByPeriod)
            .Should()
            .OnlyContain(bases => bases[0] == false && bases[1] == true && bases[2] == false);
    }

    [Fact]
    public void BuildAxisSeries_BothSumsReconcile_UsesTheBareFallback()
    {
        // Astronics FY2017, as filed 2020-03-02. Both versions are within tolerance.
        var rows = Pairs(
            2017,
            new DateOnly(2020, 3, 2),
            "USD",
            Segments[0],
            ("atro:AerospaceSegmentMember", 534.603m, 534.724m),
            ("atro:TestSystemsSegmentMember", 89.861m, 89.861m)
        );
        AssertBasis(rows, Totals(Total(2017, "USD", 624.464m)), false, 624.464m);
    }

    [Fact]
    public void BuildAxisSeries_CrossRankCell_OnlyExactPreferredReconciliationOverridesTheRank()
    {
        // BorgWarner FY2023 as filed 2024-02-08, where the qualified tag is Revenues and the bare tag is contract revenue.
        var rows = Pairs(
            2023,
            new DateOnly(2024, 2, 8),
            "USD",
            Segments[0],
            ("bwa:AirManagementMember", 7750m, 7833m),
            ("bwa:DrivetrainBatterySystemsMember", 4346m, 4348m),
            ("bwa:EPropulsionMember", 2102m, 2166m)
        );
        rows = rows.Select(row =>
                row with
                {
                    ConceptRank = row.IsOperatingSegmentsQualified == true ? 0 : 3,
                }
            )
            .ToList();
        var exact = Total(2023, "USD", 14198m);
        AssertBasis(rows, Totals(exact), false, 14198m);
        AssertBasis(
            rows,
            Totals(exact with { PeriodStart = Start(2023).AddDays(1) }),
            true,
            14347m
        );
        AssertBasis(
            rows,
            Totals(exact with { Value = 15000m }, exact with { ConceptRank = 3 }),
            true,
            14347m
        );
    }

    [Fact]
    public void BuildAxisSeries_MemberReportedOnOnlyOneBasis_KeepsItInBothCandidates()
    {
        // Sony's full-year 2021 report has a bare-only corporate line on the segment axis.
        var filed = new DateOnly(2021, 6, 22);
        var start = new DateOnly(2020, 4, 1);
        var end = new DateOnly(2021, 3, 31);
        var rows = Pairs(
            2021,
            filed,
            "JPY",
            Segments[0],
            ("sony:ElectronicsProductsAndSolutionsMember", 1902887m, 1920730m),
            ("sony:FinancialServicesSegmentMember", 1661520m, 1668921m),
            ("sony:GameAndNetworkServicesMember", 2604713m, 2656278m),
            ("sony:ImagingAndSensingSolutionsMember", 937859m, 1012497m),
            ("sony:MusicMember", 927250m, 939867m),
            ("sony:PicturesMember", 757580m, 758767m),
            ("us-gaap:AllOtherSegmentsMember", 196517m, 229253m)
        );
        rows.Add(Row(2021, filed, "JPY", Segments[0], "us-gaap:CorporateMember", 11034m, false));
        rows = rows.Select(row => row with { PeriodStart = start, PeriodEnd = end }).ToList();
        AssertBasis(
            rows,
            Totals(new ConsolidatedRevenueRow(start, end, "JPY", 8999360m, filed, 0)),
            false,
            8999360m
        );
    }

    [Fact]
    public void BuildAxisSeries_ProvenRename_KeepsTheSelectedBasisAndFilingEvidence()
    {
        var older = new DateOnly(2022, 1, 30);
        var latest = new DateOnly(2023, 2, 2);
        const string retired = "example:CommercialMember";
        const string current = "example:CommercialSegmentMember";
        var filing = new Guid("a5d5cf2d-eb6c-44bd-bfd8-f87e2fe5decd");
        var rows = new List<DimensionalRevenueRow>
        {
            Row(2019, older, "USD", Segments[0], retired, 60m, false),
            Row(2020, older, "USD", Segments[0], retired, 70m, false),
            Row(2021, older, "USD", Segments[0], retired, 80m, false),
            Row(2021, older, "USD", Segments[0], retired, 100m, true),
            Row(2019, latest, "USD", Segments[0], current, 60m, false),
            Row(2020, latest, "USD", Segments[0], current, 70m, false),
            Row(2021, latest, "USD", Segments[0], current, 100m, true) with
            {
                DocumentIds = [filing],
            },
        };
        foreach (var order in Orders(rows))
        {
            var member = Build(order, Totals(Total(2021, "USD", 100m)))
                .Members.Should()
                .ContainSingle()
                .Which;
            member.Member.Should().Be(current);
            member.Values.Should().Equal(60m, 70m, 100m);
            member.QualifiedByPeriod.Should().Equal(false, false, true);
            member.DocumentIdsByPeriod[2].Should().Equal(filing);
        }
    }

    // Papa John's FY2023. The 2025 and 2026 reports tag four segments on the segment basis only; the line for
    // everything else survives from the 2024 report, which states both bases.
    private static List<DimensionalRevenueRow> PapaJohns2023()
    {
        var older = new DateOnly(2024, 2, 29);
        var rows = Pairs(
            2023,
            older,
            "USD",
            Segments[0],
            (PapaJohnsDomestic, 726.362m, 726.362m),
            (PapaJohnsInternational, 157.187m, 182.487m),
            (PapaJohnsCommissary, 852.361m, 852.361m),
            (PapaJohnsFranchising, 144.55m, 144.55m),
            (PapaJohnsOther, 255.253m, 229.953m)
        );
        foreach (var filed in new[] { new DateOnly(2025, 2, 27), new DateOnly(2026, 2, 26) })
        {
            rows.Add(Row(2023, filed, "USD", Segments[0], PapaJohnsDomestic, 726.362m, true));
            rows.Add(Row(2023, filed, "USD", Segments[0], PapaJohnsInternational, 182.487m, true));
            rows.Add(Row(2023, filed, "USD", Segments[0], PapaJohnsCommissary, 1062.975m, true));
            rows.Add(Row(2023, filed, "USD", Segments[0], PapaJohnsFranchising, 148.817m, true));
        }
        return rows;
    }

    private const string PapaJohnsDomestic = "pzza:DomesticCompanyOwnedRestaurantsSegmentMember";
    private const string PapaJohnsInternational = "pzza:InternationalSegmentMember";
    private const string PapaJohnsCommissary = "pzza:NorthAmericaCommissarySegmentMember";
    private const string PapaJohnsFranchising = "pzza:NorthAmericaFranchisingSegmentMember";
    private const string PapaJohnsOther = "pzza:OtherSegmentMember";

    [Fact]
    public void BuildAxisSeries_CarriedMemberWhoseFilingStatesAShownSegmentAmount_TakesTheSegmentBasis()
    {
        var totals = Totals(Total(2023, "USD", 2135.713m));
        foreach (var rows in Orders(PapaJohns2023()))
        {
            var series = Build(rows, totals);
            Amounts(series, PapaJohnsInternational).Should().Equal(182.487m);
            Amounts(series, PapaJohnsOther).Should().Equal(229.953m);
            series.Members.Should().OnlyContain(member => member.QualifiedByPeriod[0] == true);
        }
    }

    [Fact]
    public void BuildAxisSeries_CarriedMemberBesideAnExternalOnlyMember_KeepsTheExternalAmount()
    {
        List<DimensionalRevenueRow> facts =
        [
            .. PapaJohns2023(),
            Row(
                2023,
                new DateOnly(2026, 2, 26),
                "USD",
                Segments[0],
                "us-gaap:CorporateMember",
                12m,
                false
            ),
        ];
        foreach (var rows in Orders(facts))
        {
            Amounts(Build(rows, null), PapaJohnsOther).Should().Equal(255.253m);
        }
    }

    [Fact]
    public void BuildAxisSeries_CarriedMemberWhoseFilingAgreesOnBothBases_KeepsTheExternalAmount()
    {
        // Without International, the only shown amount the 2024 report repeats is one it states on both bases.
        var facts = PapaJohns2023().Where(row => row.Member != PapaJohnsInternational).ToList();
        foreach (var rows in Orders(facts))
        {
            Amounts(Build(rows, null), PapaJohnsOther).Should().Equal(255.253m);
        }
    }

    // Louisiana-Pacific's product table, each year from its latest report. The segment basis holds placeholders,
    // and counting the value-added subtotal, stated to outside customers only, FY2022 would reconcile on it too.
    private static List<DimensionalRevenueRow> LouisianaPacificProducts()
    {
        var product = RevenueBreakdownCore.ProductAxes[0];
        return
        [
            .. Year(2020, 2023, 21, 631m, 726m, 107m, 935m, 1661m),
            .. Year(2021, 2024, 14, 1221m, 1379m, 123m, 1191m, 2570m),
            .. Year(2022, 2025, 19, 937m, 1323m, 107m, 1486m, 2809m, valueAddSegment: 2m),
            .. Year(2023, 2025, 19, 446m, 742m, 49m, 1343m, 2086m),
            .. Year(2024, 2025, 19, 514m, 813m, 44m, 1570m, 2383m),
        ];

        IEnumerable<DimensionalRevenueRow> Year(
            int year,
            int filedYear,
            int filedDay,
            decimal commodity,
            decimal valueAdd,
            decimal other,
            decimal siding,
            decimal subtotal,
            decimal valueAddSegment = 0m
        )
        {
            var filed = new DateOnly(filedYear, 2, filedDay);
            yield return Fact("lpx:OSBcommodityMember", commodity, false);
            yield return Fact("lpx:OSBvalueaddMember", valueAdd, false);
            yield return Fact("lpx:OSBvalueaddMember", valueAddSegment, true);
            yield return Fact("lpx:OtherproductsMember", other, false);
            yield return Fact(LouisianaPacificSiding, siding, false);
            yield return Fact(LouisianaPacificSiding, 0m, true);
            yield return Fact("lpx:ValueaddMember", subtotal, false);

            DimensionalRevenueRow Fact(string member, decimal amount, bool segmentBasis) =>
                Row(year, filed, "USD", product, member, amount, segmentBasis);
        }
    }

    private const string LouisianaPacificSiding = "lpx:SidingSolutionsMember";

    private static RevenueBreakdownTotals LouisianaPacificTotals() =>
        Totals(
            Total(2020, "USD", 2399m),
            Total(2021, "USD", 3915m),
            Total(2022, "USD", 3854m),
            Total(2023, "USD", 2581m),
            Total(2024, "USD", 2941m)
        );

    [Fact]
    public void BuildAxisSeries_PlaceholderZerosOnOneBasis_AreNeverChosenForTheColumn()
    {
        foreach (var rows in Orders(LouisianaPacificProducts()))
        {
            var series = RevenueBreakdownCore.BuildAxisSeries(
                rows,
                RevenueBreakdownCore.ProductAxes,
                8,
                null,
                LouisianaPacificTotals()
            );
            Amounts(series, LouisianaPacificSiding)
                .Should()
                .Equal(935m, 1191m, 1486m, 1343m, 1570m);
            Amounts(series, "lpx:OSBvalueaddMember").Should().Equal(726m, 1379m, 1323m, 742m, 813m);
            Amounts(series, "lpx:ValueaddMember").Should().Equal(1661m, 2570m, 2809m, 2086m, 2383m);
        }
    }

    [Fact]
    public void BuildAxisSeries_SubtotalStatedOnTheSegmentBasisOnly_DoesNotCarryExternalPlaceholders()
    {
        var facts = LouisianaPacificProducts()
            .Where(row => row.FiscalYear == 2022)
            .Select(row =>
                row with
                {
                    IsOperatingSegmentsQualified = !row.IsOperatingSegmentsQualified,
                }
            )
            .ToList();
        foreach (var rows in Orders(facts))
        {
            var series = RevenueBreakdownCore.BuildAxisSeries(
                rows,
                RevenueBreakdownCore.ProductAxes,
                8,
                null,
                LouisianaPacificTotals()
            );
            Amounts(series, LouisianaPacificSiding).Should().Equal(1486m);
            Amounts(series, "lpx:OSBvalueaddMember").Should().Equal(1323m);
        }
    }

    [Fact]
    public void BuildAxisSeries_OneBasisMemberEqualsOnePairedMember_StillCountsTowardTheTotal()
    {
        const string single = "test:SingleMember";
        List<DimensionalRevenueRow> facts =
        [
            .. Pairs(
                2024,
                new DateOnly(2025, 2, 19),
                "USD",
                Segments[0],
                ("test:FirstMember", 500m, 300m),
                ("test:SecondMember", 0m, 250m)
            ),
            Row(2024, new DateOnly(2025, 2, 19), "USD", Segments[0], single, 500m, false),
        ];
        foreach (var rows in Orders(facts))
        {
            var series = Build(rows, Totals(Total(2024, "USD", 1050m)));
            Amounts(series, "test:FirstMember").Should().Equal(300m);
            Amounts(series, "test:SecondMember").Should().Equal(250m);
            Amounts(series, single).Should().Equal(500m);
        }
    }

    [Fact]
    public void BuildAxisSeries_OneBasisMemberEqualsSomePairedMembers_StillCountsTowardTheTotal()
    {
        const string single = "test:SingleMember";
        List<DimensionalRevenueRow> facts =
        [
            .. Pairs(
                2024,
                new DateOnly(2025, 2, 19),
                "USD",
                Segments[0],
                ("test:FirstMember", 500m, 300m),
                ("test:SecondMember", 400m, 250m),
                ("test:ThirdMember", 100m, 90m)
            ),
            Row(2024, new DateOnly(2025, 2, 19), "USD", Segments[0], single, 900m, false),
        ];
        foreach (var rows in Orders(facts))
        {
            var series = Build(rows, Totals(Total(2024, "USD", 1540m)));
            Amounts(series, "test:FirstMember").Should().Equal(300m);
            Amounts(series, "test:SecondMember").Should().Equal(250m);
            Amounts(series, "test:ThirdMember").Should().Equal(90m);
        }
    }

    [Fact]
    public void BuildAxisSeries_OneMemberIsZeroOnOneBasis_LeavesTheBasisAvailable()
    {
        // One pair cannot tell a placeholder from a real zero, so FY2023 still follows the basis FY2022 proves.
        // FY2022 reaches the total on the segment basis with its own amounts and states no subtotal.
        const string valueAdd = "lpx:OSBvalueaddMember";
        var product = RevenueBreakdownCore.ProductAxes[0];
        var filed = new DateOnly(2025, 2, 19);
        List<DimensionalRevenueRow> facts =
        [
            .. Pairs(
                2022,
                filed,
                "USD",
                product,
                (valueAdd, 1323m, 1410m),
                (LouisianaPacificSiding, 1486m, 1507m)
            ),
            Row(2022, filed, "USD", product, "lpx:OSBcommodityMember", 937m, false),
            .. LouisianaPacificProducts()
                .Where(row =>
                    row.FiscalYear == 2023
                    && (row.Member != valueAdd || row.IsOperatingSegmentsQualified == false)
                ),
        ];
        foreach (var rows in Orders(facts))
        {
            var series = RevenueBreakdownCore.BuildAxisSeries(
                rows,
                RevenueBreakdownCore.ProductAxes,
                8,
                null,
                LouisianaPacificTotals()
            );
            Amounts(series, LouisianaPacificSiding)[1].Should().Be(0m);
        }
    }

    [Theory]
    [InlineData(
        "CNY",
        "srt:ProductOrServiceAxis",
        "qfin:CreditRiskTakingModelMember",
        27,
        11738560000L,
        11719027000L,
        13977218000L,
        1998716000L,
        19205059000L,
        2746287000L,
        false
    )]
    [InlineData(
        "VND",
        "us-gaap:StatementBusinessSegmentsAxis",
        "us-gaap:AllOtherSegmentsMember",
        30,
        1149507000000L,
        2152150000000L,
        4490627000000L,
        178759882L,
        90178628000000L,
        3589770630L,
        true
    )]
    public void BuildAxisSeries_TranslatedLatestYear_PinsTheUnitWithThreePeriods(
        string reporting,
        string axis,
        string member,
        int filingDay,
        long first,
        long second,
        long third,
        long translated,
        long reportingTotal,
        long translatedTotal,
        bool qualified
    )
    {
        // QFIN and VFS each report the latest year in two currencies and comparative years in one.
        var filed = new DateOnly(2026, 4, filingDay);
        var rows = new List<DimensionalRevenueRow>
        {
            Row(2023, filed, reporting, axis, member, first, qualified),
            Row(2024, filed, reporting, axis, member, second, qualified),
            Row(2025, filed, reporting, axis, member, third, qualified),
            Row(2025, filed, "USD", axis, member, translated, qualified),
        };
        var totals = Totals(
            Total(2025, reporting, reportingTotal) with
            {
                FiledDate = filed,
            },
            Total(2025, "USD", translatedTotal) with
            {
                FiledDate = filed,
            }
        );
        foreach (var order in Orders(rows))
        {
            RevenueBreakdownCore
                .BuildAxisSeries(order, [axis], 8, null, totals)
                .Unit.Should()
                .Be(reporting);
        }
        RevenueBreakdownCore
            .BuildAxisSeries(rows, [axis], 8, null, Totals(Total(2025, "USD", translatedTotal)))
            .Unit.Should()
            .Be("USD");
    }

    [Fact]
    public void BuildAxisSeries_PreferredTotalIsInAnUntiedUnit_UsesCoverageAmongTiedUnits()
    {
        var filed = new DateOnly(2026, 4, 30);
        var usd = Row(2025, filed, "USD", Segments[0], "vfs:CarSegmentMember", 4m, false);
        var vnd = usd with { Unit = "VND", Value = 100m };
        var totals = Totals(
            Total(2025, "CAD", 3m),
            Total(2025, "USD", 4m) with
            {
                ConceptRank = 3,
            }
        );
        var comparative = vnd with
        {
            PeriodStart = Start(2024),
            PeriodEnd = End(2024),
            FiscalYear = 2024,
        };

        Build([usd, vnd, comparative], totals).Unit.Should().Be("VND");
    }

    [Fact]
    public void BuildAxisSeries_UnitCoverageTies_UsesMemberCountThenOrdinalCode()
    {
        var filed = new DateOnly(2026, 4, 30);
        var usd = Row(2025, filed, "USD", Segments[0], "vfs:CarSegmentMember", 4m, false);
        var vnd = usd with { Unit = "VND", Value = 100m };
        Build([vnd, usd], Totals()).Unit.Should().Be("USD");
        Build([vnd, usd, vnd with { Member = "vfs:EBusSegmentMember" }], Totals())
            .Unit.Should()
            .Be("VND");
    }

    [Fact]
    public void RollUpCrossCuts_UnqualifiedCallerAndDuplicateLegs_AreOrderIndependent()
    {
        var filed = new DateOnly(2020, 3, 2);
        var legs = new List<CrossCutRevenueRow>
        {
            new(
                Segments[0],
                "atro:AerospaceSegmentMember",
                RevenueBreakdownCore.ProductAxes[0],
                "atro:CommercialTransportAircraftMember",
                End(2017),
                414.523m,
                "USD",
                filed,
                Start(2017)
            )
            {
                IsOperatingSegmentsQualified = null,
            },
            new(
                Segments[0],
                "atro:AerospaceSegmentMember",
                RevenueBreakdownCore.ProductAxes[0],
                "atro:MilitaryAircraftMember",
                End(2017),
                61.27m,
                "USD",
                filed,
                Start(2017)
            )
            {
                IsOperatingSegmentsQualified = null,
            },
        };
        legs.Add(legs[0] with { Value = 414.6m });
        foreach (var order in Orders(legs))
        {
            var rolled = RevenueBreakdownCore.RollUpCrossCuts(order, Segments, [], null);
            rolled.Should().ContainSingle().Which.Value.Should().Be(475.793m);
        }

        var unknown = new DimensionalRevenueRow(
            Segments[0],
            "atro:AerospaceSegmentMember",
            End(2017),
            534.603m,
            "USD",
            filed,
            Start(2017)
        );
        var duplicates = new List<DimensionalRevenueRow>
        {
            unknown,
            unknown with
            {
                Value = 534.724m,
            },
        };
        foreach (var order in Orders(duplicates))
        {
            var revenue = Build(order, Totals());
            var income = Build([unknown with { Value = 26m }], Totals());
            Json(revenue).Should().Be(Json(Build(duplicates, Totals())));
            Json(RevenueBreakdownCore.BuildSegmentMarginSeries(revenue, income))
                .Should()
                .Be(
                    Json(
                        RevenueBreakdownCore.BuildSegmentMarginSeries(
                            Build(duplicates, Totals()),
                            income
                        )
                    )
                );
        }
    }

    private static List<decimal?> Amounts(AxisSeries series, string member) =>
        series.Members.Single(row => row.Member == member).Values;

    private static void AssertBasis(
        List<DimensionalRevenueRow> rows,
        RevenueBreakdownTotals totals,
        bool basis,
        decimal sum
    )
    {
        var expected = Json(Build(rows, totals));
        foreach (var order in Orders(rows))
        {
            var series = Build(order, totals);
            series.Members.Sum(member => member.Values.Single()).Should().Be(sum);
            series.Members.Should().OnlyContain(member => member.QualifiedByPeriod[0] == basis);
            Json(series).Should().Be(expected);
        }
    }

    private static List<DimensionalRevenueRow> Emera2019() =>
        Pairs(
            2019,
            new DateOnly(2021, 3, 31),
            "CAD",
            Segments[0],
            ("ema:CanadianElectricUtilitiesMember", 1430m, 1429m),
            ("ema:FloridaElectricUtilityMember", 2607m, 2596m),
            ("ema:GasUtilitiesAndInfrastructureMember", 1119m, 1097m),
            ("ema:OtherElectricUtilitiesMember", 744m, 744m),
            ("us-gaap:CorporateAndOtherMember", 282m, 245m)
        );

    private static List<DimensionalRevenueRow> Pairs(
        int year,
        DateOnly filed,
        string unit,
        string axis,
        params (string Member, decimal Bare, decimal Qualified)[] pairs
    ) =>
        pairs
            .SelectMany(pair =>
                new[]
                {
                    Row(year, filed, unit, axis, pair.Member, pair.Bare, false),
                    Row(year, filed, unit, axis, pair.Member, pair.Qualified, true),
                }
            )
            .ToList();

    private static DimensionalRevenueRow Row(
        int year,
        DateOnly filed,
        string unit,
        string axis,
        string member,
        decimal value,
        bool basis
    ) =>
        new(axis, member, End(year), value, unit, filed, Start(year), year)
        {
            IsOperatingSegmentsQualified = basis,
        };

    private static ConsolidatedRevenueRow Total(int year, string unit, decimal amount) =>
        new(Start(year), End(year), unit, amount, new DateOnly(year + 1, 4, 30), 0);

    private static RevenueBreakdownTotals Totals(params ConsolidatedRevenueRow[] rows) => new(rows);

    private static AxisSeries Build(
        List<DimensionalRevenueRow> rows,
        RevenueBreakdownTotals totals
    ) => RevenueBreakdownCore.BuildAxisSeries(rows, Segments, 8, null, totals);

    private static DateOnly Start(int year) => new(year, 1, 1);

    private static DateOnly End(int year) => new(year, 12, 31);

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);

    private static List<T>[] Orders<T>(List<T> rows)
    {
        var shuffled = rows.ToArray();
        new Random(1908).Shuffle(shuffled);
        return [rows, rows.AsEnumerable().Reverse().ToList(), [.. shuffled]];
    }
}
