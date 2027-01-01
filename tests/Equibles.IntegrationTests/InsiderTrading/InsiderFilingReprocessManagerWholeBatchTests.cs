using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;
using FileContent = Equibles.Media.Data.Models.FileContent;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// The re-read reaches every stored filing, with rows or without, loses no filing of a batch to
/// another writer, and never runs twice at once.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingReprocessManagerWholeBatchTests : ParadeDbMcpTestBase
{
    private const string FirstAccession = "0000320193-24-000201";
    private const string SecondAccession = "0000320193-24-000202";

    private const string Xml = """
        <ownershipDocument>
          <documentType>4</documentType>
          <reportingOwner><reportingOwnerId><rptOwnerCik>1</rptOwnerCik><rptOwnerName>Jane Insider</rptOwnerName></reportingOwnerId></reportingOwner>
          <nonDerivativeTable><nonDerivativeTransaction>
            <securityTitle><value>Common Stock</value></securityTitle>
            <transactionDate><value>2024-06-14</value></transactionDate>
            <transactionCoding><transactionCode>P</transactionCode></transactionCoding>
            <transactionAmounts><transactionShares><value>1000</value></transactionShares><transactionPricePerShare><value>55</value></transactionPricePerShare><transactionAcquiredDisposedCode><value>A</value></transactionAcquiredDisposedCode></transactionAmounts>
            <postTransactionAmounts><sharesOwnedFollowingTransaction><value>5000</value></sharesOwnedFollowingTransaction></postTransactionAmounts>
            <ownershipNature><directOrIndirectOwnership><value>I</value></directOrIndirectOwnership><natureOfOwnership><value>See footnote</value><footnoteId id="F1"/></natureOfOwnership></ownershipNature>
          </nonDerivativeTransaction></nonDerivativeTable>
          <footnotes><footnote id="F1">Held by the Insider Family Trust.</footnote></footnotes>
        </ownershipDocument>
        """;

    public InsiderFilingReprocessManagerWholeBatchTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Run_AStaleMarkerOfAFilingWithoutTrades_ReadsItsSignersAndAdvancesIt()
    {
        var table = Xml.IndexOf("<nonDerivativeTable>", StringComparison.Ordinal);
        var empty = Xml[..table] + "<nonDerivativeTable/></ownershipDocument>";
        await Store(
            Row(FirstAccession, TransactionCode.IngestMarker),
            Cached(FirstAccession, empty)
        );

        var result = await Run();

        result.Failed.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<InsiderTransaction>().SingleAsync())
            .ParserVersion.Should()
            .Be(InsiderTransaction.CurrentParserVersion);
        (await verify.Set<InsiderFiling>().SingleAsync())
            .ReportingOwners.Should()
            .ContainSingle(owner => owner.Cik == "1");
    }

    [Fact]
    public async Task Run_AMarkerStandsForATradeNoPlanRestores_ReadsItsNotesAndStaysDue()
    {
        await Store(Row(FirstAccession, TransactionCode.IngestMarker), Cached(FirstAccession));

        var result = await Run();

        result.FamiliesHeld.Should().Be(1);
        result.RowsAdded.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<InsiderTransaction>().SingleAsync())
            .ParserVersion.Should()
            .BeLessThan(InsiderTransaction.CurrentParserVersion);
        (await verify.Set<InsiderFiling>().SingleAsync()).HoldingNotes.Should().ContainKey("F1");
    }

    [Fact]
    public async Task Run_ARowlessFilingOfKnownForm_ReadsItsSignersAndNotesOnce()
    {
        await Store(Cached(FirstAccession));

        var first = await Run();
        var second = await Run();

        first.Processed.Should().Be(1);
        second.Total.Should().Be(0, "a filing read once is not selected again");
        await using var verify = Fixture.CreateDbContext();
        var filing = await verify.Set<InsiderFiling>().SingleAsync();
        filing.ReportingOwners.Should().ContainSingle(owner => owner.Cik == "1");
        filing.HoldingNotes.Should().ContainKey("F1");
    }

    [Fact]
    public async Task Run_AnotherWriterStoresOneFilingFirst_KeepsTheOtherFilingsOfTheBatch()
    {
        await Store(
            Row(FirstAccession, TransactionCode.Purchase),
            Row(SecondAccession, TransactionCode.Purchase)
        );
        // The other writer commits the first filing while this run downloads it.
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDocumentContent(Arg.Any<string>(), Arg.Any<string>())
            .Returns(call =>
            {
                using var other = Fixture.CreateDbContext();
                if (
                    call.ArgAt<string>(0) == FirstAccession
                    && !other.Set<InsiderFiling>().Any(f => f.AccessionNumber == FirstAccession)
                )
                {
                    other.Add(Cached(FirstAccession));
                    other.SaveChanges();
                }
                return Xml;
            });

        var result = await Run(edgar);

        result.Failed.Should().Be(0);
        result.Processed.Should().Be(2);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<InsiderTransaction>().ToListAsync())
            .Should()
            .OnlyContain(row => row.ParserVersion == InsiderTransaction.CurrentParserVersion);
        (await verify.Set<InsiderFiling>().ToListAsync())
            .Should()
            .HaveCount(2, "the second filing's text must not go with the refused insert")
            .And.OnlyContain(filing => filing.HoldingNotes.ContainsKey("F1"));
    }

    [Fact]
    public async Task Run_TwoRepairsAtOnce_TakeTurns()
    {
        await Store(Row(FirstAccession, TransactionCode.Purchase), Cached(FirstAccession));
        var firstReads = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var slow = InsiderReprocessTestSupport.NewFileManager();
        slow.GetContent(Arg.Any<File>())
            .Returns(async call =>
            {
                firstReads.TrySetResult();
                await release.Task;
                return ((File)call[0]).FileContent.Bytes;
            });
        var prompt = InsiderReprocessTestSupport.NewFileManager();

        var first = Run(files: slow);
        await firstReads.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = Run(files: prompt);
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        await prompt.DidNotReceive().GetContent(Arg.Any<File>());
        release.SetResult();
        (await Task.WhenAll(first, second)).Should().OnlyContain(result => result.Failed == 0);
    }

    private async Task<InsiderFilingReprocessResult> Run(
        ISecEdgarClient edgar = null,
        IFileManager files = null
    )
    {
        await using var context = Fixture.CreateDbContext();
        if (files == null)
        {
            files = InsiderReprocessTestSupport.NewFileManager();
            files
                .SaveInternalFile(
                    Arg.Any<byte[]>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                )
                .Returns(call => Content((string)call[1], (byte[])call[0]));
        }
        var manager = new InsiderFilingReprocessManager(
            new InsiderTransactionRepository(context),
            new InsiderFilingRepository(context),
            new EquityDailyStockPriceRepository(context),
            new StockSplitRepository(context),
            new EquityIssuerRepository(context),
            new InsiderTransactionPriceValidator(),
            edgar ?? Substitute.For<ISecEdgarClient>(),
            files,
            context,
            NullLogger<InsiderFilingReprocessManager>()
        );
        return await manager.Run();
    }

    private async Task Store(params object[] entities)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var owner = new InsiderOwner
        {
            Id = Guid.NewGuid(),
            OwnerCik = "0001",
            Name = "Jane Insider",
        };
        DbContext.Add(stock);
        DbContext.Add(owner);
        foreach (var row in entities.OfType<InsiderTransaction>())
        {
            row.EquityIssuerId = stock.Id;
            row.InsiderOwnerId = owner.Id;
        }
        DbContext.AddRange(entities);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private static InsiderTransaction Row(string accession, TransactionCode code) =>
        new()
        {
            Id = Guid.NewGuid(),
            AccessionNumber = accession,
            FilingDate = new DateOnly(2024, 6, 14),
            TransactionDate = new DateOnly(2024, 6, 14),
            TransactionCode = code,
            Shares = code == TransactionCode.IngestMarker ? 0 : 1_000,
            SharesOwnedAfter = 5_000,
            OwnershipNature = OwnershipNature.Indirect,
            SecurityTitle = code == TransactionCode.IngestMarker ? null : "Common Stock",
            SecurityKind = InsiderSecurityKind.NonDerivative,
            FilingForm = InsiderOwnershipForm.Form4,
            NatureOfOwnership = code == TransactionCode.IngestMarker ? null : "See footnote",
            PricePerShare = 55m,
            ReportedPricePerShare = 55m,
            ParserVersion = InsiderTransaction.HoldingAttributionParserVersion - 1,
        };

    private static InsiderFiling Cached(string accession, string xml = Xml) =>
        new()
        {
            AccessionNumber = accession,
            FilingForm = InsiderOwnershipForm.Form4,
            CaptureStatus = InsiderFilingCaptureStatus.Captured,
            UncompressedSize = xml.Length,
            Content = Content(accession, GzipCompressor.Compress(Encoding.UTF8.GetBytes(xml))),
        };

    private static File Content(string name, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new FileContent { Bytes = bytes },
        };
}
