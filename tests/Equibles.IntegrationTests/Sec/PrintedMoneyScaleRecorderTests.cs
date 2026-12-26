using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The verdict on a European report's money tags, through complete extractions: one row per inline report, and the same
/// facts stored whatever it says.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class PrintedMoneyScaleRecorderTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Rule = nameof(PrintedMoneyScaleRule.PrintedMoneyScale);

    private readonly EquityIssuer _issuer = new()
    {
        Name = "Example Industries",
        LegalEntityIdentifier = Lei,
        FiscalYearEndMonth = 12,
        FiscalYearEndDay = 31,
    };

    public PrintedMoneyScaleRecorderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData("DKK million", "Contradicted", 3)]
    [InlineData("DKK’000", "Agrees", 0)]
    [InlineData("Income statement", "Silent", 0)]
    public async Task Extract_InlineReport_RecordsOneVerdictAndStoresEveryFigureAsTagged(
        string heading,
        string verdict,
        int factor
    )
    {
        var report = await Seed(2025, Report(heading));

        await Extract(report);
        await Extract(report);

        var row = await Verdicts().SingleAsync();
        row.DocumentId.Should().Be(report.Id);
        row.AccessionNumber.Should().Be(report.AccessionNumber);
        using var evidence = JsonDocument.Parse(row.Evidence);
        evidence.RootElement.GetProperty("verdict").GetString().Should().Be(verdict);
        evidence.RootElement.GetProperty("factor").GetInt32().Should().Be(factor);
        evidence.RootElement.GetProperty("figures").GetInt32().Should().Be(24);
        // A check that finds refused figures by the evaluator's version must not take this row for one.
        row.EvaluatorVersion.Should().NotBe(BalanceSheetEvaluator.Version);
        var stored = await DbContext.Set<FinancialFact>().AsNoTracking().ToListAsync();
        stored.Should().HaveCount(24);
        stored.Should().Contain(fact => fact.Value == 4_529_000m);
        stored.Should().OnlyContain(fact => fact.Value >= 1_000_000m && fact.Value < 10_000_000m);
    }

    [Fact]
    public async Task Extract_ContradictedReport_KeepsWhatThePagePrints()
    {
        await Extract(await Seed(2025, Report("DKK million")));

        using var evidence = JsonDocument.Parse((await Verdicts().SingleAsync()).Evidence);
        var examples = evidence.RootElement.GetProperty("examples");
        examples.GetArrayLength().Should().Be(2);
        examples[0].GetProperty("printed").GetString().Should().Be("4.529");
        examples[0].GetProperty("printedUnit").GetString().Should().Be("DKK million");
        examples[0].GetProperty("filedScale").GetInt32().Should().Be(3);
        examples[0].GetProperty("value").GetDecimal().Should().Be(4_529_000m);
    }

    // The gate that withdraws what an earlier read took from an unreadable text also clears the refusals of that value.
    [Fact]
    public async Task Extract_FigureOfTheVerdictNoLongerReadable_IsNotTakenForAStoredOne()
    {
        var report = await Seed(2025, Report("DKK’000"));
        await Extract(report);
        // What that read makes of the new text below, under the fact that holds the verdict.
        await DbContext
            .Set<FinancialFactRefusal>()
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Value, 4_529_111m));
        var text = Report("DKK’000").Replace(">4.529<", ">4.52.9,111<");
        report.XbrlContent.FileContent.Bytes = Compress(text);
        await DbContext.SaveChangesAsync();

        await Extract(report);

        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync())
            .Should()
            .OnlyContain(row => row.Rule == Rule);
    }

    // An xBRL-JSON copy prints nothing to judge.
    [Fact]
    public async Task Extract_JsonCopy_HasNoVerdict()
    {
        const string Json = """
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
                  "value": "4529000",
                  "decimals": 0,
                  "dimensions": {
                    "concept": "ifrs-full:Revenue",
                    "entity": "scheme:549300JUGBT2EH17X827",
                    "period": "2025-01-01T00:00:00/2026-01-01T00:00:00",
                    "unit": "iso4217:DKK"
                  }
                }
              }
            }
            """;

        await Extract(await Seed(2025, Json, XbrlType.JsonXbrl));

        (await DbContext.Set<FinancialFact>().CountAsync()).Should().Be(1);
        (await Verdicts().AnyAsync()).Should().BeFalse();
    }

    private IQueryable<FinancialFactRefusal> Verdicts() =>
        DbContext.Set<FinancialFactRefusal>().AsNoTracking().Where(row => row.Rule == Rule);

    // Two statements of six lines over two years.
    private static string Report(string heading)
    {
        string[] income =
        [
            "Revenue",
            "GrossProfit",
            "ProfitLossFromOperatingActivities",
            "FinanceIncome",
            "ProfitLossBeforeTax",
            "ProfitLoss",
        ];
        string[] cash =
        [
            "CashFlowsFromUsedInOperatingActivities",
            "InterestPaidClassifiedAsOperatingActivities",
            "InterestReceivedClassifiedAsOperatingActivities",
            "IncomeTaxesPaidRefundClassifiedAsOperatingActivities",
            "DividendsPaidClassifiedAsFinancingActivities",
            "PaymentsOfLeaseLiabilitiesClassifiedAsFinancingActivities",
        ];
        var report = new EsefPerShareReport();
        var amount = 4530;
        foreach (var statement in new[] { income, cash })
        {
            report.Text(heading);
            foreach (var line in statement)
            foreach (var year in new[] { 2025, 2024 })
                report.Text("Line").Money(line, year, $"{--amount / 1000}.{amount % 1000:D3}", 3);
        }
        return report.Build(Lei, "DKK");
    }

    private async Task Extract(Document document)
    {
        await DbContext.Entry(document).ReloadAsync();
        await using var context = Fixture.CreateDbContext();
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
            (typeof(EquityListingRepository), new EquityListingRepository(context))
        );
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(ci => ((File)ci[0]).FileContent.Bytes);
        await new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>()
        ).Extract(document, CancellationToken.None);
    }

    private async Task<Document> Seed(
        int year,
        string envelope,
        XbrlType type = XbrlType.InlineIxbrl
    )
    {
        var document = new Document
        {
            Issuer = _issuer,
            Content = StoredFile("report", [0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new DateOnly(year, 12, 31),
            ReportingDate = new DateOnly(year + 1, 3, 31),
            AccessionNumber = $"{Lei}-{year}1231",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = type,
            XbrlContent = StoredFile("xbrl", Compress(envelope)),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static byte[] Compress(string envelope) =>
        GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));

    private static File StoredFile(string name, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };
}
