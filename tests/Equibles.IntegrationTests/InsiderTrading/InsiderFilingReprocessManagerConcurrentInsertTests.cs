using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;
using FileContent = Equibles.Media.Data.Models.FileContent;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// Concurrency pin for the reprocess loop. A stale row with no cached blob re-fetches the
/// ownership XML from EDGAR and stages a fresh <see cref="InsiderFiling"/> cache row, which is
/// committed in the batch save alongside the transaction updates. When a concurrent ingest or
/// reprocess run inserts the same accession's filing first, the duplicate insert is rejected by
/// the unique <c>IX_InsiderFiling_AccessionNumber</c> index — and that conflict must not discard
/// the batch's transaction work (parser-version advance, security-kind reclassification, price
/// repair), which is exactly what happened in production (every ~10s) before the fix (#2454).
/// The filing is read again whole, as dropping the refused inserts could drop restored trades.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingReprocessManagerConcurrentInsertTests : ParadeDbMcpTestBase
{
    public InsiderFilingReprocessManagerConcurrentInsertTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Run_ConcurrentRunInsertsSameFilingDuringFetch_StillCommitsTransactionUpdates()
    {
        var date = new DateOnly(2024, 6, 14);
        var accession = "0000320193-24-000088";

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
            City = "Cupertino",
            StateOrCountry = "CA",
            IsDirector = true,
        };
        // Stored as Derivative at the legacy version; the fetched XML places it in the
        // non-derivative table, so the run must flip it and stamp the current version.
        var stale = new InsiderTransaction
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            InsiderOwnerId = owner.Id,
            AccessionNumber = accession,
            TransactionOrder = 0,
            FilingDate = date,
            TransactionDate = date,
            TransactionCode = TransactionCode.Purchase,
            Shares = 1000,
            PricePerShare = 55m,
            ReportedPricePerShare = 55m,
            AcquiredDisposed = AcquiredDisposed.Acquired,
            SharesOwnedAfter = 5000,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            SecurityKind = InsiderSecurityKind.Derivative,
            ParserVersion = 0,
        };

        DbContext.Add(stock);
        DbContext.Add(owner);
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, null),
                Date = date,
                Close = 55m,
            }
        );
        DbContext.Add(stale);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var ownershipXml =
            "<ownershipDocument>"
            + "<nonDerivativeTable><nonDerivativeTransaction>"
            + "<securityTitle><value>Common Stock</value></securityTitle>"
            + "<transactionDate><value>2024-06-14</value></transactionDate>"
            + "<transactionCoding><transactionCode>P</transactionCode></transactionCoding>"
            + "<transactionAmounts>"
            + "<transactionShares><value>1000</value></transactionShares>"
            + "<transactionPricePerShare><value>55</value></transactionPricePerShare>"
            + "</transactionAmounts>"
            + "</nonDerivativeTransaction></nonDerivativeTable>"
            + "</ownershipDocument>";

        // The cache misses, so the manager reaches EDGAR. The fetch is the race window: a
        // concurrent run commits the same accession's InsiderFiling before this run's batch
        // save, so this run's own insert collides with the unique accession index.
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDocumentContent(accession, Arg.Any<string>())
            .Returns(_ =>
            {
                using var concurrent = Fixture.CreateDbContext();
                if (!concurrent.Set<InsiderFiling>().Any(f => f.AccessionNumber == accession))
                {
                    concurrent.Add(
                        new InsiderFiling
                        {
                            AccessionNumber = accession,
                            CaptureStatus = InsiderFilingCaptureStatus.Captured,
                        }
                    );
                    concurrent.SaveChanges();
                }
                return ownershipXml;
            });
        await using var runCtx = Fixture.CreateDbContext();
        var fileManager = InsiderReprocessTestSupport.NewFileManager();
        fileManager
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(ci =>
            {
                var file = new File
                {
                    Name = accession,
                    Extension = "gz",
                    ContentType = "application/gzip",
                    FileContent = new FileContent { Bytes = ci.ArgAt<byte[]>(0) },
                };
                // As the real manager does: the second attempt attaches it to a stored filing.
                runCtx.Add(file);
                return file;
            });

        var manager = new InsiderFilingReprocessManager(
            new InsiderTransactionRepository(runCtx),
            new InsiderFilingRepository(runCtx),
            new EquityDailyStockPriceRepository(runCtx),
            new StockSplitRepository(runCtx),
            new EquityIssuerRepository(runCtx),
            new InsiderTransactionPriceValidator(),
            edgar,
            fileManager,
            runCtx,
            NullLogger<InsiderFilingReprocessManager>()
        );

        (await manager.Run()).Failed.Should().Be(0);
        var result = await manager.Run(plan: await InsiderReprocessTestSupport.Plan(manager));

        result.Failed.Should().Be(0, "the duplicate filing insert is recoverable, not a failure");

        // The batch's transaction work must have committed despite the filing conflict.
        await using var verify = Fixture.CreateDbContext();
        var row = await verify.Set<InsiderTransaction>().FindAsync(stale.Id);
        row!.ParserVersion.Should().Be(InsiderTransaction.CurrentParserVersion);
        row.SecurityKind.Should().Be(InsiderSecurityKind.NonDerivative);
    }
}
