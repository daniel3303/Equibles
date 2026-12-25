using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.CommonStocks;

// A list of symbols shows no reply for one of them, so a symbol nobody holds must not pay for the search that words it.
[Collection(ParadeDbCollection.Name)]
public class ListingSymbolResolutionExtensionsFindListingTests(ParadeDbFixture fixture)
    : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var context = fixture.CreateDbContext();
        context.AddRange(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "SHEL",
                Name: "Shell plc ADR",
                Cik: "1306965"
            ),
            Venue("SHEL", "XAMS", "NL", "Shell plc"),
            Venue("MC", "XPAR", "FR", "LVMH"),
            Venue("UCG", "MTAA", "IT", "UniCredit")
        );
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static EquityIssuer Venue(string ticker, string mic, string country, string name)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        issuer.Presentation.Listing.IdentitySourceUrl = "https://example.test/directory";
        return issuer;
    }

    [Theory]
    [InlineData("SHEL", "Shell plc ADR", null)]
    [InlineData("XAMS:SHEL", "Shell plc", "XAMS")]
    [InlineData("XMIL:UCG", "UniCredit", "MTAA")]
    [InlineData("MC.PA", "LVMH", "XPAR")]
    [InlineData("XPAR:SHEL", null, null)]
    [InlineData("ZZZZ", null, null)]
    public async Task FindListing_NamesWhatResolveListingNames(
        string symbol,
        string issuer,
        string venue
    )
    {
        await using var context = fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);

        var found = await repository.FindListing(symbol);
        var resolved = await repository.ResolveListing(symbol);

        (found.Stock?.Name, found.Venue?.MarketIdentifierCode).Should().Be((issuer, venue));
        found.Should().Be((resolved.Stock, resolved.Venue));
    }

    [Fact]
    public async Task FindListing_SymbolNobodyHolds_LeavesTheOtherExchangesUnread()
    {
        var found = await Reads(repository => repository.FindListing("XPAR:SHEL"));
        var resolved = await Reads(repository => repository.ResolveListing("XPAR:SHEL"));

        resolved.Take(found.Count).Should().Equal(found);
        found.Count.Should().BeLessThan(resolved.Count);
    }

    private async Task<List<string>> Reads(Func<EquityIssuerRepository, Task> lookup)
    {
        var reads = new ReadLog();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(reads)
        );
        await lookup(new EquityIssuerRepository(context));
        return reads.Statements;
    }

    private sealed class ReadLog : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Statements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
