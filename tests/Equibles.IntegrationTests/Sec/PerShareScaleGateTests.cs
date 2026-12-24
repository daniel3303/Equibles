using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// European per-share figures filed with a scale of thousands, through complete extractions: what is stored, what the
/// ledger keeps, and that neither depends on which report arrives first.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class PerShareScaleGateTests : ParadeDbMcpTestBase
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

    // Only what an earlier version read and stored with a fault's trace goes back, so a release that already read a
    // report with this rule does not read it twice.
    [Theory]
    [InlineData("2290.00", 19, true)]
    [InlineData("116", 19, true)]
    [InlineData("1.16", 19, false)]
    [InlineData("2290.00", XbrlFactExtractionService.PerShareScaleReplayVersion, false)]
    public async Task Replay_PicksEarlierReadsWhoseStoredFigureShowsAFault(
        string stored,
        int version,
        bool due
    )
    {
        var report = await Seed(2025, Scaled().Build(Lei));
        report.XbrlFactsVersion = version;
        await StoreConcept();
        await Store(report, 2025, decimal.Parse(stored), FinancialFactSource.CompanyFacts);
        var json = await Seed(2024, Json(2024, stored), XbrlType.JsonXbrl);
        await Store(json, 2024, decimal.Parse(stored), FinancialFactSource.CompanyFacts);

        var picked = await PerShareScaleReplay.Due(DbContext, CancellationToken.None);

        picked.Should().Equal(due ? [report.Id] : []);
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

    [Fact]
    public async Task Extract_JsonReportWithoutAnInlineCopy_StaysAsFiled()
    {
        await Extract(await Seed(2024, Right().Build(Lei)));
        var json = await Seed(2025, Json(2024, "1470.00"), XbrlType.JsonXbrl);

        await Extract(json);

        (await Stored(json)).Should().BeEquivalentTo([(2024, 1470m)]);
        (await Ledger()).Should().BeEmpty();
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

    // LSL files 36.9 and 16.9 pence under a unit of pounds. The report before it states 2023 in pounds and the one after
    // it 2024, so the second is proven only later, by reading LSL's page again.
    [Fact]
    public async Task Extract_Lsl2024_CorrectsEachYearOnceAnotherReportStatesItInPounds()
    {
        const string lei = "213800T4VM5VR3C7S706";
        await Extract(
            await Seed(
                2023,
                new EsefPerShareReport()
                    .PerShare(Eps, 2023, "0,369", decimals: 3)
                    .Build(lei, "GBP"),
                lei: lei
            )
        );
        var report = await Seed(2024, await Excerpt("lsl-2024-per-share-excerpt.xhtml"), lei: lei);
        await StoreIfMissing(Eps);
        await Store(report, 2023, 36.9m, FinancialFactSource.CompanyFacts, Eps, "GBP/shares");
        (await PerShareScaleReplay.Due(DbContext, CancellationToken.None))
            .Should()
            .Equal(report.Id);

        await Extract(report);
        await Stamp(report);

        (await Stored(report)).Should().BeEquivalentTo([(2023, 0.369m), (2024, 16.9m)]);

        await Extract(
            await Seed(
                2025,
                new EsefPerShareReport()
                    .PerShare(Eps, 2024, "0,169", decimals: 3)
                    .Build(lei, "GBP"),
                lei: lei
            )
        );
        (await DbContext.Set<Document>().AsNoTracking().SingleAsync(d => d.Id == report.Id))
            .XbrlFactsVersion.Should()
            .Be(0);
        await Extract(report);

        (await Stored(report)).Should().BeEquivalentTo([(2023, 0.369m), (2024, 0.169m)]);
        (await Ledger())
            .Should()
            .BeEquivalentTo([
                (2023, 36.9m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
                (2024, 16.9m, nameof(PerShareScaleRule.CorrectedPerShareScale)),
            ]);
    }

    // Akzo Nobel's page says euros: 4.48 is right, whatever another report files as 0.0448.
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

    private async Task Extract(Document document)
    {
        await using var context = Fixture.CreateDbContext();
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
            (typeof(EquityListingRepository), new EquityListingRepository(context))
        );
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(ci => ((File)ci[0]).FileContent.Bytes);
        var service = new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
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

    private static string Json(int year, string value) =>
        $$"""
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
                }
              }
            }
            """;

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
