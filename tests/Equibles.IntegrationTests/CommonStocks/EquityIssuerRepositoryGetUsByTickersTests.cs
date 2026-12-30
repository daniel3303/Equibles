using System.Data.Common;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.ParadeDB.EntityFrameworkCore;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// Verifies <see cref="EquityIssuerRepository.GetUsByTickers"/> on PostgreSQL: behavior parity,
/// eager navigation loading without lazy-load proxies, caller composition, SQL shape, and index
/// plan stability (custom and generic plans across all split-query legs).
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EquityIssuerRepositoryGetUsByTickersTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const int ScaleIssuers = 52_000;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetUsByTickers_MatchesExpectedDirectoryUniverseAndParityEdgeCases()
    {
        var primary = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc", Cik: "0000320193");
        var secondary = EquityIssuerSeed.Create(
            Ticker: "GOOG",
            Name: "Alphabet Inc",
            Cik: "0001652044",
            SecondaryTickers: ["GOOGL"]
        );
        var referenceOnly = EquityIssuerSeed.Create(
            Ticker: "MAIN",
            Name: "Reference Corp",
            Cik: "0000000101",
            ReferenceTickers: ["REFONLY"]
        );
        var directoryOnly = EquityIssuerSeed.Create(
            Ticker: "DIRONLY",
            Name: "Directory Corp",
            Cik: "0000000102"
        );
        var unlistedListing = EquityIssuerSeed.Create(
            Ticker: "BASE",
            Name: "Unlisted Sibling Corp",
            Cik: "0000000103"
        );
        unlistedListing
            .Securities[0]
            .Listings.Add(
                new EquityListing
                {
                    Security = unlistedListing.Securities[0],
                    EquitySecurityId = unlistedListing.Securities[0].Id,
                    Ticker = "UNLISTED",
                    MarketCountryCode = "US",
                    IsDirectoryListed = false,
                    IsReferenceListed = false,
                }
            );
        var homePresented = EquityIssuerSeed.Create(
            Ticker: "HOMEUS",
            Name: "Home Presented Ltd",
            Cik: "0000000104"
        );
        EquityIssuerSeed.PresentAtHome(homePresented, "HOMECA");
        var nonUsOnly = EquityIssuerSeed.Create(
            Ticker: "PARIS",
            Name: "Paris SA",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        nonUsOnly.Presentation.Listing.IdentitySourceUrl = "https://example.test/paris";
        var delisted = EquityIssuerSeed.Create(
            Ticker: "GONE",
            Name: "Delisted Corp",
            Cik: "0000000105",
            Active: false
        );

        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(
                primary,
                secondary,
                referenceOnly,
                directoryOnly,
                unlistedListing,
                homePresented,
                nonUsOnly,
                delisted
            );
            await seed.SaveChangesAsync();
        }

        await using var context = fixture.CreateDbContext();
        var sut = new EquityIssuerRepository(context);

        // Multi-ticker batch with primary, secondary, directory-only, reference-only, home-presented,
        // non-US, unlisted, delisted, duplicate, and wrong-case symbols.
        var batch = await sut.GetUsByTickers([
                "AAPL",
                "AAPL",
                "GOOG",
                "GOOGL",
                "REFONLY",
                "DIRONLY",
                "UNLISTED",
                "HOMEUS",
                "HOMECA",
                "PARIS",
                "GONE",
                "aapl",
                "MISSING",
            ])
            .ToListAsync();

        batch
            .Select(issuer => issuer.Id)
            .Should()
            .BeEquivalentTo([
                primary.Id,
                secondary.Id,
                referenceOnly.Id,
                directoryOnly.Id,
                homePresented.Id,
            ]);
        // Duplicate input tickers and multiple matching listings on the same issuer must not duplicate rows.
        batch.Should().OnlyHaveUniqueItems(issuer => issuer.Id);

        (await sut.GetUsByTickers(["aapl"]).ToListAsync()).Should().BeEmpty();
        (await sut.GetUsByTickers([]).ToListAsync()).Should().BeEmpty();
        (await sut.GetUsByTickers(["UNLISTED", "HOMECA", "PARIS", "GONE"]).ToListAsync())
            .Should()
            .BeEmpty();
        (
            await sut.GetUsByTickers(new HashSet<string> { "AAPL", "REFONLY" })
                .Select(issuer => issuer.Id)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo([primary.Id, referenceOnly.Id]);
    }

    [Fact]
    public async Task GetUsByTickers_EagerLoadsFullGraphWithoutLazyLoadingProxies()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "GOOG",
            Name: "Alphabet Inc",
            Cik: "0001652044",
            SecondaryTickers: ["GOOGL"]
        );
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            await seed.SaveChangesAsync();
        }

        await using var context = CreateNonProxyDbContext();
        var sut = new EquityIssuerRepository(context);

        var loaded = await sut.GetUsByTickers(["GOOGL"]).SingleAsync();

        loaded.GetType().Should().Be(typeof(EquityIssuer));
        context.Entry(loaded).Reference(i => i.Presentation).IsLoaded.Should().BeTrue();
        loaded.Presentation.Should().NotBeNull();
        loaded.Presentation.GetType().Should().Be(typeof(EquityIssuerPresentation));

        context.Entry(loaded.Presentation).Reference(p => p.Listing).IsLoaded.Should().BeTrue();
        loaded.Presentation.Listing.Should().NotBeNull();
        loaded.Presentation.Listing.GetType().Should().Be(typeof(EquityListing));

        context
            .Entry(loaded.Presentation.Listing)
            .Reference(l => l.Security)
            .IsLoaded.Should()
            .BeTrue();
        loaded.Presentation.Listing.Security.Should().NotBeNull();
        loaded.Presentation.Listing.Security.GetType().Should().Be(typeof(EquitySecurity));

        context.Entry(loaded).Collection(i => i.Securities).IsLoaded.Should().BeTrue();
        loaded.Securities.Should().NotBeEmpty();
        foreach (var security in loaded.Securities)
        {
            security.GetType().Should().Be(typeof(EquitySecurity));
            context.Entry(security).Collection(s => s.Listings).IsLoaded.Should().BeTrue();
            security.Listings.Should().NotBeEmpty();
            security.Listings.Should().OnlyContain(l => l.GetType() == typeof(EquityListing));
        }
    }

    [Fact]
    public async Task GetUsByTickers_ComposesWithSelectWhereAsNoTrackingAndSubqueries()
    {
        var withCik = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc", Cik: "0000320193");
        var withoutCik = EquityIssuerSeed.Create(Ticker: "NOCIK", Name: "No CIK Corp", Cik: null);
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(withCik, withoutCik);
            await seed.SaveChangesAsync();
        }

        await using var context = CreateNonProxyDbContext();
        var sut = new EquityIssuerRepository(context);

        var filteredIds = await sut.GetUsByTickers(["AAPL", "NOCIK"])
            .Where(issuer => issuer.Cik != null)
            .Select(issuer => issuer.Id)
            .ToListAsync();
        filteredIds.Should().Equal(withCik.Id);

        var allowed = sut.GetUsByTickers(["AAPL", "NOCIK"]).Select(issuer => issuer.Id);
        var composed = await sut.GetIssuerRows()
            .Where(issuer => allowed.Contains(issuer.Id) && issuer.Cik == null)
            .Select(issuer => issuer.Id)
            .ToListAsync();
        composed.Should().Equal(withoutCik.Id);

        var untracked = await sut.GetUsByTickers(["AAPL"]).AsNoTracking().SingleAsync();
        context.Entry(untracked).State.Should().Be(EntityState.Detached);
        untracked.Presentation.Listing.Ticker.Should().Be("AAPL");
        untracked
            .Securities.SelectMany(s => s.Listings)
            .Should()
            .ContainSingle(l => l.Ticker == "AAPL");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task GetUsByTickers_UsesListingDrivenJoinAndTickerIndexAcrossAllSplitQueryLegs(
        int requestedCount
    )
    {
        await SeedScaleDirectory();
        var tickers = Enumerable.Range(1, requestedCount).Select(i => $"T{i * 100}").ToArray();
        var capture = new CommandCapture();

        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var sut = new EquityIssuerRepository(context);

        var results = await sut.GetUsByTickers(tickers).ToListAsync();

        results.Should().HaveCount(requestedCount);
        capture.Commands.Should().HaveCount(3);

        for (var i = 0; i < capture.Commands.Count; i++)
        {
            var command = capture.Commands[i];

            command.Text.Should().Contain("INNER JOIN (");
            command.Text.Should().Contain("SELECT DISTINCT");
            command.Text.Should().Contain("FROM \"EquityListing\"");
            command.Text.Should().NotContain("EXISTS (");

            var customPlan = await ExplainCustom(command);
            AssertIndexedPlan(customPlan, $"leg {i + 1} custom plan");

            var genericPlan = await ExplainGeneric(command, i);
            AssertIndexedPlan(genericPlan, $"leg {i + 1} generic plan");
        }
    }

    private static void AssertIndexedPlan(string plan, string label)
    {
        plan.Should().Contain("IX_EquityListing_MarketCountryCode_Ticker", label);
        plan.Should().NotContain("Seq Scan on \"EquityIssuer\"", label);
        plan.Should().NotContain("Seq Scan on \"EquityListing\"", label);
    }

    private EquiblesFinancialDbContext CreateNonProxyDbContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql(
                fixture.ConnectionString,
                npgsql =>
                {
                    npgsql.UseVector();
                    npgsql.UseParadeDb();
                    npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                }
            )
            .EnableServiceProviderCaching(false)
            .Options;

        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
    }

    private async Task SeedScaleDirectory()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = $"""
            INSERT INTO "EquityIssuer" ("Id", "Name")
            SELECT md5('issuer' || i)::uuid, 'Company ' || i FROM generate_series(1, {ScaleIssuers}) i;
            INSERT INTO "EquitySecurity" ("Id", "EquityIssuerId", "SecurityType")
            SELECT md5('security' || i)::uuid, md5('issuer' || i)::uuid, 0
            FROM generate_series(1, {ScaleIssuers}) i;
            INSERT INTO "EquityListing" ("Id", "EquitySecurityId", "Ticker", "Active", "MarketCountryCode", "IsDirectoryListed")
            SELECT md5('listing' || i)::uuid, md5('security' || i)::uuid, 'T' || i, TRUE, 'US', TRUE
            FROM generate_series(1, {ScaleIssuers}) i;
            INSERT INTO "EquityIssuerPresentation" ("EquityIssuerId", "EquityListingId")
            SELECT md5('issuer' || i)::uuid, md5('listing' || i)::uuid
            FROM generate_series(1, {ScaleIssuers}) i;
            ANALYZE "EquityIssuer", "EquitySecurity", "EquityListing", "EquityIssuerPresentation";
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ExplainCustom(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
            explain.Parameters.Add(parameter.Clone());
        return await ReadPlan(explain);
    }

    private async Task<string> ExplainGeneric(CapturedCommand command, int legIndex)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (
            var setMode = new NpgsqlCommand("SET plan_cache_mode = force_generic_plan;", connection)
        )
            await setMode.ExecuteNonQueryAsync();

        var positionalSql = command.Text;
        var paramTypes = new List<string>();
        var executeArgs = new List<string>();
        for (var p = 0; p < command.Parameters.Count; p++)
        {
            var param = command.Parameters[p];
            var name = param.ParameterName.StartsWith('@')
                ? param.ParameterName
                : "@" + param.ParameterName;
            positionalSql = Regex.Replace(positionalSql, Regex.Escape(name) + @"\b", $"${p + 1}");
            if (param.Value is string[] array)
            {
                paramTypes.Add("text[]");
                var escaped = string.Join(
                    ", ",
                    array.Select(value => $"'{value.Replace("'", "''")}'")
                );
                executeArgs.Add($"ARRAY[{escaped}]::text[]");
            }
            else
            {
                throw new InvalidOperationException(
                    $"Unexpected parameter {name} of type {param.Value?.GetType().Name ?? "null"}."
                );
            }
        }

        var stmt = $"get_us_by_tickers_leg_{legIndex}";
        var prepareSql =
            paramTypes.Count > 0
                ? $"PREPARE {stmt} ({string.Join(", ", paramTypes)}) AS {positionalSql};"
                : $"PREPARE {stmt} AS {positionalSql};";
        await using (var prepare = new NpgsqlCommand(prepareSql, connection))
            await prepare.ExecuteNonQueryAsync();

        var executeSql =
            executeArgs.Count > 0
                ? $"EXPLAIN EXECUTE {stmt}({string.Join(", ", executeArgs)});"
                : $"EXPLAIN EXECUTE {stmt};";
        await using var explain = new NpgsqlCommand(executeSql, connection);
        return await ReadPlan(explain);
    }

    private static async Task<string> ReadPlan(NpgsqlCommand explain)
    {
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
