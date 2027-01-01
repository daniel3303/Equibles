using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// European per-share figures filed with a scale of thousands, through complete extractions: what is stored, what the
/// ledger keeps, and that neither depends on which report arrives first.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class PerShareScaleGateTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Eps = EsefPerShareReport.BasicEps;

    private EquityIssuer _issuer;

    public PerShareScaleGateTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The FY2025 report files both years a thousand times too large; the FY2024 report states 2024 correctly.
    private static EsefPerShareReport Scaled() =>
        new EsefPerShareReport()
            .PerShare(Eps, 2025, "2,29", scale: 3, decimals: 0)
            .PerShare(Eps, 2024, "1,47", scale: 3, decimals: 0);

    private static EsefPerShareReport Right() =>
        new EsefPerShareReport().PerShare(Eps, 2024, "1,47");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_OtherReportStatesTheFigure_StoresBothYearsWithoutTheScale(
        bool scaledFirst
    )
    {
        var scaled = await Seed(2025, Scaled().Build(Lei));
        var right = await Seed(2024, Right().Build(Lei));

        foreach (var document in scaledFirst ? [scaled, right] : new[] { right, scaled })
            await Extract(document);

        (await Stored(scaled)).Should().BeEquivalentTo([(2025, 2.29m), (2024, 1.47m)]);
        (await Stored(right)).Should().BeEquivalentTo([(2024, 1.47m)]);
        // The precision filed with the scaled figure does not describe the corrected one.
        (await Facts(scaled))
            .Should()
            .OnlyContain(fact => fact.Decimals == null);
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2025, 2290m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
                (2024, 1470m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
            ]);
    }

    [Fact]
    public async Task Extract_NothingSettlesTheFigure_WithholdsItUntilAReportDoes()
    {
        var scaled = await Seed(2025, Scaled().Build(Lei));

        await Extract(scaled);
        await Extract(scaled);

        (await Stored(scaled)).Should().BeEmpty();
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2025, 2290m, nameof(PerShareScaleRule.UnprovenPerShareScale)),
                (2024, 1470m, nameof(PerShareScaleRule.UnprovenPerShareScale)),
            ]);
    }

    // Shares issued are not a weighted average: only the weighted count proves the figure from the report itself.
    [Theory]
    [InlineData(EsefPerShareReport.WeightedShares, true)]
    [InlineData(EsefPerShareReport.SharesIssued, false)]
    public async Task Extract_ReportsOwnProfitAndShares_CorrectOnlyFromAWeightedCount(
        string shareTag,
        bool corrected
    )
    {
        var document = await Seed(
            2025,
            new EsefPerShareReport()
                .PerShare(Eps, 2025, "2,29", scale: 3)
                .Money(EsefPerShareReport.OwnersProfit, 2025, "141.316", scale: 3)
                .Shares(shareTag, 2025, "61.685.000")
                .Build(Lei)
        );

        await Extract(document);

        (await Stored(document))
            .Should()
            .BeEquivalentTo(corrected ? [(2025, 2.29m)] : Array.Empty<(int, decimal)>());
    }

    [Fact]
    public async Task Extract_OwnProductAgreesWithTheFigure_StoresItAsFiled()
    {
        var document = await Seed(
            2025,
            new EsefPerShareReport()
                .PerShare(Eps, 2025, "2,29", scale: 3)
                .Money(EsefPerShareReport.OwnersProfit, 2025, "141.316", scale: 6)
                .Shares(EsefPerShareReport.WeightedShares, 2025, "61.685", scale: 3)
                .Build(Lei)
        );

        await Extract(document);

        (await Stored(document)).Should().BeEquivalentTo([(2025, 2290m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // A consolidation of a thousand to one makes the later figure right, whether or not its report files a scale.
    [Theory]
    [InlineData(3, "1,47")]
    [InlineData(null, "1.470")]
    public async Task Extract_SharesConsolidatedBetweenTheReports_NeverDividesTheFigure(
        int? scale,
        string text
    )
    {
        var before = await Seed(2024, Right().Build(Lei));
        var after = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2024, text, scale).Build(Lei)
        );
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EffectiveDate = new DateOnly(2025, 2, 5),
                Numerator = 1,
                Denominator = 1000,
            }
        );
        await DbContext.SaveChangesAsync();

        await Extract(before);
        await Extract(after);

        (await Stored(before)).Should().BeEquivalentTo([(2024, 1.47m)]);
        (await Stored(after))
            .Should()
            .BeEquivalentTo(scale == null ? [(2024, 1470m)] : Array.Empty<(int, decimal)>());
    }

    // Rows stored before facts carried a source are labelled Company Facts; the accession and form still find them.
    [Theory]
    [InlineData(FinancialFactSource.CompanyFacts, "2290", "2.29")]
    [InlineData(FinancialFactSource.FilingXbrl, "2290", "2.29")]
    // A value that is no longer the one filed was settled elsewhere.
    [InlineData(FinancialFactSource.FilingXbrl, "7", "7")]
    public async Task Extract_FigureStoredByAnEarlierRead_ReplacesOnlyTheValueAsFiled(
        FinancialFactSource source,
        string stored,
        string expected
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Extract(right);
        var scaled = await Seed(2025, Scaled().Build(Lei));
        await Store(scaled, 2025, decimal.Parse(stored), source);

        await Extract(scaled);

        (await Stored(scaled)).Should().Contain((2025, decimal.Parse(expected))).And.HaveCount(2);
    }

    [Fact]
    public async Task Extract_UnprovenFigureStoredByAnEarlierRead_RemovesIt()
    {
        var scaled = await Seed(2025, Scaled().Build(Lei));
        await Seed(2024, Right().Build(Lei));
        await StoreConcept();
        await Store(scaled, 2025, 2290m, FinancialFactSource.CompanyFacts);

        await Extract(scaled);

        (await Stored(scaled)).Should().BeEmpty();
    }

    // The list leaves out what the worker's own selection would pass over, or it would never empty.
    [Theory]
    [InlineData(20, 0, 0, false, true)]
    [InlineData(XbrlFactExtractionService.PerShareScaleReplayVersion, 0, 0, false, false)]
    [InlineData(20, Document.MaxXbrlFactsAttempts, 20, false, true)]
    [InlineData(
        20,
        Document.MaxXbrlFactsAttempts,
        XbrlFactExtractionService.PerShareScaleReplayVersion,
        false,
        false
    )]
    [InlineData(20, 0, 0, true, false)]
    public async Task Replay_ReportTheWorkerWouldNotRead_IsNotPicked(
        int version,
        int attempts,
        int attemptVersion,
        bool archived,
        bool due
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        var report = await Seed(2025, Json(2024, "1470"), XbrlType.JsonXbrl);
        report.XbrlFactsAttempts = attempts;
        report.XbrlFactsAttemptVersion = attemptVersion;
        report.XbrlFactsVersion = version;
        await StoreConcept();
        await Store(right, 2024, 1.47m, FinancialFactSource.FilingXbrl);
        await Store(report, 2024, 1470m, FinancialFactSource.FilingXbrl);
        if (archived)
        {
            DbContext.Add(
                new SecArchiveDocument
                {
                    DocumentId = report.Id,
                    AccessionNumber = "0000000001-26-000001",
                    FilerCik = "1",
                    Form = "20-F",
                }
            );
            await DbContext.SaveChangesAsync();
        }

        (await Due()).Should().Equal(due ? [report.Id] : []);
    }

    [Theory]
    [InlineData("6560000", "6.56", true)]
    [InlineData("1470", "1.47", true)]
    [InlineData("1470", "1.80", false)]
    public async Task Replay_JsonReportAThousandOrAMillionTimesAnother_IsPicked(
        string value,
        string other,
        bool due
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        var json = await Seed(2025, Json(2024, value), XbrlType.JsonXbrl);
        await StoreConcept();
        await Store(right, 2024, decimal.Parse(other), FinancialFactSource.FilingXbrl);
        await Store(json, 2024, decimal.Parse(value), FinancialFactSource.FilingXbrl);

        (await Due()).Should().Equal(due ? [json.Id] : []);
    }

    // The JSON copy of the same report states no scale, so it follows the inline one, in either order.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_JsonCopyOfTheReport_FollowsTheInlineOne(bool jsonFirst)
    {
        await Extract(await Seed(2024, Right().Build(Lei)));
        var inline = await Seed(2025, Scaled().Build(Lei));
        var json = await Seed(2025, Json(2025, "2290.00"), XbrlType.JsonXbrl);

        foreach (var document in jsonFirst ? [json, inline] : new[] { inline, json })
            await Extract(document);

        (await Stored(json)).Should().BeEquivalentTo([(2025, 2.29m)]);
        (await Stored(inline)).Should().BeEquivalentTo([(2025, 2.29m), (2024, 1.47m)]);
    }

    // A withheld inline figure must not stay published through the JSON copy; the report that proves it lifts both.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_InlineFigureWithheld_WithholdsTheJsonCopyUntilBothAreProven(
        bool jsonFirst
    )
    {
        var inline = await Seed(2025, Scaled().Build(Lei));
        var json = await Seed(2025, Json(2024, "1470"), XbrlType.JsonXbrl);

        foreach (var document in jsonFirst ? [json, inline] : new[] { inline, json })
            await Extract(document);

        (await Stored(inline)).Should().BeEmpty();
        (await Stored(json)).Should().BeEmpty();

        await Extract(await Seed(2024, Right().Build(Lei)));

        (await Stored(inline)).Should().BeEquivalentTo([(2025, 2.29m), (2024, 1.47m)]);
        (await Stored(json)).Should().BeEquivalentTo([(2024, 1.47m)]);
    }

    // The other way round: a report that states the filed value in digits brings both back as filed.
    [Fact]
    public async Task Extract_WithheldFigureLaterConfirmed_StoresItAndItsJsonCopyAsFiled()
    {
        var inline = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2024, "2,2905", scale: 3).Build(Lei)
        );
        var json = await Seed(2025, Json(2024, "2290.5"), XbrlType.JsonXbrl);
        await Extract(inline);
        await Extract(json);
        (await Stored(json)).Should().BeEmpty();

        await Extract(
            await Seed(2024, new EsefPerShareReport().PerShare(Eps, 2024, "2.290,5").Build(Lei))
        );

        (await Stored(inline)).Should().BeEquivalentTo([(2024, 2290.5m)]);
        (await Stored(json)).Should().BeEquivalentTo([(2024, 2290.5m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // A figure already corrected is withheld, with its JSON copy, once another report states it as filed.
    [Fact]
    public async Task Extract_CorrectedFigureLaterInConflict_IsWithheldOnTheNextRead()
    {
        await Extract(
            await Seed(2024, new EsefPerShareReport().PerShare(Eps, 2024, "2,2905").Build(Lei))
        );
        var inline = await Seed(
            2025,
            new EsefPerShareReport().PerShare(Eps, 2024, "2,2905", scale: 3).Build(Lei)
        );
        var json = await Seed(2025, Json(2024, "2290.5"), XbrlType.JsonXbrl);
        await Extract(inline);
        await Extract(json);
        (await Stored(inline)).Should().BeEquivalentTo([(2024, 2.2905m)]);
        await Extract(
            await Seed(2026, new EsefPerShareReport().PerShare(Eps, 2024, "2.290,5").Build(Lei))
        );

        await Extract(inline);

        (await Stored(inline)).Should().BeEmpty();
        (await Stored(json)).Should().BeEmpty();
    }

    // A JSON report without an inline copy, against a report that states the figure smaller.
    [Theory]
    // ASR: 6,560,000 against 6.56 euros.
    [InlineData("6560000", "6,56", null, null, "6.56")]
    // At a thousand the two reports must also count the same shares.
    [InlineData("1470", "1,47", 58_000_000L, "58.000.000", "1.47")]
    // No count says whether the shares were consolidated in between, and no split is stored: hidden.
    [InlineData("1470", "1,47", null, null, null)]
    // The other report prints thousands of euros and leaves the scale out; the JSON figure is right.
    [InlineData("1.17", "0,00117", null, null, "1.17")]
    // Nothing contradicts it.
    [InlineData("1470", "1,60", null, null, "1470")]
    public async Task Extract_JsonReportWithoutAnInlineCopy_IsJudgedAgainstTheOtherReport(
        string value,
        string other,
        long? shares,
        string otherShares,
        string expected
    )
    {
        var report = new EsefPerShareReport().PerShare(Eps, 2024, other);
        if (otherShares != null)
            report.Shares(EsefPerShareReport.WeightedShares, 2024, otherShares);
        await Extract(await Seed(2024, report.Build(Lei)));
        var json = await Seed(2025, Json(2024, value, shares), XbrlType.JsonXbrl);

        await Extract(json);

        (await Stored(json))
            .Should()
            .BeEquivalentTo(
                expected == null ? Array.Empty<(int, decimal)>() : [(2024, decimal.Parse(expected))]
            );
    }

    // The other report states 2024 only, and the JSON report shows no scale for 2025.
    [Theory]
    // Nothing proves either year.
    [InlineData("1470", "2290", null, null, null, null, null)]
    // The count proves only 2024. Neither 2,290 nor a possibly correct 60 has proof.
    [InlineData("1470", "2290", 58_000_000L, "58.000.000", null, "1.47", null)]
    [InlineData("1470", "60", 58_000_000L, "58.000.000", null, "1.47", null)]
    // The report's own profit and share count prove 2024.
    [InlineData("1470", "2290", 58_000_000L, null, 85_260_000L, "1.47", null)]
    // Only 2024 is a thousand times too large.
    [InlineData("1470", "2.29", null, null, null, null, "2.29")]
    public async Task Extract_JsonReportContradictedForOneYear_JudgesTheOtherYearToo(
        string value,
        string otherYear,
        long? shares,
        string otherShares,
        long? profit,
        string expected,
        string expectedOtherYear
    )
    {
        var report = Right();
        if (otherShares != null)
            report.Shares(EsefPerShareReport.WeightedShares, 2024, otherShares);
        await Extract(await Seed(2024, report.Build(Lei)));
        var json = await Seed(
            2025,
            Json(2024, value, shares, profit, secondYear: (2025, otherYear)),
            XbrlType.JsonXbrl
        );

        await Extract(json);
        await Extract(json);

        (await Stored(json))
            .Should()
            .BeEquivalentTo(
                new[] { (2024, expected), (2025, expectedOtherYear) }
                    .Where(year => year.Item2 != null)
                    .Select(year =>
                        (year.Item1, decimal.Parse(year.Item2, CultureInfo.InvariantCulture))
                    )
            );
    }

    // A confirmation applies only to the period it states. Losing a sibling is no confirmation.
    [Fact]
    public async Task Extract_JsonYearWithheldWithItsSibling_OnlyTheConfirmedYearReturns()
    {
        await Extract(await Seed(2024, Right().Build(Lei)));
        var json = await Seed(
            2025,
            Json(2024, "1470.5", secondYear: (2025, "2290")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await Stamp(json);
        (await Stored(json)).Should().BeEmpty();

        await Extract(
            await Seed(
                2026,
                new EsefPerShareReport().PerShare(Eps, 2024, "1.470,5", decimals: 1).Build(Lei)
            )
        );

        (await Stored(json)).Should().Equal((2024, 1470.5m));
        (await Ledger())
            .Should()
            .Equal((2025, 2290m, nameof(PerShareScaleRule.UnprovenPerShareScale)));
    }

    [Fact]
    public async Task Extract_JsonCentsBlockedByItsPair_StaysWithheldAcrossSettlement()
    {
        await Extract(
            await Seed(
                2026,
                new EsefPerShareReport()
                    .PerShare(Eps, 2024, "61,08")
                    .PerShare(Eps, 2025, "1,47")
                    .Build(Lei)
            )
        );
        var report = JsonNode.Parse(Json(2024, "6108", 100_000_000, 6_108_000_000, (2025, "1470")));
        var diluted = report["facts"]["f1"].DeepClone();
        diluted["dimensions"]["concept"] = $"ifrs-full:{EsefPerShareReport.DilutedEps}";
        diluted["value"] = "6100";
        report["facts"]["diluted"] = diluted;
        var json = await Seed(2025, report.ToJsonString(), XbrlType.JsonXbrl);

        await Extract(json);
        await Stamp(json);
        var other = await Seed(
            2024,
            new EsefPerShareReport().PerShare(Eps, 2023, "3,12").Build(Lei)
        );
        await Extract(other);
        await Extract(other);

        (await Stored(json)).Should().BeEmpty();
        (await Stored(json, EsefPerShareReport.DilutedEps)).Should().Equal((2024, 6100m));
        (await Ledger()).Should().HaveCount(2);
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
    }

    [Fact]
    public async Task Extract_JsonCorrectedYearRemainsContextForAWithheldYear()
    {
        await Extract(
            await Seed(
                2024,
                Right().Shares(EsefPerShareReport.WeightedShares, 2024, "58.000.000").Build(Lei)
            )
        );
        var json = await Seed(
            2025,
            Json(2024, "1470", 58_000_000, secondYear: (2025, "2290")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await Stamp(json);
        var other = await Seed(
            2026,
            new EsefPerShareReport().PerShare(Eps, 2026, "3,12").Build(Lei)
        );
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await Extract(other);
            (await Stored(json)).Should().Equal((2024, 1.47m));
            (await Ledger())
                .Should()
                .BeEquivalentTo([
                    (2024, 1470m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
                    (2025, 2290m, nameof(PerShareScaleRule.UnprovenPerShareScale)),
                ]);
        }

        // The second period now has a contradiction of its own. No count proves a divisor.
        await Extract(
            await Seed(
                2026,
                new EsefPerShareReport().PerShare(Eps, 2025, "2,29").Build(Lei),
                edition: 1
            )
        );
        (await Stored(json)).Should().Equal((2024, 1.47m));
        await Extract(
            await Seed(
                2026,
                new EsefPerShareReport().PerShare(Eps, 2025, "2.290,0", decimals: 1).Build(Lei),
                edition: 2
            )
        );
        (await Stored(json)).Should().BeEquivalentTo([(2024, 1.47m), (2025, 2290m)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_JsonOldProduct_NeedsTheCorrectedYearsLiveComparison(bool lost)
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Extract(right);
        var json = await Seed(
            2025,
            Json(2024, "1470000", secondYear: (2025, "2290000")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await Stamp(json);
        // An older judgment saved the product but had no rule to use it for this year.
        var row = await DbContext
            .Set<FinancialFactRefusal>()
            .SingleAsync(r => r.DocumentId == json.Id && r.PeriodEnd.Year == 2025);
        row.Evidence = """
            {"fault":"UnscaledCopy","scale":6,"proof":"None","ownRatio":1000000}
            """;
        await DbContext.SaveChangesAsync();
        if (lost)
            await DbContext
                .Set<FinancialFact>()
                .Where(f => f.DocumentId == right.Id)
                .ExecuteDeleteAsync();
        var other = await Seed(
            2026,
            new EsefPerShareReport().PerShare(Eps, 2026, "3,12").Build(Lei)
        );

        await Extract(other);
        await Extract(other);

        (await Stored(json))
            .Should()
            .BeEquivalentTo(lost ? [(2024, 1.47m)] : new[] { (2024, 1.47m), (2025, 2.29m) });
        var result = await DbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .SingleAsync(r => r.DocumentId == json.Id && r.PeriodEnd.Year == 2025);
        result.Value.Should().Be(2_290_000m);
        using var evidence = JsonDocument.Parse(result.Evidence);
        evidence
            .RootElement.GetProperty("proof")
            .GetString()
            .Should()
            .Be(lost ? "None" : "OwnProduct");
        if (!lost)
            evidence.RootElement.GetProperty("against").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Extract_JsonConflictingEvidence_WaitsForOneProofInThePeriod()
    {
        await Extract(await Seed(2024, Right().Build(Lei)));
        var json = await Seed(
            2025,
            Json(2025, "3120000", 58_000_000, secondYear: (2024, "1470")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await Stamp(json);
        var first = await Seed(2026, Right().Build(Lei));
        var second = await Seed(2026, Right().Build(Lei), edition: 1);
        await Store(first, 2025, 3120m, FinancialFactSource.FilingXbrl);
        await Store(
            first,
            2025,
            58_000_000m,
            FinancialFactSource.FilingXbrl,
            EsefPerShareReport.WeightedShares,
            "shares"
        );
        await Store(second, 2025, 3.12m, FinancialFactSource.FilingXbrl);

        await Extract(first);
        (await Stored(json)).Should().BeEmpty();

        await DbContext
            .Set<FinancialFact>()
            .Where(f => f.DocumentId == first.Id && f.PeriodEnd.Year == 2025)
            .ExecuteDeleteAsync();
        await Extract(second);
        await Extract(second);

        (await Stored(json)).Should().Equal((2025, 3.12m));
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2024, 1470m, nameof(PerShareScaleRule.UnprovenPerShareScale)),
                (2025, 3_120_000m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
            ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_JsonOldAmbiguousOrLostEvidence_CannotReleaseOrProveItself(bool lost)
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Extract(right);
        var json = await Seed(
            2025,
            Json(2024, "1470", secondYear: (2025, "3120000")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await Stamp(json);
        var rows = await DbContext.Set<FinancialFactRefusal>().ToListAsync();
        foreach (var row in rows)
        {
            row.Evidence = """
                {"fault":"UnscaledCopy","proof":"None","product":"Silent"}
                """;
            row.EvaluatorVersion = 2;
        }
        await DbContext.SaveChangesAsync();
        if (lost)
            await DbContext
                .Set<FinancialFact>()
                .Where(f => f.DocumentId == right.Id)
                .ExecuteDeleteAsync();
        var other = await Seed(
            2026,
            new EsefPerShareReport().PerShare(Eps, 2026, "3,12").Build(Lei)
        );

        await Extract(other);
        await Extract(other);
        await Extract(json);

        (await Stored(json)).Should().BeEmpty();
        (await Ledger()).Should().HaveCount(2);
    }

    // Iberpapel's 3,841-style figure stays as filed when it comes alone. The report that contradicts it sends it back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_FourDigitFigureAnotherReportStatesSmaller_IsCorrectedInEitherOrder(
        bool groupedFirst
    )
    {
        var grouped = await Seed(
            2022,
            new EsefPerShareReport().DotDecimal(Eps, 2022, "1,470").Build(Lei)
        );
        var right = await Seed(
            2023,
            new EsefPerShareReport().PerShare(Eps, 2022, "1,470").Build(Lei)
        );
        foreach (var document in groupedFirst ? [grouped, right] : new[] { right, grouped })
        {
            await Extract(document);
            document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
            await DbContext.SaveChangesAsync();
        }

        if (groupedFirst)
        {
            (await Stored(grouped)).Should().BeEquivalentTo([(2022, 1470m)]);
            (await ReadVersion(grouped)).Should().Be(0);
            await Extract(grouped);
        }

        (await Stored(grouped)).Should().BeEquivalentTo([(2022, 1.47m)]);
        (await ReadVersion(right)).Should().Be(XbrlFactExtractionService.CurrentVersion);
    }

    // The worker restarts with every release. Stopped right after it stored the smaller figure, the next read finds
    // nothing new in this report, so the other one must have been sent back by then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_WorkerStoppedOnceTheSmallerFigureIsStored_HasSentTheLargerReportBack(
        bool anEarlierReadStoredIt
    )
    {
        var grouped = await Seed(
            2022,
            new EsefPerShareReport().DotDecimal(Eps, 2022, "1,470").Build(Lei)
        );
        var right = await Seed(
            2023,
            new EsefPerShareReport().DotDecimal(Eps, 2022, "1,47").Build(Lei)
        );
        await Extract(grouped);
        grouped.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync();
        if (anEarlierReadStoredIt)
            await Store(right, 2022, 147m, FinancialFactSource.FilingXbrl);

        var stopped = () => Extract(right, new StopAfterStoringAFigure());
        await stopped.Should().ThrowAsync<OperationCanceledException>();

        (await Stored(right)).Should().BeEquivalentTo([(2022, 1.47m)]);
        (await ReadVersion(grouped)).Should().Be(0);
        await Extract(right);
        await Extract(grouped);
        (await Stored(grouped)).Should().BeEquivalentTo([(2022, 1.47m)]);
    }

    // Lets the command that stores or corrects a figure through and stops at the next one.
    private sealed class StopAfterStoringAFigure : DbCommandInterceptor
    {
        private bool _isStored;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Stop();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            _isStored |= result > 0 && command.CommandText.Contains("\"FinancialFact\"");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Stop();
            return ValueTask.FromResult(result);
        }

        private void Stop()
        {
            if (_isStored)
                throw new OperationCanceledException("The worker stops here.");
        }
    }

    // A stored consolidation leaves both reports a figure a thousand times the other's. Each would send the other back on
    // every read if a figure it already stored counted again.
    [Fact]
    public async Task Extract_TwoReportsEachAThousandTimesTheOthersFigure_DoNotSendEachOtherBackForEver()
    {
        const string dividend = EsefPerShareReport.Dividend;
        var first = await Seed(
            2022,
            new EsefPerShareReport()
                .DotDecimal(Eps, 2022, "1,470")
                .PerShare(dividend, 2022, "2,350")
                .Build(Lei)
        );
        var second = await Seed(
            2023,
            new EsefPerShareReport()
                .PerShare(Eps, 2022, "1,470")
                .DotDecimal(dividend, 2022, "2,350")
                .Build(Lei)
        );
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EffectiveDate = new DateOnly(2023, 2, 5),
                Numerator = 1,
                Denominator = 1000,
            }
        );
        await DbContext.SaveChangesAsync();
        foreach (var document in new[] { first, second })
        {
            await Extract(document);
            document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
            await DbContext.SaveChangesAsync();
        }
        (await ReadVersion(first)).Should().Be(0);

        await Extract(first);

        (await ReadVersion(second)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Ledger()).Should().BeEmpty();
    }

    // The unit decides which lines are judged: a dividend paid and a discontinued operation's EPS are per share too.
    [Theory]
    [InlineData("DividendsPaidOrdinarySharesPerShare")]
    [InlineData("BasicEarningsLossPerShareFromDiscontinuedOperations")]
    public async Task Extract_AnyLineInMoneyPerShare_IsJudged(string tag)
    {
        var scaled = await Seed(
            2025,
            new EsefPerShareReport().PerShare(tag, 2024, "24,00", scale: 6).Build(Lei)
        );
        await Extract(scaled);
        (await Stored(scaled, tag)).Should().BeEmpty();

        await Extract(
            await Seed(2024, new EsefPerShareReport().PerShare(tag, 2024, "24,00").Build(Lei))
        );

        (await Stored(scaled, tag)).Should().BeEquivalentTo([(2024, 24m)]);
    }

    // An earlier read made 123,456 of a text that fits its format in no single way. The report gives no fact for it
    // now, so the row goes, unless another copy of the figure in the report was read.
    [Theory]
    [InlineData(false, "123456", false)]
    [InlineData(true, "123456", true)]
    // Not what that read made of the text.
    [InlineData(false, "1234.56", true)]
    public async Task Extract_StoredFigureWhoseTextIsNowRefused_IsWithdrawn(
        bool otherCopy,
        string stored,
        bool kept
    )
    {
        var page = new EsefPerShareReport().DotDecimal(Eps, 2025, "1,234,56");
        if (otherCopy)
            page.DotDecimal(Eps, 2025, "123,456");
        var report = await Seed(2025, page.Build(Lei));
        await StoreConcept();
        await Store(report, 2025, decimal.Parse(stored), FinancialFactSource.CompanyFacts);

        await Extract(report);
        // Neither ledger gate restores it.
        await Extract(
            await Seed(
                2024,
                Right().Money(EsefPerShareReport.OwnersProfit, 2024, "90.000", scale: 3).Build(Lei)
            )
        );

        (await Stored(report))
            .Should()
            .BeEquivalentTo(kept ? [(2025, decimal.Parse(stored))] : Array.Empty<(int, decimal)>());
        (await Ledger())
            .Should()
            .BeEquivalentTo(
                kept
                    ? Array.Empty<(int, decimal, string)>()
                    : [(2025, 123456m, nameof(UnreadableFigureRule.UnreadableFigure))]
            );
    }

    // The balance-sheet gate shares the ledger and restores what its own rules no longer refuse.
    [Fact]
    public async Task Extract_AnotherReportOfTheIssuer_DoesNotRestoreAWithheldFigure()
    {
        var scaled = await Seed(2025, Scaled().Build(Lei));
        await Extract(scaled);
        var other = await Seed(
            2023,
            new EsefPerShareReport()
                .PerShare(Eps, 2023, "1,10")
                .Money(EsefPerShareReport.OwnersProfit, 2023, "90.000", scale: 3)
                .Build(Lei)
        );

        await Extract(other);

        (await Stored(scaled)).Should().BeEmpty();
        (await Ledger()).Should().HaveCount(2);
    }

    // LU-VE's FY2025 report files both years with a scale of 3; its FY2024 report states 1.55, so 2024 is proven and
    // 2025, which no other report states, follows as the same line filed the same way.
    [Fact]
    public async Task Extract_LuVe2025_CorrectsBothYearsFromTheOneItsPriorReportStates()
    {
        const string lei = "815600E90F75EE920594";
        var prior = await Seed(
            2024,
            new EsefPerShareReport().PerShare(Eps, 2024, "1,55").Build(lei),
            lei: lei
        );
        await Extract(prior);
        var report = await Seed(2025, await Excerpt("luve-2025-per-share-excerpt.xhtml"), lei: lei);

        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2025, 1.72m), (2024, 1.55m)]);
        // Nothing proves the diluted line, which the prior report here does not state.
        (await Stored(report, EsefPerShareReport.DilutedEps))
            .Should()
            .BeEmpty();
    }

    // GVS's FY2021 report prints its EPS in thousands of euros, 0,00039 with a scale of 3: right as filed.
    [Fact]
    public async Task Extract_Gvs2021_KeepsAFigurePrintedInTheScaleItIsFiledWith()
    {
        var report = await Seed(
            2021,
            await Excerpt("gvs-2021-per-share-excerpt.xhtml"),
            lei: "81560013EACB40B52D17"
        );

        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2021, 0.39m), (2020, 0.57m)]);
        (await Stored(report, EsefPerShareReport.DilutedEps))
            .Should()
            .BeEquivalentTo([(2021, 0.39m), (2020, 0.56m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // Maurel & Prom prints its EPS in thousands of dollars (0,00117). Its xBRL-JSON copy states the right 1.17 and no
    // scale, and stays as filed even beside a report that leaves the scale out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_MaurelProm2024Json_KeepsTheRightFigures(bool besideUnscaledReport)
    {
        const string lei = "969500ZTYI9C1C594X25";
        if (besideUnscaledReport)
            await Extract(
                await Seed(
                    2025,
                    new EsefPerShareReport()
                        .PerShare(Eps, 2024, "0,00117")
                        .PerShare(Eps, 2023, "0,00106")
                        .Build(lei, "USD"),
                    lei: lei
                )
            );
        var json = await Seed(
            2024,
            await Excerpt("maurel-prom-2024-per-share-excerpt.json"),
            XbrlType.JsonXbrl,
            lei
        );

        await Extract(json);

        (await Stored(json)).Should().BeEquivalentTo([(2024, 1.17m), (2023, 1.06m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // Martela's FY2020 report files 1,16 as dot-decimal; the read before this one stored 116.
    [Fact]
    public async Task Extract_Martela2020_ReplacesTheWholeNumberAnEarlierReadStored()
    {
        var report = await Seed(
            2020,
            await Excerpt("martela-2020-per-share-excerpt.xhtml"),
            lei: "743700M4EIEVD61PNN55"
        );
        await StoreConcept();
        await Store(report, 2020, -116m, FinancialFactSource.CompanyFacts);

        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2020, -1.16m), (2019, -0.61m)]);
        (await Facts(report)).Should().OnlyContain(fact => fact.Decimals == 2);
        (await Stored(report, EsefPerShareReport.OwnersProfit))
            .Should()
            .BeEquivalentTo([(2020, -4_806_000m), (2019, -2_541_000m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // BioArctic's FY2024 report has both faults: 2,60 as dot-decimal with a scale of 3 was stored as 260,000. The
    // separator has one reading; the scale waits for a report that states the figure.
    [Fact]
    public async Task Extract_BioArctic2024_WithholdsItUntilAnotherReportProvesTheScale()
    {
        const string eps = "BasicEarningsLossPerShareFromContinuingOperations";
        var report = await Seed(
            2024,
            await Excerpt("bioarctic-2024-per-share-excerpt.xhtml"),
            lei: "549300Y0OI2WVUNHLC33"
        );
        await StoreConcept(eps);
        await Store(report, 2023, 260_000m, FinancialFactSource.CompanyFacts, eps, "SEK/shares");

        await Extract(report);

        (await Stored(report, eps)).Should().BeEmpty();

        await Extract(
            await Seed(
                2023,
                new EsefPerShareReport()
                    .PerShare(eps, 2023, "2,60")
                    .Build("549300Y0OI2WVUNHLC33", "SEK")
            )
        );

        (await Stored(report, eps)).Should().BeEquivalentTo([(2024, -2.00m), (2023, 2.60m)]);
    }

    // The English edition of Revenio's FY2022 report files 0,818 as dot-decimal; the Finnish one files it right.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_Revenio2022_TheOtherLanguageProvesTheFigure(bool englishFirst)
    {
        const string lei = "743700I27E0FWSXLKK04";
        var english = await Seed(
            2022,
            await Excerpt("revenio-2022-en-per-share-excerpt.xhtml"),
            lei: lei
        );
        var finnish = await Seed(
            2022,
            await Excerpt("revenio-2022-fi-per-share-excerpt.xhtml"),
            lei: lei,
            edition: 1
        );

        foreach (var document in englishFirst ? [english, finnish] : new[] { finnish, english })
            await Extract(document);

        (await Stored(english)).Should().BeEquivalentTo([(2022, 0.818m), (2021, 0.652m)]);
        (await Stored(finnish)).Should().BeEquivalentTo([(2022, 0.818m), (2021, 0.652m)]);
    }

    // The English edition tags only basic EPS, already scaled into dollars. The Polish
    // edition prints cents on each line and tags both years without that scale.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_PolishCents_StoresBothLinesOnceInEitherOrder(bool polishFirst)
    {
        const string lei = "213800EHCGNYSCN9T108";
        var polish = await Seed(
            2026,
            await Excerpt("greenx-2026-pl-per-share-excerpt.xhtml"),
            lei: lei
        );
        var english = await Seed(
            2026,
            await Excerpt("greenx-2026-en-per-share-excerpt.xhtml"),
            lei: lei,
            edition: 1
        );
        foreach (var report in polishFirst ? [polish, english] : new[] { english, polish })
        {
            await Extract(report);
            await Stamp(report);
        }

        if (polishFirst)
        {
            (await ReadVersion(polish)).Should().Be(0);
            (await Due()).Should().Equal(polish.Id);
            await Extract(polish);
            await Stamp(polish);
        }

        (await Stored(english)).Should().BeEquivalentTo([(2026, -0.041m), (2025, -0.0214m)]);
        (await Stored(polish)).Should().BeEquivalentTo([(2026, -0.041m), (2025, -0.0214m)]);
        (await Stored(polish, EsefPerShareReport.DilutedEps))
            .Should()
            .BeEquivalentTo([(2026, -0.041m), (2025, -0.0214m)]);
        var rows = await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync();
        rows.Should().HaveCount(4);
        foreach (var row in rows)
        {
            row.DocumentId.Should().Be(polish.Id);
            row.Value.Should().Be(row.PeriodEnd.Year == 2026 ? -4.10m : -2.14m);
            row.EvaluatorVersion.Should().Be(PerShareScale.Version);
            using var json = JsonDocument.Parse(row.Evidence);
            var proof = json.RootElement;
            proof.GetProperty("printedUnit").GetString().Should().Be("Minor");
            var against = proof.GetProperty("against").EnumerateArray().ToList();
            var unit = proof.GetProperty("unitProof").GetString();
            if (proof.GetProperty("tag").GetString() == Eps)
            {
                unit.Should().Be(nameof(PerShareUnitProof.OtherFilingAndPrintedUnit));
                var witness = against.Single();
                witness.GetProperty("accession").GetString().Should().Be(english.AccessionNumber);
                witness.GetProperty("value").GetDecimal().Should().Be(row.Value / 100);
            }
            else
            {
                unit.Should().Be(nameof(PerShareUnitProof.PairedLine));
                against.Should().BeEmpty();
            }
        }

        // Even a fresh scan with the old stamp finds nothing left to rewrite.
        polish.XbrlFactsVersion = XbrlFactExtractionService.FirstMinorUnitReplayVersion;
        await DbContext.SaveChangesAsync();
        (await Due()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Podstawowa", false)]
    [InlineData("Rozwodniona", false)]
    [InlineData(null, true)]
    public async Task Extract_OneUnprovenRowOrAnInterveningSplit_LeavesBothAsFiled(
        string unproven,
        bool split
    )
    {
        const string lei = "213800EHCGNYSCN9T108";
        var page = await Excerpt("greenx-2026-pl-per-share-excerpt.xhtml");
        if (unproven != null)
            page = page.Replace(unproven, "Skorygowana " + unproven);
        var polish = await Seed(2026, page, lei: lei);
        var english = await Seed(
            2026,
            await Excerpt("greenx-2026-en-per-share-excerpt.xhtml"),
            lei: lei,
            edition: 1
        );
        if (split)
        {
            DbContext.Add(
                new StockSplit
                {
                    EquityIssuerId = _issuer.Id,
                    EffectiveDate = new DateOnly(2026, 8, 1),
                    Numerator = 1,
                    Denominator = 100,
                }
            );
            await DbContext.SaveChangesAsync();
        }

        await Extract(english);
        await Extract(polish);

        (await Stored(polish)).Should().BeEquivalentTo([(2026, -4.10m), (2025, -2.14m)]);
        (await Stored(polish, EsefPerShareReport.DilutedEps))
            .Should()
            .BeEquivalentTo([(2026, -4.10m), (2025, -2.14m)]);
        (await Ledger()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(22, XbrlType.JsonXbrl, "GBP/shares", EsefPerShareReport.Dividend, true)]
    [InlineData(23, XbrlType.JsonXbrl, "EUR/shares", Eps, false)]
    [InlineData(23, XbrlType.InlineIxbrl, "EUR/shares", EsefPerShareReport.Dividend, false)]
    [InlineData(23, XbrlType.InlineIxbrl, "PLN/shares", Eps, false)]
    [InlineData(23, XbrlType.InlineIxbrl, "AUD/shares", Eps, true)]
    [InlineData(23, XbrlType.InlineIxbrl, "EUR/shares", EsefPerShareReport.DilutedEps, true)]
    [InlineData(23, XbrlType.InlineIxbrl, "USD/shares", Eps, true)]
    [InlineData(24, XbrlType.InlineIxbrl, "AUD/shares", Eps, false)]
    public async Task Replay_HundredfoldDifference_OnlyReopensAffectedReports(
        int version,
        XbrlType type,
        string unit,
        string tag,
        bool due
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        var larger = await Seed(2025, Scaled().Build(Lei), type);
        larger.XbrlFactsVersion = version;
        larger.XbrlFactsAttemptVersion = 23;
        larger.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        await StoreConcept(tag);
        await Store(right, 2024, -0.0214m, FinancialFactSource.FilingXbrl, tag, unit);
        await Store(larger, 2024, -2.14m, FinancialFactSource.FilingXbrl, tag, unit);

        (await Due()).Should().Equal(due ? [larger.Id] : []);

        if (!due)
            return;
        XbrlFactExtractionService
            .BeginAttempt(
                larger,
                larger.XbrlCalendarEvidenceFingerprint,
                await Entitlements(DbContext).Read(larger.Id, CancellationToken.None)
            )
            .Should()
            .BeTrue();
        larger.XbrlFactsAttempts.Should().Be(0);
        larger.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        await DbContext.SaveChangesAsync();
        (await Due()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("-0.0215", "AUD/shares", false)]
    [InlineData("0.0214", "AUD/shares", false)]
    [InlineData("-0.0214", "USD/shares", false)]
    [InlineData("-0.0214", "AUD/shares", true)]
    public async Task Replay_NoExactUnqualifiedWitness_SkipsTheReport(
        string other,
        string unit,
        bool qualified
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        var larger = await Seed(2025, Scaled().Build(Lei));
        larger.XbrlFactsVersion = XbrlFactExtractionService.FirstMinorUnitReplayVersion;
        await StoreConcept();
        await Store(right, 2024, decimal.Parse(other), FinancialFactSource.FilingXbrl, unit: unit);
        await Store(larger, 2024, -2.14m, FinancialFactSource.FilingXbrl, unit: "AUD/shares");
        if (qualified)
        {
            var witness = await DbContext
                .Set<FinancialFact>()
                .SingleAsync(fact => fact.DocumentId == right.Id);
            witness.DimensionsKey = "segment";
            await DbContext.SaveChangesAsync();
        }

        (await Due()).Should().BeEmpty();
    }

    // Zotefoams' FY2020 report files 14.87 pence under a unit of pounds, and its FY2021 report the same figure as 0.1487.
    // The page of the first has to be read again for it. Nothing states 2019 in pounds, so that year stays as filed. The
    // second report is built here from the two figures it really states.
    [Fact]
    public async Task Extract_Zotefoams2020_IsStoredInPoundsOnceTheNextReportStatesThem()
    {
        const string lei = "213800B6P256B5XN8D32";
        const string diluted = EsefPerShareReport.DilutedEps;
        var report = await Seed(
            2020,
            await Excerpt("zotefoams-2020-per-share-excerpt.xhtml"),
            lei: lei
        );
        await Extract(report);
        await Stamp(report);

        (await Stored(report)).Should().BeEquivalentTo([(2020, 14.87m), (2019, 17.10m)]);

        await Extract(
            await Seed(
                2021,
                new EsefPerShareReport()
                    .PerShare(Eps, 2020, "0,1487", decimals: 4)
                    .PerShare(diluted, 2020, "0,1463", decimals: 4)
                    .Build(lei, "GBP"),
                lei: lei
            )
        );
        (await Due()).Should().Equal(report.Id);
        (await ReadVersion(report)).Should().Be(0);
        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2020, 0.1487m), (2019, 17.10m)]);
        (await Stored(report, diluted)).Should().BeEquivalentTo([(2020, 0.1463m), (2019, 16.84m)]);
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2020, 14.87m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
                (2020, 14.63m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
            ]);
    }

    // LSL's FY2024 report files 16.9 and 16.8 pence. The next one states 0.170 and 0.168, so only the diluted figure has its
    // exact digits, and basic goes with it. For 2023 it files 36.9 and 36.6 where the report before states losses of 0.369
    // and 0.366: another sign is another figure. Both other reports are built here from the figures they really state.
    [Fact]
    public async Task Extract_Lsl2024_CorrectsBasicWithDilutedAndLeavesTheYearOfAnotherSign()
    {
        const string lei = "213800T4VM5VR3C7S706";
        const string diluted = EsefPerShareReport.DilutedEps;
        await Extract(
            await Seed(
                2023,
                new EsefPerShareReport()
                    .PerShare(Eps, 2023, "-0,369", decimals: 3)
                    .PerShare(diluted, 2023, "-0,366", decimals: 3)
                    .Build(lei, "GBP"),
                lei: lei
            )
        );
        await Extract(
            await Seed(
                2025,
                new EsefPerShareReport()
                    .PerShare(Eps, 2024, "0,170", decimals: 3)
                    .PerShare(diluted, 2024, "0,168", decimals: 3)
                    .Build(lei, "GBP"),
                lei: lei
            )
        );
        var report = await Seed(2024, await Excerpt("lsl-2024-per-share-excerpt.xhtml"), lei: lei);

        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2024, 0.169m), (2023, 36.9m)]);
        (await Stored(report, diluted)).Should().BeEquivalentTo([(2024, 0.168m), (2023, 36.6m)]);
    }

    // Akzo Nobel's page says euros: 4.48 is right, whatever another report files as 0.0448. The other report is built here.
    [Fact]
    public async Task Extract_AkzoNobel2021_KeepsTheFigureItsPagePrintsInEuros()
    {
        const string lei = "724500XYIJUGXAA5QD70";
        await Extract(
            await Seed(
                2022,
                new EsefPerShareReport().PerShare(Eps, 2021, "0,0448", decimals: 4).Build(lei),
                lei: lei
            )
        );
        var report = await Seed(2021, await Excerpt("akzo-2021-per-share-excerpt.xhtml"), lei: lei);

        await Extract(report);

        (await Stored(report)).Select(fact => fact.Item2).Should().BeEquivalentTo([3.29m, 4.48m]);
        (await Ledger()).Should().BeEmpty();
    }

    // Both proofs hold: another report states a hundredth, and so do this one's profit and share count. Only the euros its
    // page prints keep the figure.
    [Theory]
    [InlineData("Earnings per share (€)", "4.48")]
    [InlineData("Earnings per share", "0.0448")]
    public async Task Extract_BothProofsAgainstAFigurePrintedInTheMainUnit_KeepIt(
        string heading,
        string expected
    )
    {
        await Extract(
            await Seed(
                2022,
                new EsefPerShareReport().PerShare(Eps, 2021, "0,0448", decimals: 4).Build(Lei)
            )
        );
        var report = await Seed(
            2021,
            new EsefPerShareReport()
                .Money(EsefPerShareReport.OwnersProfit, 2021, "4.480.000")
                .Shares(EsefPerShareReport.WeightedShares, 2021, "100.000.000")
                .Text(heading)
                .PerShare(Eps, 2021, "4,48")
                .Build(Lei)
        );

        await Extract(report);

        (await Stored(report))
            .Should()
            .BeEquivalentTo([(2021, decimal.Parse(expected, CultureInfo.InvariantCulture))]);
    }

    // Berkeley prints pence and tags them with a scale of -2, which already makes them pounds. The smaller figure is then
    // the wrong one, filed with the same scale on a page in pounds, as Randstad does in euros.
    [Theory]
    [InlineData("Earnings per share (pence)")]
    [InlineData("Earnings per share")]
    public async Task Extract_PenceTheTagAlreadyTurnsIntoPounds_StayAsFiled(string heading)
    {
        var right = await Seed(
            2022,
            new EsefPerShareReport()
                .Text(heading)
                .PerShare(Eps, 2022, "36,9", scale: -2, decimals: 3)
                .Build(Lei, "GBP")
        );
        var small = await Seed(
            2023,
            new EsefPerShareReport()
                .Text("Earnings per share (GBP)")
                .PerShare(Eps, 2022, "0,369", scale: -2, decimals: 3)
                .Build(Lei, "GBP")
        );
        await Extract(right);
        await Stamp(right);
        await Extract(small);
        await Extract(right);

        (await Stored(right)).Should().BeEquivalentTo([(2022, 0.369m)]);
        (await Ledger()).Should().BeEmpty();
    }

    // Thungela's FY2022 JSON report files 6,108 rand for a year its FY2021 report states as 61.08. A JSON report has its own
    // verdict then, which no inline copy gave it, and reading any other report of the company must leave it alone.
    [Fact]
    public async Task Extract_JsonFigureCorrectedForItsUnit_StaysSoWhenAnotherReportIsRead()
    {
        await Extract(
            await Seed(2021, new EsefPerShareReport().PerShare(Eps, 2021, "61,08").Build(Lei))
        );
        var json = await Seed(
            2022,
            Json(2021, "6108", shares: 100_000_000, profit: 6_108_000_000),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        (await Stored(json)).Should().BeEquivalentTo([(2021, 61.08m)]);

        await Extract(
            await Seed(2023, new EsefPerShareReport().PerShare(Eps, 2023, "1,11").Build(Lei))
        );

        (await Stored(json)).Should().BeEquivalentTo([(2021, 61.08m)]);
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().SingleAsync())
            .Evidence.Should()
            .Contain(nameof(PerShareUnitProof.OtherFilingAndOwnProduct));
    }

    // Vistry's FY2021 report files 114.6 pence, and its FY2022 report the same figure at a scale of thousands. The first
    // proves the scale, not the unit. No report of Vistry states 1.146; that one is invented here. It sends both back, and
    // what the first one filed in pence still proves the scale once it is stored in pounds itself.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_FigureInPenceAtAWrongScale_IsStoredInPoundsOnlyOnceAReportStatesThem(
        bool scaledIsReadFirst
    )
    {
        EsefPerShareReport InPence(int? scale) =>
            new EsefPerShareReport()
                .Text("Earnings per share (pence)")
                .PerShare(Eps, 2021, "114,6", scale, decimals: null);
        var first = await Seed(2021, InPence(null).Build(Lei));
        var scaled = await Seed(2022, InPence(3).Build(Lei));
        Document[] order = scaledIsReadFirst ? [scaled, first] : [first, scaled];
        foreach (var report in order)
        {
            await Extract(report);
            await Stamp(report);
        }
        if (scaledIsReadFirst)
        {
            // Withheld until its own page is read again, where basic and diluted can be settled together.
            (await Stored(scaled))
                .Should()
                .BeEmpty();
            (await ReadVersion(scaled)).Should().Be(0);
            await Extract(scaled);
            await Stamp(scaled);
        }

        (await Stored(scaled)).Should().BeEquivalentTo([(2021, 114.6m)]);
        (await Stored(first)).Should().BeEquivalentTo([(2021, 114.6m)]);

        await Extract(
            await Seed(
                2023,
                new EsefPerShareReport().PerShare(Eps, 2021, "1,146", decimals: 3).Build(Lei)
            )
        );
        (await ReadVersion(scaled)).Should().Be(0);
        (await ReadVersion(first)).Should().Be(0);
        foreach (var report in order)
            await Extract(report);

        (await Stored(scaled)).Should().BeEquivalentTo([(2021, 1.146m)]);
        (await Stored(first)).Should().BeEquivalentTo([(2021, 1.146m)]);
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2021, 114_600m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
                (2021, 114.6m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
            ]);
    }

    // The basic figure is withheld for its scale while the diluted one is stored in pounds. Storing it at 114.6 as soon as
    // its scale is proven would put pence beside pounds, so it waits for its page to be read again. Where that page prints
    // no unit with it, both end as filed.
    [Theory]
    [InlineData("Basic (pence)", "1.146", "1.141")]
    [InlineData("Basic", "114.6", "114.1")]
    public async Task Extract_WithheldFigureInPence_IsSettledOnlyTogetherWithTheOtherLine(
        string label,
        string expectedBasic,
        string expectedDiluted
    )
    {
        const string diluted = EsefPerShareReport.DilutedEps;
        await Extract(
            await Seed(
                2023,
                new EsefPerShareReport().PerShare(diluted, 2021, "1,141", decimals: 3).Build(Lei)
            )
        );
        var report = await Seed(
            2022,
            new EsefPerShareReport()
                .Text(label)
                .PerShare(Eps, 2021, "114,6", scale: 3, decimals: null)
                .Text("Diluted (pence)")
                .PerShare(diluted, 2021, "114,1", decimals: null)
                .Build(Lei)
        );
        await Extract(report);
        await Stamp(report);
        (await Stored(report)).Should().BeEmpty();
        (await Stored(report, diluted)).Should().BeEquivalentTo([(2021, 1.141m)]);

        await Extract(
            await Seed(
                2021,
                new EsefPerShareReport().PerShare(Eps, 2021, "114,6", decimals: null).Build(Lei)
            )
        );
        (await Stored(report)).Should().BeEmpty();
        (await ReadVersion(report)).Should().Be(0);
        await Extract(report);

        (await Stored(report))
            .Should()
            .BeEquivalentTo([(2021, decimal.Parse(expectedBasic, CultureInfo.InvariantCulture))]);
        (await Stored(report, diluted))
            .Should()
            .BeEquivalentTo([(2021, decimal.Parse(expectedDiluted, CultureInfo.InvariantCulture))]);
    }

    // Neither page says pence, so both reports keep a figure a hundred times the other's. Each would send the other back
    // on every read if a figure it already stored counted again.
    [Fact]
    public async Task Extract_TwoReportsEachWithALargerFigure_DoNotSendEachOtherBackForEver()
    {
        const string dividend = EsefPerShareReport.Dividend;
        var first = await Seed(
            2024,
            new EsefPerShareReport()
                .PerShare(Eps, 2024, "36,9", decimals: 1)
                .PerShare(dividend, 2024, "0,125", decimals: 3)
                .Build(Lei)
        );
        var second = await Seed(
            2025,
            new EsefPerShareReport()
                .PerShare(Eps, 2024, "0,369", decimals: 3)
                .PerShare(dividend, 2024, "12,5", decimals: 1)
                .Build(Lei)
        );
        await Extract(first);
        await Stamp(first);
        await Extract(second);
        await Stamp(second);
        (await ReadVersion(first)).Should().Be(0);

        await Extract(first);

        (await ReadVersion(second)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Ledger()).Should().BeEmpty();
    }

    private async Task Stamp(Document report)
    {
        report.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync();
    }

    private async Task StoreIfMissing(string tag)
    {
        if (!await DbContext.Set<FinancialConcept>().AnyAsync(concept => concept.Tag == tag))
            await StoreConcept(tag);
    }

    private static Task<string> Excerpt(string name) =>
        System.IO.File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Esef", name)
        );

    private async Task Extract(Document document, IInterceptor interceptor = null)
    {
        // A replay starts from the version another report just reset in storage. The object
        // retained by the test still has the previous attempt's successful stamp.
        await DbContext.Entry(document).ReloadAsync();
        await using var context = Fixture.CreateDbContext(options =>
        {
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
            (typeof(EquityListingRepository), new EquityListingRepository(context))
        );
        var service = new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            StoredFiles(),
            NullLogger<XbrlFactExtractionService>()
        );
        await service.Extract(document, CancellationToken.None);
    }

    private async Task<Document> Seed(
        int year,
        string envelope,
        XbrlType type = XbrlType.InlineIxbrl,
        string lei = Lei,
        int edition = 0
    )
    {
        _issuer ??= new EquityIssuer
        {
            Name = "Example Industries",
            LegalEntityIdentifier = lei,
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };
        var compressed = GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            Issuer = _issuer,
            Content = StoredFile("report", [0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new DateOnly(year, 12, 31),
            ReportingDate = new DateOnly(year + 1, 3, 31),
            AccessionNumber =
                type == XbrlType.JsonXbrl
                    ? $"{year:D4}{new string('a', 28)}"
                    : $"{lei}-{year}1231-{edition}",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = type,
            XbrlContent = StoredFile("xbrl", compressed),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static File StoredFile(string name, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };

    private Task<List<Guid>> Due() =>
        PerShareScaleReplay.Due(
            DbContext,
            new DocumentRepository(DbContext).GetLiveDocuments(),
            CancellationToken.None
        );

    private Task<int> ReadVersion(Document document) =>
        DbContext
            .Set<Document>()
            .Where(d => d.Id == document.Id)
            .Select(d => d.XbrlFactsVersion)
            .SingleAsync();

    private static string Json(
        int year,
        string value,
        long? shares = null,
        long? profit = null,
        (int Year, string Value)? secondYear = null
    )
    {
        var second = secondYear is { } other
            ? $$"""
                ,
                "f4": {
                  "value": "{{other.Value}}",
                  "decimals": 0,
                  "dimensions": {
                    "concept": "ifrs-full:{{Eps}}",
                    "entity": "scheme:{{Lei}}",
                    "period": "{{other.Year}}-01-01T00:00:00/{{other.Year + 1}}-01-01T00:00:00",
                    "unit": "iso4217:EUR/xbrli:shares"
                  }
                }
                """
            : "";
        var count =
            shares == null
                ? ""
                : $$"""
                    ,
                    "f2": {
                      "value": "{{shares}}",
                      "decimals": 0,
                      "dimensions": {
                        "concept": "ifrs-full:{{EsefPerShareReport.WeightedShares}}",
                        "entity": "scheme:{{Lei}}",
                        "period": "{{year}}-01-01T00:00:00/{{year + 1}}-01-01T00:00:00",
                        "unit": "xbrli:shares"
                      }
                    }
                    """;
        var earned =
            profit == null
                ? ""
                : $$"""
                    ,
                    "f3": {
                      "value": "{{profit}}",
                      "decimals": 0,
                      "dimensions": {
                        "concept": "ifrs-full:{{EsefPerShareReport.OwnersProfit}}",
                        "entity": "scheme:{{Lei}}",
                        "period": "{{year}}-01-01T00:00:00/{{year + 1}}-01-01T00:00:00",
                        "unit": "iso4217:EUR"
                      }
                    }
                    """;
        return $$"""
            {
              "documentInfo": {
                "documentType": "https://xbrl.org/2021/xbrl-json",
                "taxonomy": ["https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs_entry_point.xsd"],
                "namespaces": {
                  "ifrs-full": "https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full",
                  "iso4217": "http://www.xbrl.org/2003/iso4217",
                  "scheme": "http://standards.iso.org/iso/17442",
                  "xbrl": "https://xbrl.org/2021",
                  "xbrli": "http://www.xbrl.org/2003/instance"
                }
              },
              "facts": {
                "f1": {
                  "value": "{{value}}",
                  "decimals": 0,
                  "dimensions": {
                    "concept": "ifrs-full:{{Eps}}",
                    "entity": "scheme:{{Lei}}",
                    "period": "{{year}}-01-01T00:00:00/{{year + 1}}-01-01T00:00:00",
                    "unit": "iso4217:EUR/xbrli:shares"
                  }
                }{{count}}{{earned}}{{second}}
              }
            }
            """;
    }

    private async Task StoreConcept(string tag = Eps)
    {
        DbContext.Add(new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = tag });
        await DbContext.SaveChangesAsync();
    }

    private async Task Store(
        Document document,
        int year,
        decimal value,
        FinancialFactSource source,
        string tag = Eps,
        string unit = "EUR/shares"
    )
    {
        var concept = await DbContext.Set<FinancialConcept>().SingleAsync(c => c.Tag == tag);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = _issuer.Id,
                FinancialConceptId = concept.Id,
                DocumentId = document.Id,
                Unit = unit,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                Value = value,
                Decimals = 0,
                FiscalYear = year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                DimensionsKey = "",
                Source = source,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private Task<List<FinancialFact>> Facts(Document document, string tag = Eps) =>
        DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                fact.AccessionNumber == document.AccessionNumber && fact.FinancialConcept.Tag == tag
            )
            .ToListAsync();

    private async Task<List<(int, decimal)>> Stored(Document document, string tag = Eps) =>
        (await Facts(document, tag)).Select(fact => (fact.PeriodEnd.Year, fact.Value)).ToList();

    private async Task<List<(int, decimal, string)>> Ledger() =>
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync())
            .Select(row => (row.PeriodEnd.Year, row.Value, row.Rule))
            .ToList();
}
