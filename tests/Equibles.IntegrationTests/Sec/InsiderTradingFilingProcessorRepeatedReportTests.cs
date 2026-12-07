using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using MediaFile = Equibles.Media.Data.Models.File;
using MediaFileContent = Equibles.Media.Data.Models.FileContent;

namespace Equibles.IntegrationTests.Sec;

// Record-replay of one officer's four ownership filings at one issuer, read from EDGAR:
// -000849 and -000850 are the same Form 4 submitted twice on 2026-09-16, -000852 is a 4/A of it
// filed the same day, and -000856 is a new Form 4 filed 2026-09-18 for the next two days' sales.
// Whatever order the feed delivers them in, each sale is counted once and the 4/A never removes
// the later Form 4.
public class InsiderTradingFilingProcessorRepeatedReportTests
{
    private const string IssuerCik = "0001842731";
    private static readonly DateOnly FirstDay = new(2026, 9, 16);
    private static readonly DateOnly LaterDay = new(2026, 9, 18);

    private static readonly (string Accession, string Form, DateOnly Filed)[] Sequence =
    [
        ("0001976408-26-000849", "4", FirstDay),
        ("0001976408-26-000850", "4", FirstDay),
        ("0001976408-26-000852", "4/A", FirstDay),
        ("0001976408-26-000856", "4", LaterDay),
    ];

    private static string Fixture(string name) =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "InsiderTrading",
                "RepeatedReports",
                name
            )
        );

    private static (
        InsiderTradingFilingProcessor Processor,
        InsiderTransactionRepository TxRepo,
        ISecEdgarClient SecClient
    ) CreateProcessor()
    {
        var dbContext = TestDbContextFactory.Create(
            new InsiderTradingModuleConfiguration(),
            new CommonStocksModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new ErrorsModuleConfiguration(),
            new PricesModuleConfiguration()
        );
        var txRepo = new InsiderTransactionRepository(dbContext);
        var secClient = Substitute.For<ISecEdgarClient>();
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(call =>
            {
                var bytes = call.ArgAt<byte[]>(0);
                var file = new MediaFile
                {
                    Name = call.ArgAt<string>(1),
                    Extension = call.ArgAt<string>(2),
                    ContentType = call.ArgAt<string>(3),
                    Size = bytes.Length,
                    FileContent = new MediaFileContent { Bytes = bytes },
                };
                dbContext.Add(file);
                return file;
            });
        fileManager
            .GetContent(Arg.Any<MediaFile>())
            .Returns(call => call.ArgAt<MediaFile>(0).FileContent.Bytes);

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(ISecEdgarClient), secClient),
            (typeof(InsiderOwnerRepository), new InsiderOwnerRepository(dbContext)),
            (typeof(InsiderTransactionRepository), txRepo),
            (typeof(InsiderFilingRepository), new InsiderFilingRepository(dbContext)),
            (typeof(FailedFilingIngestRepository), new FailedFilingIngestRepository(dbContext)),
            (typeof(IFileManager), fileManager),
            (typeof(ErrorManager), new ErrorManager(new ErrorRepository(dbContext))),
            (
                typeof(EquityDailyStockPriceRepository),
                new EquityDailyStockPriceRepository(dbContext)
            ),
            (typeof(InsiderTransactionPriceValidator), new InsiderTransactionPriceValidator()),
            (typeof(StockSplitRepository), new StockSplitRepository(dbContext))
        );
        var processor = new InsiderTradingFilingProcessor(
            scopeFactory,
            Substitute.For<ILogger<InsiderTradingFilingProcessor>>(),
            new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>())
        );
        return (processor, txRepo, secClient);
    }

    private static async Task Ingest(
        InsiderTradingFilingProcessor processor,
        ISecEdgarClient secClient,
        EquityIssuer company,
        string fixture,
        string accession,
        string form,
        DateOnly filed
    ) =>
        await IngestContent(
            processor,
            secClient,
            company,
            Fixture(fixture),
            accession,
            form,
            filed
        );

    private static async Task IngestContent(
        InsiderTradingFilingProcessor processor,
        ISecEdgarClient secClient,
        EquityIssuer company,
        string content,
        string accession,
        string form,
        DateOnly filed
    )
    {
        var filing = new FilingData
        {
            AccessionNumber = accession,
            Form = form,
            FilingDate = filed,
            Cik = IssuerCik,
        };
        secClient
            .GetDocumentContent(Arg.Is<FilingData>(f => f.AccessionNumber == accession))
            .Returns(content);
        await processor.Process(filing, company);
    }

    // The trades a reader counts: every stored trade row that no earlier report already holds.
    private static List<InsiderTransaction> CountedTrades(
        InsiderTransactionRepository repository
    ) =>
        repository
            .GetAll()
            .IgnoreQueryFilters()
            .ExcludeRepeatedReports()
            .Where(t =>
                t.TransactionCode != TransactionCode.IngestMarker
                && t.TransactionCode != TransactionCode.Holding
            )
            .ToList();

    public static TheoryData<int[]> ArrivalOrders =>
        new()
        {
            new[] { 0, 1, 2, 3 },
            new[] { 3, 2, 1, 0 },
            new[] { 2, 3, 0, 1 },
            new[] { 1, 3, 2, 0 },
        };

    [Theory]
    [MemberData(nameof(ArrivalOrders))]
    public async Task Process_DoubleSubmissionAmendmentAndLaterForm_CountsEverySaleOnce(int[] order)
    {
        var (processor, txRepo, secClient) = CreateProcessor();
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OFFR",
            Name: "Issuer",
            Cik: IssuerCik
        );

        foreach (var index in order)
        {
            var (accession, form, filed) = Sequence[index];
            await Ingest(
                processor,
                secClient,
                company,
                $"double-submission-{accession}.xml",
                accession,
                form,
                filed
            );
        }

        var counted = CountedTrades(txRepo);
        counted
            .Select(t => (t.TransactionDate, t.Shares))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (new DateOnly(2026, 9, 14), 52_900L),
                    (new DateOnly(2026, 9, 15), 26_691L),
                    (new DateOnly(2026, 9, 16), 45_719L),
                    (new DateOnly(2026, 9, 17), 30_400L),
                },
                "each sale is counted once, whichever copy arrived first"
            );
        counted
            .Where(t => t.TransactionDate >= new DateOnly(2026, 9, 16))
            .Should()
            .OnlyContain(t => t.AccessionNumber == "0001976408-26-000856");
        txRepo
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => t.SupersededAccessionNumber == "0001976408-26-000856")
            .Should()
            .BeEmpty("an amendment never supersedes a filing submitted after it");
    }

    // The same 4/A with its first sale corrected from 52,900 to 52,800 shares.
    private static string CorrectingAmendment() =>
        Fixture("double-submission-0001976408-26-000852.xml")
            .Replace("<value>52900</value>", "<value>52800</value>")
            .Replace("<value>4280191</value>", "<value>4280291</value>");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_AmendmentCorrectingAFormSubmittedTwice_CountsTheCorrectedTradesOnce(
        bool secondSubmissionArrivesFirst
    )
    {
        var (processor, txRepo, secClient) = CreateProcessor();
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OFFR",
            Name: "Issuer",
            Cik: IssuerCik
        );
        var submissions = new[] { "0001976408-26-000849", "0001976408-26-000850" };
        if (secondSubmissionArrivesFirst)
            Array.Reverse(submissions);

        foreach (var accession in submissions)
            await Ingest(
                processor,
                secClient,
                company,
                $"double-submission-{accession}.xml",
                accession,
                "4",
                FirstDay
            );
        await IngestContent(
            processor,
            secClient,
            company,
            CorrectingAmendment(),
            "0001976408-26-000852",
            "4/A",
            FirstDay
        );

        CountedTrades(txRepo)
            .Select(t => (t.AccessionNumber, t.TransactionDate, t.Shares))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("0001976408-26-000852", new DateOnly(2026, 9, 14), 52_800L),
                    ("0001976408-26-000852", new DateOnly(2026, 9, 15), 26_691L),
                },
                "the amendment replaces the Form it corrects, and the second submission stays hidden"
            );
    }

    [Fact]
    public async Task Process_LaterFormUnderAnEarlierAmendmentsClaim_ReleasesTheClaimAndKeepsItsSales()
    {
        var (processor, txRepo, secClient) = CreateProcessor();
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OFFR",
            Name: "Issuer",
            Cik: IssuerCik
        );
        foreach (var (accession, form, filed) in Sequence)
            await Ingest(
                processor,
                secClient,
                company,
                $"double-submission-{accession}.xml",
                accession,
                form,
                filed
            );
        // What older pairing stored: the 4/A claims the later Form 4, whose rows are gone.
        var amendment = txRepo
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => t.AccessionNumber == "0001976408-26-000852")
            .ToList();
        foreach (var row in amendment)
            row.SupersededAccessionNumber = "0001976408-26-000856";
        txRepo.Delete(
            txRepo
                .GetAll()
                .IgnoreQueryFilters()
                .Where(t => t.AccessionNumber == "0001976408-26-000856")
                .ToList()
        );
        await txRepo.SaveChanges();

        await Ingest(
            processor,
            secClient,
            company,
            "double-submission-0001976408-26-000856.xml",
            "0001976408-26-000856",
            "4",
            LaterDay
        );

        CountedTrades(txRepo)
            .Where(t => t.AccessionNumber == "0001976408-26-000856")
            .Select(t => (t.TransactionDate, t.Shares))
            .Should()
            .BeEquivalentTo(
                new[] { (new DateOnly(2026, 9, 16), 45_719L), (new DateOnly(2026, 9, 17), 30_400L) }
            );
        txRepo
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => t.SupersededAccessionNumber == "0001976408-26-000856")
            .Should()
            .BeEmpty("the amendment was filed before this Form and cannot amend it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_JointReportSplitAcrossTwoAccessions_KeepsTheFirstAccession(
        bool laterArrivesFirst
    )
    {
        var (processor, txRepo, secClient) = CreateProcessor();
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "JNT",
            Name: "Issuer",
            Cik: "0001793229"
        );
        var filed = new DateOnly(2026, 12, 4);
        var filings = new[] { "0001104659-26-134821", "0001104659-26-134824" };
        if (laterArrivesFirst)
            Array.Reverse(filings);

        foreach (var accession in filings)
            await Ingest(
                processor,
                secClient,
                company,
                $"joint-split-{accession}.xml",
                accession,
                "4",
                filed
            );

        var trades = txRepo
            .GetAll()
            .Where(t =>
                t.TransactionCode != TransactionCode.IngestMarker
                && t.TransactionCode != TransactionCode.Holding
            )
            .ToList();
        trades
            .Where(t => t.AccessionNumber == "0001104659-26-134824")
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(t => t.RepeatOfAccessionNumber == "0001104659-26-134821");
        trades
            .Where(t => t.AccessionNumber == "0001104659-26-134821")
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(t => t.RepeatOfAccessionNumber == null);
    }
}
