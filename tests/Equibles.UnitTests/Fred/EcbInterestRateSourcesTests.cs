using System.Globalization;
using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Ecb;

namespace Equibles.UnitTests.Fred;

// Recorded SDMX-JSON responses from data-api.ecb.europa.eu across FM, EST, YC and IRS.
public class EcbInterestRateSourcesTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    [Fact]
    public void ParseObservations_FmFixture_ReadsPolicyRatesWithNegativeAndZeroValues()
    {
        var answer = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.PolicyRates,
            Fixture("ecb-fm-2022-07.json")
        );

        answer
            .Keys.Should()
            .BeEquivalentTo([
                "FM.D.U2.EUR.4F.KR.DFR.LEV",
                "FM.D.U2.EUR.4F.KR.MRR_RT.LEV",
                "FM.D.U2.EUR.4F.KR.MLFR.LEV",
            ]);
        answer["FM.D.U2.EUR.4F.KR.DFR.LEV"]
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2022, 7, 26), -0.5m),
                new IndicatorPoint(new DateOnly(2022, 7, 27), 0m),
                new IndicatorPoint(new DateOnly(2022, 7, 28), 0m)
            );
        answer["FM.D.U2.EUR.4F.KR.MRR_RT.LEV"]
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2022, 7, 26), 0m),
                new IndicatorPoint(new DateOnly(2022, 7, 27), 0.5m),
                new IndicatorPoint(new DateOnly(2022, 7, 28), 0.5m)
            );
        answer["FM.D.U2.EUR.4F.KR.MLFR.LEV"]
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2022, 7, 26), 0.25m),
                new IndicatorPoint(new DateOnly(2022, 7, 27), 0.75m),
                new IndicatorPoint(new DateOnly(2022, 7, 28), 0.75m)
            );
    }

    [Fact]
    public void ParseObservations_EstFixture_ReadsOvernightRateWithoutCurrencyDimension()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var answer = EcbInterestRateSources.ParseObservations(
                EcbInterestRateSources.EuroShortTermRate,
                Fixture("ecb-est-2026-12-25.json")
            );

            answer
                .Should()
                .ContainKey("EST.B.EU000A2X2A25.WT")
                .WhoseValue.Should()
                .Equal(
                    new IndicatorPoint(new DateOnly(2026, 12, 21), 2.445m),
                    new IndicatorPoint(new DateOnly(2026, 12, 22), 2.446m),
                    new IndicatorPoint(new DateOnly(2026, 12, 23), 2.697m)
                );
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ParseObservations_EstCompoundedIndex_IsExcluded()
    {
        const string compoundedIndexOnly = """
            {"dataSets":[{"series":{"0:0:0":{"attributes":[0,0],"observations":{"0":[108.412]}}}}],
             "structure":{
               "dimensions":{
                 "series":[{"id":"FREQ","values":[{"id":"B"}]},
                   {"id":"BENCHMARK_ITEM","values":[{"id":"EU000A2X2A25"}]},
                   {"id":"DATA_TYPE_EST","values":[{"id":"CI"}]}],
                 "observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-23"}]}]},
               "attributes":{"series":[
                 {"id":"UNIT_MEASURE","values":[{"id":"IDX"}]},
                 {"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}
            """;

        EcbInterestRateSources
            .ParseObservations(EcbInterestRateSources.EuroShortTermRate, compoundedIndexOnly)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void ParseObservations_YcFixtures_ReadAllSixSpotTenorsPreservingPrecisionAndNegativeRates()
    {
        var negativeWindow = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.YieldCurveSpotRates,
            Fixture("ecb-yc-2021-12.json")
        );
        var currentWindow = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.YieldCurveSpotRates,
            Fixture("ecb-yc-2026-12-25.json")
        );

        var expectedKeys = new[]
        {
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_2Y",
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_3Y",
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_5Y",
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_7Y",
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_10Y",
            "YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_30Y",
        };
        negativeWindow.Keys.Should().BeEquivalentTo(expectedKeys);
        currentWindow.Keys.Should().BeEquivalentTo(expectedKeys);

        negativeWindow["YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_2Y"]
            [0]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2021, 12, 23), -0.7059900726584725m));
        negativeWindow["YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_30Y"]
            [0]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2021, 12, 23), 0.10384776715801258m));
        currentWindow["YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_10Y"]
            [^1]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2026, 12, 23), 3.2953301081m));
    }

    // The recorded IRS answer carries 34 series: all 27 EU member states, regional aggregates D0/I10/I9/U2/V5, GB, and
    // historical BG/BGN (ended 2025-12 at TIME_PERIOD indices 3..5) alongside BG/EUR (2026-09..11 at indices 0..2), plus
    // LT and SI observations flagged with ECB status E.
    [Fact]
    public void ParseObservations_IrsFixture_ReadsTwentySevenMemberStatesAndExcludesAggregatesAndHistoricalBgn()
    {
        var answer = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.ConvergenceBondYields,
            Fixture("ecb-irs-2026-12-25.json")
        );

        answer.Should().HaveCount(27);
        answer
            .Keys.Should()
            .NotContain(key =>
                key.Contains(".D0.", StringComparison.Ordinal)
                || key.Contains(".I10.", StringComparison.Ordinal)
                || key.Contains(".I9.", StringComparison.Ordinal)
                || key.Contains(".U2.", StringComparison.Ordinal)
                || key.Contains(".V5.", StringComparison.Ordinal)
                || key.Contains(".GB.", StringComparison.Ordinal)
                || key.Contains(".BGN.", StringComparison.Ordinal)
            );

        // Bulgaria keeps only its EUR convergence series; pre-2026 BGN history is never stitched in.
        answer["IRS.M.BG.L.L40.CI.0000.EUR.N.Z"]
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2026, 9, 1), 4.09m),
                new IndicatorPoint(new DateOnly(2026, 10, 1), 4.09m),
                new IndicatorPoint(new DateOnly(2026, 11, 1), 4.09m)
            );

        // Non-EUR EU member states carry their own transaction currency in the key.
        answer["IRS.M.PL.L.L40.CI.0000.PLN.N.Z"]
            [^1]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2026, 11, 1), 6.18m));
        answer["IRS.M.CZ.L.L40.CI.0000.CZK.N.Z"]
            [^1]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2026, 11, 1), 5.24m));

        // LT and SI carry OBS_STATUS=E in the ECB feed and still decode as valid monthly observations.
        answer["IRS.M.LT.L.L40.CI.0000.EUR.N.Z"]
            [^1]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2026, 11, 1), 4.36m));
        answer["IRS.M.SI.L.L40.CI.0000.EUR.N.Z"]
            [^1]
            .Should()
            .Be(new IndicatorPoint(new DateOnly(2026, 11, 1), 3.88m));
    }

    [Fact]
    public void ParseObservations_OutOfOrderIndexedTimeDimension_OrdersPointsByReferencedMonth()
    {
        const string reverseIndexedPeriods = """
            {"dataSets":[{"series":{"0:0:0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[3.40],"1":[3.10],"2":[3.25]}}}}],
             "structure":{
               "dimensions":{
                 "series":[{"id":"FREQ","values":[{"id":"M"}]},{"id":"REF_AREA","values":[{"id":"DE"}]},
                   {"id":"IR_TYPE","values":[{"id":"L"}]},{"id":"TR_TYPE","values":[{"id":"L40"}]},
                   {"id":"MATURITY_CAT","values":[{"id":"CI"}]},{"id":"BS_COUNT_SECTOR","values":[{"id":"0000"}]},
                   {"id":"CURRENCY_TRANS","values":[{"id":"EUR"}]},{"id":"IR_BUS_COV","values":[{"id":"N"}]},
                   {"id":"IR_FV_TYPE","values":[{"id":"Z"}]}],
                 "observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-11"},{"id":"2026-09"},{"id":"2026-10"}]}]},
               "attributes":{"series":[
                 {"id":"UNIT","values":[{"id":"PC"}]},
                 {"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}
            """;

        var points = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.ConvergenceBondYields,
            reverseIndexedPeriods
        )["IRS.M.DE.L.L40.CI.0000.EUR.N.Z"];

        points
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2026, 9, 1), 3.10m),
                new IndicatorPoint(new DateOnly(2026, 10, 1), 3.25m),
                new IndicatorPoint(new DateOnly(2026, 11, 1), 3.40m)
            );
    }

    [Fact]
    public void ParseObservations_MissingObservationValue_PreservesNullPoint()
    {
        const string missingDay = """
            {"dataSets":[{"series":{"0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[2.75],"1":[null]}}}}],
             "structure":{
               "dimensions":{
                 "series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"REF_AREA","values":[{"id":"U2"}]},
                   {"id":"CURRENCY","values":[{"id":"EUR"}]},{"id":"PROVIDER_FM","values":[{"id":"4F"}]},
                   {"id":"INSTRUMENT_FM","values":[{"id":"KR"}]},{"id":"PROVIDER_FM_ID","values":[{"id":"DFR"}]},
                   {"id":"DATA_TYPE_FM","values":[{"id":"LEV"}]}],
                 "observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-24"},{"id":"2026-12-25"}]}]},
               "attributes":{"series":[
                 {"id":"UNIT","values":[{"id":"PCPA"}]},
                 {"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}
            """;

        var points = EcbInterestRateSources.ParseObservations(
            EcbInterestRateSources.PolicyRates,
            missingDay
        )["FM.D.U2.EUR.4F.KR.DFR.LEV"];

        points
            .Should()
            .Equal(
                new IndicatorPoint(new DateOnly(2026, 12, 24), 2.75m),
                new IndicatorPoint(new DateOnly(2026, 12, 25), null)
            );
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseObservations_EmptyBody_ReturnsEmpty(string body)
    {
        EcbInterestRateSources
            .ParseObservations(EcbInterestRateSources.PolicyRates, body)
            .Should()
            .BeEmpty();
    }

    [Theory]
    // Wrong unit on FM (PC instead of PCPA)
    [InlineData(
        "FM",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[2.75]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"REF_AREA","values":[{"id":"U2"}]},{"id":"CURRENCY","values":[{"id":"EUR"}]},{"id":"PROVIDER_FM","values":[{"id":"4F"}]},{"id":"INSTRUMENT_FM","values":[{"id":"KR"}]},{"id":"PROVIDER_FM_ID","values":[{"id":"DFR"}]},{"id":"DATA_TYPE_FM","values":[{"id":"LEV"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-25"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PC"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Wrong unit attribute on EST (UNIT instead of UNIT_MEASURE=PC)
    [InlineData(
        "EST",
        """{"dataSets":[{"series":{"0:0:0":{"attributes":[0,0],"observations":{"0":[2.697]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"B"}]},{"id":"BENCHMARK_ITEM","values":[{"id":"EU000A2X2A25"}]},{"id":"DATA_TYPE_EST","values":[{"id":"WT"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-23"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PC"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Wrong unit on IRS (PCPA instead of PC)
    [InlineData(
        "IRS",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[3.29]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"M"}]},{"id":"REF_AREA","values":[{"id":"DE"}]},{"id":"IR_TYPE","values":[{"id":"L"}]},{"id":"TR_TYPE","values":[{"id":"L40"}]},{"id":"MATURITY_CAT","values":[{"id":"CI"}]},{"id":"BS_COUNT_SECTOR","values":[{"id":"0000"}]},{"id":"CURRENCY_TRANS","values":[{"id":"EUR"}]},{"id":"IR_BUS_COV","values":[{"id":"N"}]},{"id":"IR_FV_TYPE","values":[{"id":"Z"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-11"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PCPA"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Non-zero UNIT_MULT
    [InlineData(
        "FM",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[2.75]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"REF_AREA","values":[{"id":"U2"}]},{"id":"CURRENCY","values":[{"id":"EUR"}]},{"id":"PROVIDER_FM","values":[{"id":"4F"}]},{"id":"INSTRUMENT_FM","values":[{"id":"KR"}]},{"id":"PROVIDER_FM_ID","values":[{"id":"DFR"}]},{"id":"DATA_TYPE_FM","values":[{"id":"LEV"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-25"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PCPA"}]},{"id":"UNIT_MULT","values":[{"id":"2"}]}]}}}"""
    )]
    // Missing attributes (as when detail=dataonly omits UNIT and UNIT_MULT)
    [InlineData(
        "FM",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0":{"observations":{"0":[2.75]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"REF_AREA","values":[{"id":"U2"}]},{"id":"CURRENCY","values":[{"id":"EUR"}]},{"id":"PROVIDER_FM","values":[{"id":"4F"}]},{"id":"INSTRUMENT_FM","values":[{"id":"KR"}]},{"id":"PROVIDER_FM_ID","values":[{"id":"DFR"}]},{"id":"DATA_TYPE_FM","values":[{"id":"LEV"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-25"}]}]}}}"""
    )]
    // Full day period in monthly IRS response
    [InlineData(
        "IRS",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[3.29]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"M"}]},{"id":"REF_AREA","values":[{"id":"DE"}]},{"id":"IR_TYPE","values":[{"id":"L"}]},{"id":"TR_TYPE","values":[{"id":"L40"}]},{"id":"MATURITY_CAT","values":[{"id":"CI"}]},{"id":"BS_COUNT_SECTOR","values":[{"id":"0000"}]},{"id":"CURRENCY_TRANS","values":[{"id":"EUR"}]},{"id":"IR_BUS_COV","values":[{"id":"N"}]},{"id":"IR_FV_TYPE","values":[{"id":"Z"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-11-01"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PC"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Month period in daily FM response
    [InlineData(
        "FM",
        """{"dataSets":[{"series":{"0:0:0:0:0:0:0":{"attributes":[0,0],"observations":{"0":[2.75]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"REF_AREA","values":[{"id":"U2"}]},{"id":"CURRENCY","values":[{"id":"EUR"}]},{"id":"PROVIDER_FM","values":[{"id":"4F"}]},{"id":"INSTRUMENT_FM","values":[{"id":"KR"}]},{"id":"PROVIDER_FM_ID","values":[{"id":"DFR"}]},{"id":"DATA_TYPE_FM","values":[{"id":"LEV"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12"}]}]},"attributes":{"series":[{"id":"UNIT","values":[{"id":"PCPA"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Duplicate resolved TIME_PERIOD dates on a new observation ([2.5] and [2.6])
    [InlineData(
        "EST",
        """{"dataSets":[{"series":{"0:0:0":{"attributes":[0,0],"observations":{"0":[2.5],"1":[2.6]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"B"}]},{"id":"BENCHMARK_ITEM","values":[{"id":"EU000A2X2A25"}]},{"id":"DATA_TYPE_EST","values":[{"id":"WT"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-23"},{"id":"2026-12-23"}]}]},"attributes":{"series":[{"id":"UNIT_MEASURE","values":[{"id":"PC"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Duplicate resolved TIME_PERIOD dates with [2.5] followed by [null]
    [InlineData(
        "EST",
        """{"dataSets":[{"series":{"0:0:0":{"attributes":[0,0],"observations":{"0":[2.5],"1":[null]}}}}],"structure":{"dimensions":{"series":[{"id":"FREQ","values":[{"id":"B"}]},{"id":"BENCHMARK_ITEM","values":[{"id":"EU000A2X2A25"}]},{"id":"DATA_TYPE_EST","values":[{"id":"WT"}]}],"observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-23"},{"id":"2026-12-23"}]}]},"attributes":{"series":[{"id":"UNIT_MEASURE","values":[{"id":"PC"}]},{"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}"""
    )]
    // Non-JSON or empty structure
    [InlineData("FM", "<html>Service unavailable</html>")]
    [InlineData("YC", "{}")]
    public void ParseObservations_InvalidContractOrPayload_ThrowsInvalidDataException(
        string dataflowId,
        string body
    )
    {
        var parse = () => EcbInterestRateSources.ParseObservations(dataflowId, body);

        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void ObservationsAddress_FormatsFullHistoryAndDailyOrMonthlyStartPeriodsInvariantly()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
        try
        {
            EcbInterestRateSources
                .ObservationsAddress(EcbInterestRateSources.PolicyRates, from: null)
                .ToString()
                .Should()
                .Be(
                    "https://data-api.ecb.europa.eu/service/data/FM/D.U2.EUR.4F.KR.DFR+MRR_RT+MLFR.LEV?format=jsondata"
                );
            EcbInterestRateSources
                .ObservationsAddress(
                    EcbInterestRateSources.EuroShortTermRate,
                    new DateOnly(2026, 11, 22)
                )
                .ToString()
                .Should()
                .Be(
                    "https://data-api.ecb.europa.eu/service/data/EST/B.EU000A2X2A25.WT?format=jsondata&startPeriod=2026-11-22"
                );
            EcbInterestRateSources
                .ObservationsAddress(
                    EcbInterestRateSources.ConvergenceBondYields,
                    new DateOnly(2026, 5, 1)
                )
                .ToString()
                .Should()
                .Be(
                    "https://data-api.ecb.europa.eu/service/data/IRS/M..L.L40.CI.0000..N.Z?format=jsondata&startPeriod=2026-05"
                );
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
