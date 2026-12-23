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
