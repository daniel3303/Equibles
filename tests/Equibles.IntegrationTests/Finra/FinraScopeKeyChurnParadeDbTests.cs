using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// ParadeDB-backed pins for the three churn-elimination integrations:
/// symbol-start guards/lifts/moves, former-symbol guards/adds/moves, and listing-merge coverage unions.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinraScopeKeyChurnParadeDbTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static IEnumerable<DateOnly> Weekdays(DateOnly start, DateOnly end)
    {
        for (var date = start; date <= end; date = date.AddDays(1))
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                yield return date;
    }

    [Fact]
    public async Task ListingSymbolStartService_UnresolvedOwedCoverage_SkipsDerivingFalseStart()
    {
        var fund = EquityIssuerSeed.Create(Cik: "0000995001", Ticker: "ISLD", Name: "Island Co");
        var earlier = EquityIssuerSeed.Create(
            Cik: "0000995002",
            Ticker: "ISLO",
            Name: "Earlier Co"
        );
        DbContext.AddRange(fund, earlier);
        var listing = NativeListingSeed.ForStock(DbContext, fund, "ISLD");
        // Seed an older run + a recent 45-session island that looks like a >30-day gap while deep
        // backfill is still owed.
        foreach (
            var date in Weekdays(new DateOnly(2022, 1, 3), new DateOnly(2022, 1, 14))
                .Concat(Weekdays(new DateOnly(2025, 6, 26), new DateOnly(2025, 7, 3)))
        )
        {
            DbContext.Add(
                new DailyShortVolume
                {
                    EquityListingId = listing.Id,
                    ListedTicker = "ISLD",
                    Date = date,
                    ShortVolume = 1,
                    TotalVolume = 2,
                }
            );
        }
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = earlier.Id,
                Ticker = "ISLD",
                FiledDate = new DateOnly(2022, 1, 10),
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000995002-22-000001",
            }
        );
        DbContext.Add(
            new FinraListingCoverage
            {
                Dataset = ShortVolumeImportService.Dataset,
                EquityListingId = listing.Id,
                SourceTicker = "ISLD",
                OwedFrom = new DateOnly(2022, 1, 15),
                OwedThrough = new DateOnly(2025, 6, 25),
                OwedSince = DateTime.UtcNow,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await FundSymbolSeed.SymbolStarts(DbContext, acts: false).Refresh(CancellationToken.None);

        (
            await DbContext
                .Set<EquityListingSymbolStart>()
                .AnyAsync(row => row.EquityListingId == listing.Id)
        )
            .Should()
            .BeFalse("unresolved owed coverage must prevent false symbol-start derivation");
    }

    [Fact]
    public async Task ListingSymbolStartService_LiftWithoutWithdrawalAndMoveEarlier_OweCoverage()
    {
        var fund = EquityIssuerSeed.Create(Cik: "0000995003", Ticker: "LFTN", Name: "Lift Co");
        var earlier = EquityIssuerSeed.Create(
            Cik: "0000995004",
            Ticker: "LFTO",
            Name: "Earlier Co"
        );
        DbContext.AddRange(fund, earlier);
        var listing = NativeListingSeed.ForStock(DbContext, fund, "LFTN");
        foreach (
            var date in Weekdays(new DateOnly(2022, 1, 3), new DateOnly(2022, 1, 14))
                .Concat(Weekdays(new DateOnly(2025, 6, 26), new DateOnly(2025, 7, 3)))
        )
        {
            DbContext.Add(
                new DailyShortVolume
                {
                    EquityListingId = listing.Id,
                    ListedTicker = "LFTN",
                    Date = date,
                    ShortVolume = 1,
                    TotalVolume = 2,
                }
            );
        }
        var evidence = new EquityIssuerTickerEvidence
        {
            EquityIssuerId = earlier.Id,
            Ticker = "LFTN",
            FiledDate = new DateOnly(2022, 1, 10),
            SourceDocumentId = Guid.NewGuid(),
            AccessionNumber = "0000995004-22-000001",
        };
        DbContext.Add(evidence);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // First refresh records the start without withdrawing (WithdrawnFrom == null).
        await FundSymbolSeed.SymbolStarts(DbContext, acts: false).Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        // Remove evidence -> start lifts with WithdrawnFrom == null and STILL owes coverage!
        DbContext.Remove(
            await DbContext
                .Set<EquityIssuerTickerEvidence>()
                .SingleAsync(row => row.Id == evidence.Id)
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await FundSymbolSeed.SymbolStarts(DbContext, acts: false).Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var coverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == listing.Id && row.SourceTicker == "LFTN")
            .ToDictionaryAsync(row => row.Dataset);
        coverage[ShortVolumeImportService.Dataset].OwedFrom.Should().Be(new DateOnly(2018, 8, 1));
        coverage[ShortVolumeImportService.Dataset]
            .OwedThrough.Should()
            .Be(new DateOnly(2025, 6, 25));
        coverage[OffExchangeVolumeImportService.Dataset]
            .OwedFrom.Should()
            .Be(new DateOnly(2018, 7, 26));
        coverage[OffExchangeVolumeImportService.Dataset]
            .OwedThrough.Should()
            .Be(new DateOnly(2025, 6, 25));
    }

    [Fact]
    public async Task ListingFormerSymbolService_AddMoveAndGuard_OwesNewlyCoveredDates()
    {
        const string title = "Common Stock, par value $0.01 per share";
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var formerFirst = today.AddDays(-200);
        var formerLast = today.AddDays(-100);
        var currentFirst = today.AddDays(-90);
        var firstRow = today.AddDays(-95);

        var issuer = EquityIssuerSeed.Create(Cik: "0000995005", Ticker: "RNWN", Name: "Renamed Co");
        DbContext.Add(issuer);
        var listing = NativeListingSeed.ForStock(DbContext, issuer, "RNWN");
        DbContext.AddRange(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "RNWN",
                Title = title,
            },
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "RNWO",
                Title = title,
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "RNWO",
                FiledDate = formerFirst,
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000995005-1",
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "RNWO",
                FiledDate = formerLast,
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000995005-2",
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "RNWN",
                FiledDate = currentFirst,
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000995005-3",
            },
            new DailyShortVolume
            {
                EquityListingId = listing.Id,
                ListedTicker = "RNWN",
                Date = firstRow,
                ShortVolume = 1,
                TotalVolume = 2,
            },
            // Unresolved owed coverage on current ticker RNWN must guard derivation!
            new FinraListingCoverage
            {
                Dataset = ShortVolumeImportService.Dataset,
                EquityListingId = listing.Id,
                SourceTicker = "RNWN",
                OwedFrom = today.AddDays(-300),
                OwedThrough = today.AddDays(-50),
                OwedSince = DateTime.UtcNow,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        ListingFormerSymbolService BuildService() =>
            new(
                new EquityListingRepository(DbContext),
                new EquityIssuerTickerEvidenceRepository(DbContext),
                new IssuerSecurityRegistrationRepository(DbContext),
                new EquityListingFormerSymbolRepository(DbContext),
                new DailyShortVolumeRepository(DbContext),
                new FinraListingCoverageRepository(DbContext),
                new FinraImportPartitionRepository(DbContext),
                TimeProvider.System,
                Substitute.For<ILogger<ListingFormerSymbolService>>()
            );

        // Guarded while RNWN has unresolved owed coverage -> derives nothing.
        await BuildService().Refresh(CancellationToken.None);
        (
            await DbContext
                .Set<EquityListingFormerSymbol>()
                .AnyAsync(row => row.EquityListingId == listing.Id)
        )
            .Should()
            .BeFalse();

        // Clear RNWN's owed range -> now derives RNWO and owes [formerFirst, firstRow - 1] (and -6d weekly)!
        var currentCov = await DbContext
            .Set<FinraListingCoverage>()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == listing.Id
                && row.SourceTicker == "RNWN"
            );
        currentCov.OwedFrom = null;
        currentCov.OwedThrough = null;
        currentCov.OwedSince = null;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildService().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var owed = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == listing.Id && row.SourceTicker == "RNWO")
            .ToDictionaryAsync(row => row.Dataset);
        owed[ShortVolumeImportService.Dataset].OwedFrom.Should().Be(formerFirst);
        owed[ShortVolumeImportService.Dataset].OwedThrough.Should().Be(firstRow.AddDays(-1));
        owed[OffExchangeVolumeImportService.Dataset].OwedFrom.Should().Be(formerFirst.AddDays(-6));
        owed[OffExchangeVolumeImportService.Dataset].OwedThrough.Should().Be(firstRow.AddDays(-1));

        // Clear RNWO's owed range, then add earlier evidence so span moves earlier -> owes ONLY newly gained subrange!
        await DbContext
            .Set<FinraListingCoverage>()
            .Where(row => row.EquityListingId == listing.Id && row.SourceTicker == "RNWO")
            .ExecuteUpdateAsync(set =>
                set.SetProperty(r => r.OwedFrom, (DateOnly?)null)
                    .SetProperty(r => r.OwedThrough, (DateOnly?)null)
                    .SetProperty(r => r.OwedSince, (DateTime?)null)
            );
        var earlierFirst = formerFirst.AddDays(-40);
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "RNWO",
                FiledDate = earlierFirst,
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000995005-4",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildService().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var expanded = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == listing.Id && row.SourceTicker == "RNWO")
            .ToDictionaryAsync(row => row.Dataset);
        expanded[ShortVolumeImportService.Dataset].OwedFrom.Should().Be(earlierFirst);
        expanded[ShortVolumeImportService.Dataset].OwedThrough.Should().Be(formerFirst.AddDays(-1));
        expanded[OffExchangeVolumeImportService.Dataset]
            .OwedFrom.Should()
            .Be(earlierFirst.AddDays(-6));
        expanded[OffExchangeVolumeImportService.Dataset]
            .OwedThrough.Should()
            .Be(formerFirst.AddDays(-1));
    }

    [Fact]
    public async Task ListingMerge_SuccessorFold_UnionsOwedCoverageOntoSurvivor()
    {
        var predecessor = EquityIssuerSeed.Create(
            Cik: "0001995011",
            Ticker: "MRGC",
            Name: "Predecessor Co",
            Active: false,
            DelistedOn: new DateOnly(2026, 10, 29),
            Cusip: "63938C108"
        );
        var shell = EquityIssuerSeed.Create(
            Cik: "0002995012",
            Ticker: "MRGC",
            Name: "Successor Shell",
            Active: true,
            Cusip: "63938D106",
            Isin: "US63938D1063",
            MarketIdentifierCode: "XNYS"
        );
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "sec-successor-registration",
            SourceRecordKey = "0001995011-26-000001",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        DbContext.AddRange(predecessor, shell, evidence);
        var survivorListing = predecessor.Presentation.Listing;
        var retiredListing = shell.Presentation.Listing;
        var earlierSince = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        var laterSince = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        DbContext.AddRange(
            new FinraListingCoverage
            {
                Dataset = ShortVolumeImportService.Dataset,
                EquityListingId = survivorListing.Id,
                SourceTicker = "MRGC",
                OwedFrom = new DateOnly(2026, 9, 10),
                OwedThrough = new DateOnly(2026, 9, 20),
                OwedSince = laterSince,
                UpdatedAt = laterSince,
            },
            new FinraListingCoverage
            {
                Dataset = ShortVolumeImportService.Dataset,
                EquityListingId = retiredListing.Id,
                SourceTicker = "MRGC",
                OwedFrom = new DateOnly(2026, 9, 1),
                OwedThrough = new DateOnly(2026, 10, 1),
                OwedSince = earlierSince,
                UpdatedAt = earlierSince,
            },
            // Only the retired listing has weekly coverage; it must move onto the survivor!
            new FinraListingCoverage
            {
                Dataset = OffExchangeVolumeImportService.Dataset,
                EquityListingId = retiredListing.Id,
                SourceTicker = "MRGC",
                OwedFrom = new DateOnly(2026, 8, 3),
                OwedThrough = new DateOnly(2026, 9, 28),
                OwedSince = earlierSince,
                UpdatedAt = earlierSince,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var manager = new EquityIssuerMergeManager(
            DbContext,
            new EquityIssuerRepository(DbContext),
            []
        );
        var report = await manager.Merge(
            new EquityIssuerMergeRequest
            {
                RetiredIssuerId = shell.Id,
                SurvivingIssuerId = predecessor.Id,
                EvidenceKind = "sec-successor-registration",
                EvidenceSourceRecordIds = [evidence.Id],
                MergedBy = "test",
                Execute = true,
                SuccessorFold = true,
            },
            CancellationToken.None
        );

        report.IsClean.Should().BeTrue(string.Join("; ", report.Refusals));
        var rows = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == survivorListing.Id)
            .ToDictionaryAsync(row => row.Dataset);

        rows[ShortVolumeImportService.Dataset].OwedFrom.Should().Be(new DateOnly(2026, 9, 1));
        rows[ShortVolumeImportService.Dataset].OwedThrough.Should().Be(new DateOnly(2026, 10, 1));
        rows[ShortVolumeImportService.Dataset].OwedSince.Should().Be(earlierSince);
        rows[OffExchangeVolumeImportService.Dataset].OwedFrom.Should().Be(new DateOnly(2026, 8, 3));
        rows[OffExchangeVolumeImportService.Dataset]
            .OwedThrough.Should()
            .Be(new DateOnly(2026, 9, 28));
    }
}
