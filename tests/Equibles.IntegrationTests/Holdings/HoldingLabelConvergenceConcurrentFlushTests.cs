using System.Collections.Concurrent;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// A directory writer hands an ended fund's presentation to a live sibling and relabels the
/// fund's stored positions in the same transaction. A 13F flush for that issuer meanwhile must
/// wait for the commit and never store a position under the label the hand-over retired.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingLabelConvergenceConcurrentFlushTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string ClosedCusip = "46431W531";
    private const string LiveCusip = "46431W598";
    private static readonly DateOnly Previous = new(2026, 3, 31);
    private static readonly DateOnly Quarter = new(2026, 6, 30);
    private readonly ConcurrentBag<EquiblesFinancialDbContext> _contexts = [];
    private Guid _trustId;
    private InstitutionalHolder _filer;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AGRH",
            Name: "iShares U.S. ETF Trust",
            Cik: "1524513",
            Cusip: ClosedCusip,
            ReferenceTickers: ["CMDY"]
        );
        _trustId = trust.Id;
        var finalReport = new NportFiling
        {
            RegistrantCik = "1524513",
            AccessionNumber = "0001752724-26-000001",
            FilingDate = new DateOnly(2026, 9, 25),
            ReportPeriodDate = new DateOnly(2026, 7, 31),
            ReportPeriodEnd = new DateOnly(2026, 7, 31),
            SeriesId = "S000076590",
            IsFinalFiling = true,
        };
        var stored = new InstitutionalHolder { Cik = "1000001", Name = "Stored Capital" };
        _filer = new InstitutionalHolder { Cik = "1000002", Name = "Filing Capital" };
        await using var seed = Context();
        seed.Set<EquityIssuer>().Add(trust);
        seed.Set<NportFiling>().Add(finalReport);
        seed.Set<FundSeries>()
            .Add(
                new FundSeries
                {
                    IdentityKey = $"cs:{trust.Id}:S000076590",
                    Slug = "interest-rate-hedged-aggregate-bond",
                    EquityIssuerId = trust.Id,
                    RegistrantCik = "1524513",
                    SeriesId = "S000076590",
                    SeriesName = "iShares Interest Rate Hedged U.S. Aggregate Bond ETF",
                    ClassTickers = ["AGRH"],
                    LatestNportFilingId = finalReport.Id,
                    LatestReportPeriodDate = finalReport.ReportPeriodDate,
                    LatestFilingDate = finalReport.FilingDate,
                }
            );
        seed.Set<EquityListingCusipEvidence>()
            .Add(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = trust.Id,
                    ListedTicker = "CMDY",
                    Cusip = LiveCusip,
                }
            );
        seed.Set<InstitutionalHolder>().AddRange(stored, _filer);
        seed.Set<InstitutionalHolding>()
            .AddRange(
                Position(stored, ClosedCusip, null, shares: 3),
                Position(stored, LiveCusip, "CMDY", shares: 8)
            );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ImportFlush_DuringAHandOverRelabel_WaitsAndNeverStoresTheRetiredLabel()
    {
        await using var writer = Context();
        var repository = new EquityIssuerRepository(writer);
        Task<ImportResult> flush;
        using (var archive = Filing("0001000002-26-000001"))
        await using (
            var transaction = await writer.Database.BeginTransactionAsync(CancellationToken.None)
        )
        {
            var trust = await repository.GetForUpdate(_trustId, CancellationToken.None);
            var closed = trust.Presentation.Listing;
            UsEquityDirectory.SelectPrimary(trust, "CMDY");
            closed.Active = false;
            closed.IsDirectoryListed = false;
            closed.DelistedOn = new DateOnly(2026, 7, 31);
            await writer.SaveChangesAsync(CancellationToken.None);
            (
                await HoldingLabelConvergenceService.ConvergeWithin(
                    writer,
                    repository,
                    [_trustId],
                    NullLogger.Instance,
                    CancellationToken.None
                )
            )
                .Should()
                .Be(2);

            flush = Importer().ImportDataSet(archive, Previous, CancellationToken.None);
            await WaitForABlockedLock();
            flush.IsCompleted.Should().BeFalse("the flush waits on the issuer the relabel holds");
            await transaction.CommitAsync(CancellationToken.None);
            var result = await flush.WaitAsync(TimeSpan.FromSeconds(60));

            // Captured before the hand-over committed, its CUSIP target changed under the lock.
            result.ConflictedFilings.Should().Equal("0001000002-26-000001");
        }

        await using var read = Context();
        var stored = await read.Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(row => row.EquityIssuerId == _trustId)
            .Select(row => new
            {
                row.InstitutionalHolderId,
                row.Cusip,
                row.ListedTicker,
            })
            .ToListAsync(CancellationToken.None);
        stored
            .Should()
            .NotContain(row => row.Cusip == ClosedCusip && row.ListedTicker == null)
            .And.NotContain(row => row.InstitutionalHolderId == _filer.Id);

        // A fresh capture stores the filing on the fund's own retired label.
        using var retry = Filing("0001000002-26-000001");
        (await Importer().ImportDataSet(retry, Previous, CancellationToken.None))
            .ConflictedFilings.Should()
            .BeEmpty();
        (
            await read.Set<InstitutionalHolding>()
                .AsNoTracking()
                .Where(row => row.InstitutionalHolderId == _filer.Id)
                .Select(row => row.ListedTicker)
                .ToListAsync(CancellationToken.None)
        )
            .Should()
            .Equal("AGRH");
    }

    private async Task WaitForABlockedLock()
    {
        await using var probe = Context();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await probe
                .Database.SqlQuery<bool>(
                    $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted) AS \"Value\""
                )
                .SingleAsync(CancellationToken.None);
            if (waiting)
                return;
            await Task.Delay(100, CancellationToken.None);
        }
        throw new TimeoutException("The import flush never waited on the relabel's issuer lock");
    }

    private InstitutionalHolding Position(
        InstitutionalHolder holder,
        string cusip,
        string listedTicker,
        long shares
    ) =>
        new()
        {
            InstitutionalHolderId = holder.Id,
            EquityIssuerId = _trustId,
            FilingDate = Previous.AddDays(40),
            ReportDate = Previous,
            Shares = shares,
            Value = shares * 40,
            ShareType = ShareType.Shares,
            FilingType = FilingType.Form13F,
            Cusip = cusip,
            ListedTicker = listedTicker,
            AccessionNumber = "0001000001-26-000001",
        };

    private System.IO.Compression.ZipArchive Filing(string accession) =>
        new Realtime13FArchiveBuilder().Build([
            new Parsed13FFiling
            {
                Cik = _filer.Cik,
                AccessionNumber = accession,
                FilingDate = Quarter.AddDays(40),
                PeriodOfReport = Quarter,
                FilingManagerName = _filer.Name,
                Holdings =
                [
                    new Parsed13FHolding
                    {
                        Cusip = ClosedCusip,
                        Shares = 5,
                        Value = 250,
                        ShareType = "SH",
                    },
                ],
            },
        ]);

    private EquiblesFinancialDbContext Context()
    {
        var context = fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private HoldingsImportService Importer()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes
            .CreateScope()
            .Returns(_ =>
            {
                var db = Context();
                var services = Substitute.For<IServiceProvider>();
                services.GetService(typeof(EquiblesFinancialDbContext)).Returns(db);
                services
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(db));
                services
                    .GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(db));
                services
                    .GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(db));
                services
                    .GetService(typeof(ProcessedFilingRepository))
                    .Returns(new ProcessedFilingRepository(db));
                services
                    .GetService(typeof(HoldingsImportFailureRepository))
                    .Returns(new HoldingsImportFailureRepository(db));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(services);
                return scope;
            });
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new Dictionary<(Guid, string, DateOnly), decimal>()));
        return new(
            scopes,
            NullLogger<HoldingsImportService>.Instance,
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<IBus>()
        );
    }
}
