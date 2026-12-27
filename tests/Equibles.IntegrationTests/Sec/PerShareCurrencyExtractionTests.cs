using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// European per-share figures tagged in a currency the report's money does not use, through complete extractions over
/// rows an earlier read left: which currency is stored, and that the row of the other one goes and nothing else does.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class PerShareCurrencyExtractionTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Eps = EsefPerShareReport.BasicEps;
    private const string Paid = EsefPerShareReport.Dividend;

    private EquityIssuer _issuer;

    public PerShareCurrencyExtractionTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // Rows stored before facts carried a source read as Company Facts, those since as filing XBRL.
    [Theory]
    [InlineData(FinancialFactSource.CompanyFacts)]
    [InlineData(FinancialFactSource.FilingXbrl)]
    public async Task Extract_RowOfAnEarlierReadInTheFiledCurrency_GoesWhateverItsSource(
        FinancialFactSource source
    )
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        await Extract(report);
        await Store(report, Eps, 2025, 0.79m, "AED/shares", source);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 EUR/shares");
    }

    // Two files of one report hold the same figure. Reading one says nothing about the rows of the other.
    [Fact]
    public async Task Extract_RowOfAnotherFile_IsLeftToItsOwnRead()
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var copy = await Seed(2025, Report().Build(Lei, "EUR", "AED"), edition: 1);
        await Extract(copy);
        await Store(copy, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.CompanyFacts);

        await Extract(report);

        (await Stored(copy))
            .Should()
            .Equal($"{Eps} 2025 0.79 AED/shares", $"{Eps} 2025 0.79 EUR/shares");
    }

    // Ence's 2023 report states two dividends of that year on one line: 0.274 tagged in euros and 0.29 in dirhams. Both
    // print euros, but one line, year and currency holds one amount, so each stays as filed.
    [Fact]
    public async Task Extract_TwoAmountsOnOneLine_LeavesBothAsFiled()
    {
        var report = await Seed(2023, await Excerpt("ence-2023"), lei: "95980020140005309084");

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal($"{Paid} 2023 0.274 EUR/shares", $"{Paid} 2023 0.29 AED/shares");
    }

    // The company reported in euros for 2024 and in dollars for 2025. What another report uses never becomes the
    // currency of a figure; it only shields a filed one.
    [Theory]
    [InlineData("AED", "USD/shares")]
    [InlineData("EUR", "EUR/shares")]
    public async Task Extract_ReportingCurrencyChangedBetweenYears_OnlyShieldsTheFiledOne(
        string filed,
        string stored
    )
    {
        var earlier = await Seed(
            2024,
            new EsefPerShareReport().Money("Revenue", 2024, "5").Build(Lei)
        );
        var report = await Seed(2025, Report().Build(Lei, "USD", filed));
        await Extract(earlier);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 {stored}");
    }

    // Basic earnings of 0.79 per share, printed without a currency.
    private static EsefPerShareReport Report() =>
        new EsefPerShareReport()
            .Money("Revenue", 2025, "6")
            .Text("Basic")
            .PerShare(Eps, 2025, "0,79");

    private static Task<string> Excerpt(string name) =>
        System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                $"{name}-per-share-excerpt.xhtml"
            )
        );

    private async Task ExtractTwice(Document document)
    {
        await Extract(document);
        var once = await Rows(document);
        await Extract(document);
        (await Rows(document)).Should().Equal(once);
    }

    private async Task Extract(Document document)
    {
        await DbContext.Entry(document).ReloadAsync();
        await using var context = Fixture.CreateDbContext();
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(ci => ((File)ci[0]).FileContent.Bytes);
        var service = new XbrlFactExtractionService(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
                (typeof(EquityListingRepository), new EquityListingRepository(context))
            ),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>()
        );
        await service.Extract(document, CancellationToken.None);
        if (document.XbrlType != XbrlType.JsonXbrl)
        {
            document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
            await DbContext.SaveChangesAsync();
        }
    }

    private async Task<Document> Seed(
        int year,
        string envelope,
        XbrlType type = XbrlType.InlineIxbrl,
        string lei = Lei,
        int edition = 0,
        DateOnly? end = null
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
            Content = StoredFile([0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = end ?? new DateOnly(year, 12, 31),
            ReportingDate = new DateOnly(year + 1, 3, 31),
            AccessionNumber = $"{lei}-{year}1231-{(int)type}{edition}",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = type,
            XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1,
            XbrlContent = StoredFile(compressed),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static File StoredFile(byte[] bytes) =>
        new()
        {
            Name = "report",
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };

    private async Task Store(
        Document document,
        string tag,
        int year,
        decimal value,
        string unit,
        FinancialFactSource source
    )
    {
        var concept = await DbContext.Set<FinancialConcept>().SingleAsync(c => c.Tag == tag);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConceptId = concept.Id,
                DocumentId = document.Id,
                Unit = unit,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                Value = value,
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

    private IQueryable<FinancialFact> Facts(Document document) =>
        DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact => fact.DocumentId == document.Id && fact.Unit.EndsWith("/shares"));

    private async Task<List<string>> Stored(Document document) => (
            await Facts(document)
                .Select(fact => new
                {
                    fact.FinancialConcept.Tag,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    fact.Value,
                    fact.Unit,
                })
                .ToListAsync()
        ).Select(fact => string.Create(CultureInfo.InvariantCulture, $"{fact.Tag} {fact.PeriodEnd:yyyy} {fact.Value:0.######} {fact.Unit}")).Order(StringComparer.Ordinal).ToList();

    private async Task<List<(Guid, decimal, string)>> Rows(Document document) =>
        (
            await DbContext
                .Set<FinancialFact>()
                .AsNoTracking()
                .Where(fact => fact.DocumentId == document.Id)
                .OrderBy(fact => fact.Id)
                .ToListAsync()
        )
            .Select(fact => (fact.Id, fact.Value, fact.Unit))
            .ToList();
}
