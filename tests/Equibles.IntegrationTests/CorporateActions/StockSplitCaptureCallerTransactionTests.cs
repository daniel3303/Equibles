using System.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CorporateActions;

// The in-memory provider has no transactions, so only PostgreSQL shows who commits a capture.
[Collection(ParadeDbCollection.Name)]
public class StockSplitCaptureCallerTransactionTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Effective = new(2026, 9, 3);

    [Fact]
    public async Task CaptureForListing_CallerTransaction_IsInvisibleUntilTheCallerCommits()
    {
        var issuer = await Seed();
        await using var transaction = await DbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted
        );

        (await Capture(issuer, issuer.Presentation.EquityListingId)).Should().Be(1);

        DbContext.Database.CurrentTransaction.Should().BeSameAs(transaction);
        (await CommittedSplits()).Should().BeEmpty();
        await transaction.CommitAsync();
        (await CommittedSplits()).Should().ContainSingle(split => split.EffectiveDate == Effective);
    }

    [Fact]
    public async Task CaptureForListing_CallerRollsBack_LeavesNoSplit()
    {
        var issuer = await Seed();
        await using (
            var transaction = await DbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted
            )
        )
        {
            (await Capture(issuer, issuer.Presentation.EquityListingId)).Should().Be(1);
            await transaction.RollbackAsync();
        }

        (await CommittedSplits()).Should().BeEmpty();
    }

    [Fact]
    public async Task CaptureForListing_RefusedInCallerTransaction_KeepsTheCallersOtherWrites()
    {
        var issuer = await Seed();
        await using var transaction = await DbContext.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted
        );
        await DbContext
            .Set<EquityIssuer>()
            .Where(row => row.Id == issuer.Id)
            .ExecuteUpdateAsync(row =>
                row.SetProperty(stock => stock.Website, "https://caller.example")
            );

        (await Capture(issuer, Guid.NewGuid())).Should().Be(0);

        await transaction.CommitAsync();
        (await CommittedSplits()).Should().BeEmpty();
        await using var reader = Fixture.CreateDbContext();
        (
            await reader
                .Set<EquityIssuer>()
                .Where(row => row.Id == issuer.Id)
                .Select(row => row.Website)
                .SingleAsync()
        )
            .Should()
            .Be("https://caller.example");
    }

    private async Task<EquityIssuer> Seed()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CLTX");
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return issuer;
    }

    private Task<int> Capture(EquityIssuer issuer, Guid listingId) =>
        new StockSplitCaptureManager(
            new StockSplitRepository(DbContext),
            new EquityIssuerRepository(DbContext)
        ).CaptureForListing(
            issuer.Id,
            listingId,
            "CLTX",
            [
                new CapturedSplit
                {
                    EffectiveDate = Effective,
                    Numerator = 2m,
                    Denominator = 1m,
                    Source = StockSplitSource.External,
                },
            ]
        );

    private async Task<List<StockSplit>> CommittedSplits()
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader.Set<StockSplit>().AsNoTracking().ToListAsync();
    }
}
