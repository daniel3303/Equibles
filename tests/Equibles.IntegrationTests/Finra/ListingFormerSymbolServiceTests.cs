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

[Collection(ParadeDbCollection.Name)]
public class ListingFormerSymbolServiceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Title = "Common Stock, par value $1.00 per share";

    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    // The listing traded as OLDS until it renamed to NEWS: its issuer stated OLDS on these dates
    // and NEWS from the first, and its first row under NEWS bridges the silence in between.
    private static readonly DateOnly FormerFirst = Today.AddDays(-200);
    private static readonly DateOnly FormerLast = Today.AddDays(-100);
    private static readonly DateOnly CurrentFirst = Today.AddDays(-90);
    private static readonly DateOnly FirstRow = Today.AddDays(-95);

    private ListingFormerSymbolService Service() =>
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

    private async Task<(EquityIssuer Issuer, EquityListing Listing)> SeedRename(
        string formerTitle = Title
    )
    {
        var issuer = EquityIssuerSeed.Create(Cik: "0000990101", Ticker: "NEWS", Name: "Renamed Co");
        DbContext.Add(issuer);
        var listing = NativeListingSeed.ForStock(DbContext, issuer, "NEWS");
        DbContext.AddRange(
            Registration(issuer, "NEWS", Title),
            Registration(issuer, "OLDS", formerTitle),
            Evidence(issuer, "OLDS", FormerFirst),
            Evidence(issuer, "OLDS", FormerLast),
            Evidence(issuer, "NEWS", CurrentFirst),
            new DailyShortVolume
            {
                EquityListingId = listing.Id,
                ListedTicker = "NEWS",
                Date = FirstRow,
                ShortVolume = 1,
                TotalVolume = 2,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return (issuer, listing);
    }

    private static IssuerSecurityRegistration Registration(
        EquityIssuer issuer,
        string symbol,
        string title
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = symbol,
            Title = title,
        };

    private static EquityIssuerTickerEvidence Evidence(
        EquityIssuer issuer,
        string symbol,
        DateOnly filed
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            Ticker = symbol,
            FiledDate = filed,
            SourceDocumentId = Guid.NewGuid(),
            AccessionNumber = $"{issuer.Cik}-{filed:yyMMdd}",
        };

    private async Task<EquityListingFormerSymbol> StoredSpan(Guid listingId) =>
        await DbContext
            .Set<EquityListingFormerSymbol>()
            .AsNoTracking()
            .SingleAsync(row => row.EquityListingId == listingId);

    [Fact]
    public async Task Refresh_CoverPagesProveTheFormerSymbol_RecordsTheSpan()
    {
        var (_, listing) = await SeedRename();

        await Service().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var span = await StoredSpan(listing.Id);
        span.Ticker.Should().Be("OLDS");
        span.HeldFrom.Should().Be(FormerFirst);
        span.HeldThrough.Should().Be(FirstRow.AddDays(-1));
        span.EvidenceSource.Should().Be(ListingFormerSymbolService.EvidenceSource);
    }

    [Fact]
    public async Task Refresh_EarlierStatementFound_MovesTheRecordedSpan()
    {
        var (issuer, listing) = await SeedRename();
        await Service().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();
        var earlierFirst = FormerFirst.AddDays(-60);
        DbContext.Add(Evidence(issuer, "OLDS", earlierFirst));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Service().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var span = await StoredSpan(listing.Id);
        span.HeldFrom.Should().Be(earlierFirst);
        span.HeldThrough.Should().Be(FirstRow.AddDays(-1));
    }

    [Fact]
    public async Task Refresh_ProofGoes_DeletesTheSpanAndKeepsTheFiledRows()
    {
        var (issuer, listing) = await SeedRename();
        await Service().Refresh(CancellationToken.None);
        DbContext.Add(
            new DailyShortVolume
            {
                EquityListingId = listing.Id,
                ListedTicker = "OLDS",
                Date = FormerFirst.AddDays(1),
                ShortVolume = 3,
                TotalVolume = 4,
            }
        );
        // Another issuer turns out to have stated the symbol while the listing's issuer did.
        var other = EquityIssuerSeed.Create(Cik: "0000990102", Ticker: "OTHS", Name: "Other Co");
        DbContext.Add(other);
        DbContext.Add(Evidence(other, "OLDS", FormerFirst.AddDays(20)));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Service().Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        (
            await DbContext
                .Set<EquityListingFormerSymbol>()
                .AnyAsync(row => row.EquityListingId == listing.Id)
        )
            .Should()
            .BeFalse();
        (
            await DbContext
                .Set<DailyShortVolume>()
                .AnyAsync(row => row.EquityListingId == listing.Id && row.ListedTicker == "OLDS")
        )
            .Should()
            .BeTrue("a lost proof only stops further filing");
    }

    [Fact]
    public async Task Refresh_FormerSymbolRegisteredUnderAnotherTitle_RecordsNothing()
    {
        // The issuer's warrants carry a title of their own, so their symbol is not the stock's.
        var (_, listing) = await SeedRename("Warrants, each exercisable for one share");

        await Service().Refresh(CancellationToken.None);

        (
            await DbContext
                .Set<EquityListingFormerSymbol>()
                .AnyAsync(row => row.EquityListingId == listing.Id)
        )
            .Should()
            .BeFalse();
    }
}
