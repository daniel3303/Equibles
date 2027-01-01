using System.Data.Common;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Prices;

/// <summary>
/// Proves the migrated covering index answers the 13F valuation's close windows index-only: bars
/// are stored in date order, so on the live table every heap fetch is a random read of its own.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StoredStockPriceProviderIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ClosingPriceWindow_ScansTheCoveringIndexOnly()
    {
        var issuers = Enumerable
            .Range(0, 300)
            .Select(index => EquityIssuerSeed.Create(Ticker: $"T{index}", Name: $"Issuer {index}"))
            .ToList();
        var firstDay = new DateOnly(2026, 1, 1);
        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuers);
            var listings = issuers
                .Select(issuer => NativeListingSeed.ForStock(db, issuer))
                .ToList();
            db.AddRange(
                // Day by day across every listing, as the daily import writes them, so one
                // listing's bars spread across the heap.
                from day in Enumerable.Range(0, 120)
                from listing in listings
                select new EquityDailyStockPrice
                {
                    Listing = listing,
                    SourceTicker = listing.Ticker,
                    Date = firstDay.AddDays(day),
                    Close = 10m + day,
                    Volume = 1_000,
                }
            );
            await db.SaveChangesAsync();
        }
        await fixture.SettleForIndexOnlyReadsAsync("EquityDailyStockPrice");
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var date = firstDay.AddDays(90);

        var prices = await new StoredStockPriceProvider(context).GetClosingPrices(
            issuers.Take(20).Select(issuer => (issuer.Id, (string)null, date))
        );

        prices.Should().HaveCount(20).And.OnlyContain(price => price.Value == 100m);
        capture.Commands.Should().HaveCount(2);

        var metadata = capture.Commands[0];
        metadata.Text.Should().NotContain("\"EquityDailyStockPrice\"");
        var metadataPlan = await Explain(metadata);
        metadataPlan.Should().NotContain("EquityDailyStockPrice");

        var window = capture.Commands[1];
        window.Text.Should().Contain("FROM \"EquityDailyStockPrice\"");
        Regex.IsMatch(window.Text, @"\bJOIN\b", RegexOptions.IgnoreCase).Should().BeFalse();
        var plan = await Explain(window);
        plan.Should()
            .Contain("Index Only Scan using \"IX_EquityDailyStockPrice_ListingSeries\"")
            .And.NotContain("Seq Scan on \"EquityDailyStockPrice\"");
    }

    [Fact]
    public async Task GetClosingPrices_MultipleDates_HoistsMetadataOnceAndQueriesPricesWithoutJoins()
    {
        var issuers = Enumerable
            .Range(0, 300)
            .Select(index =>
                EquityIssuerSeed.Create(
                    Ticker: $"P{index}",
                    Name: $"Issuer {index}",
                    SecondaryTickers: index < 20 ? [$"S{index}"] : null
                )
            )
            .ToList();
        var foreignOnlyIssuer = EquityIssuerSeed.Create(
            Ticker: "FORN",
            Name: "Foreign Only Issuer",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON"
        );
        var firstDay = new DateOnly(2026, 1, 1);

        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuers);
            db.Add(foreignOnlyIssuer);
            var primaryListings = issuers
                .Select(issuer => NativeListingSeed.ForStock(db, issuer))
                .ToList();
            var secondaryListings = issuers
                .Take(20)
                .Select((issuer, index) => NativeListingSeed.ForStock(db, issuer, $"S{index}"))
                .ToList();
            var allListings = primaryListings.Concat(secondaryListings).ToList();
            db.AddRange(
                from day in Enumerable.Range(0, 120)
                from listing in allListings
                select new EquityDailyStockPrice
                {
                    Listing = listing,
                    SourceTicker = listing.Ticker,
                    Date = firstDay.AddDays(day),
                    Close = listing.Ticker.StartsWith('S') ? 1000m + day : 10m + day,
                    Volume = 1_000,
                }
            );
            await db.SaveChangesAsync();
        }
        await fixture.SettleForIndexOnlyReadsAsync("EquityDailyStockPrice");

        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var date1 = firstDay.AddDays(30);
        var date2 = firstDay.AddDays(60);
        var date3 = firstDay.AddDays(90);
        var dateWithNoEligibleListings = firstDay.AddDays(100);

        var requests = issuers
            .Take(10)
            .Select(issuer => (issuer.Id, (string)null, date1))
            .Concat(issuers.Take(10).Select(issuer => (issuer.Id, (string)null, date2)))
            .Concat(issuers.Take(10).Select((issuer, index) => (issuer.Id, $"S{index}", date2)))
            .Concat(issuers.Take(10).Select((issuer, index) => (issuer.Id, $"S{index}", date3)))
            .Append((foreignOnlyIssuer.Id, (string)null, dateWithNoEligibleListings))
            .ToList();

        var prices = await new StoredStockPriceProvider(context).GetClosingPrices(requests);

        prices.Should().HaveCount(40);
        prices[(issuers[0].Id, null, date1)].Should().Be(40m);
        prices[(issuers[0].Id, null, date2)].Should().Be(70m);
        prices[(issuers[0].Id, "S0", date2)].Should().Be(1060m);
        prices[(issuers[0].Id, "S0", date3)].Should().Be(1090m);
        prices.Should().NotContainKey((foreignOnlyIssuer.Id, null, dateWithNoEligibleListings));

        // Exactly 1 hoisted metadata query across all 4 dates + 1 price query per eligible date
        // (0 for the date whose only requested issuer has no US listing).
        var metadataCommands = capture
            .Commands.Where(command => !command.Text.Contains("\"EquityDailyStockPrice\""))
            .ToList();
        var priceCommands = capture
            .Commands.Where(command => command.Text.Contains("\"EquityDailyStockPrice\""))
            .ToList();

        metadataCommands.Should().ContainSingle();
        priceCommands.Should().HaveCount(3);

        var metadataPlan = await Explain(metadataCommands[0]);
        metadataPlan.Should().NotContain("EquityDailyStockPrice");

        foreach (var priceCommand in priceCommands)
        {
            priceCommand.Text.Should().Contain("FROM \"EquityDailyStockPrice\"");
            Regex
                .IsMatch(priceCommand.Text, @"\bJOIN\b", RegexOptions.IgnoreCase)
                .Should()
                .BeFalse();
            var pricePlan = await Explain(priceCommand);
            pricePlan
                .Should()
                .MatchRegex(@"Index (Only )?Scan using ""IX_EquityDailyStockPrice_ListingSeries""")
                .And.NotContain("Seq Scan on \"EquityDailyStockPrice\"");
        }
    }

    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
            explain.Parameters.Add(parameter.Clone());
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
            lines.Add(reader.GetString(0));
        return string.Join('\n', lines);
    }

    private sealed record CapturedCommand(string Text, List<NpgsqlParameter> Parameters);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(
                new CapturedCommand(
                    command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()
                )
            );
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
