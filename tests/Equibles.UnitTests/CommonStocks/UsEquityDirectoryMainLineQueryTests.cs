using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Equibles.UnitTests.CommonStocks;

public class UsEquityDirectoryMainLineQueryTests
{
    [Fact]
    public async Task MainLine_ReadInsideAQuery_AnswersAsItDoesInMemory()
    {
        await using var context = Context(options =>
            options.UseInMemoryDatabase(Guid.NewGuid().ToString())
        );
        var usPresented = Company("AAAF", home: null);
        var homePresented = Company("BBBF", home: "BBB");
        homePresented.Presentation.PreviousListing = homePresented.Presentation.Listing;
        homePresented.Presentation.Listing = Line(homePresented, "XTSE", "CA");
        var homeOnly = Company(us: null, home: "CCC");
        // The company went back to its US line: the home line is the previous one now.
        var returned = Company("DDDF", home: "DDD");
        returned.Presentation.PreviousListing = Line(returned, "XTSE", "CA");
        var issuers = new[] { usPresented, homePresented, homeOnly, returned };
        context.AddRange(issuers);
        await context.SaveChangesAsync();

        var read = await context
            .Set<EquityIssuer>()
            .Where(issuer => UsEquityDirectory.MainLine(issuer) != null)
            .OrderBy(issuer => UsEquityDirectory.MainLine(issuer).Ticker)
            .Select(issuer => new
            {
                issuer.Id,
                UsEquityDirectory.MainLine(issuer).Ticker,
                Line = UsEquityDirectory.MainLine(issuer).Id,
                UsEquityDirectory.MainLine(issuer).Security.Cusip,
                Siblings = UsEquityDirectory
                    .MainLine(issuer)
                    .Security.Listings.Count(listing => listing.Active),
            })
            .ToListAsync();

        read.Select(row => row.Ticker).Should().Equal("AAAF", "BBBF", "CCC", "DDDF");
        foreach (var row in read)
        {
            var line = UsEquityDirectory.MainLine(issuers.Single(issuer => issuer.Id == row.Id));
            row.Should()
                .Be(
                    new
                    {
                        row.Id,
                        line.Ticker,
                        Line = line.Id,
                        line.Security.Cusip,
                        Siblings = line.Security.Listings.Count,
                    }
                );
        }
    }

    [Fact]
    public async Task MainUsLineAndDollarCap_AnswerAlikeInMemoryAndInQueries()
    {
        await using var context = Context(options =>
            options.UseInMemoryDatabase(Guid.NewGuid().ToString())
        );
        var usPresented = Company(us: "AAAF", home: "AAA");
        var homePresented = Company(us: "BBBF", home: "BBB");
        homePresented.Presentation.PreviousListing = homePresented.Presentation.Listing;
        homePresented.Presentation.Listing = Line(homePresented, "XTSE", "CA");
        var homeOnly = Company(us: null, home: "CCC");
        var issuers = new[] { usPresented, homePresented, homeOnly };
        foreach (var security in issuers.SelectMany(issuer => issuer.Securities))
            security.MarketCapitalization = 7;
        context.AddRange(issuers);
        await context.SaveChangesAsync();

        (
            await context
                .Set<EquityListing>()
                .Where(listing => UsEquityDirectory.IsMainUsLine(listing))
                .Select(listing => listing.Ticker)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo("AAAF", "BBBF");
        issuers
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Where(UsEquityDirectory.IsMainUsLine)
            .Select(listing => listing.Ticker)
            .Should()
            .BeEquivalentTo("AAAF", "BBBF");
        var caps = await context
            .Set<EquityIssuer>()
            .Select(issuer => new
            {
                issuer.Id,
                Cap = UsEquityDirectory.DollarMarketCapitalization(issuer),
            })
            .ToDictionaryAsync(row => row.Id, row => row.Cap);
        issuers.Select(issuer => caps[issuer.Id]).Should().Equal(7, 0, 0);
        issuers.Select(UsEquityDirectory.DollarMarketCapitalization).Should().Equal(7, 0, 0);
        // An entity the caller holds is read once, before the query, however little of its graph exists.
        (
            await context
                .Set<EquityListing>()
                .Where(listing => listing.Id == UsEquityDirectory.MainLine(homeOnly).Id)
                .CountAsync()
        )
            .Should()
            .Be(1);
    }

    // A directory rule keeps the healthy line it left as the previous one, also between two US lines.
    [Fact]
    public async Task IsMainUsLine_MovedFromOneUsLineToAnother_IsOneLineInMemoryAndInQueries()
    {
        await using var context = Context(options =>
            options.UseInMemoryDatabase(Guid.NewGuid().ToString())
        );
        var moved = Company(us: "OLDF", home: null);
        var old = moved.Presentation.Listing;
        UsEquityDirectory.SelectPrimary(moved, "NEWF");
        moved.Presentation.PreviousListing = old;
        context.Add(moved);
        await context.SaveChangesAsync();
        moved.Presentation.PreviousEquityListingId.Should().Be(old.Id);

        var inQuery = await context
            .Set<EquityListing>()
            .Where(listing => UsEquityDirectory.IsMainUsLine(listing))
            .Select(listing => listing.Ticker)
            .ToListAsync();

        inQuery.Should().Equal("NEWF");
        moved
            .Securities.SelectMany(security => security.Listings)
            .Where(UsEquityDirectory.IsMainUsLine)
            .Select(listing => listing.Ticker)
            .Should()
            .Equal(inQuery);
    }

    [Fact]
    public void MainLine_ReadInsideAQuery_IsAnsweredByTheDatabase()
    {
        using var context = Context(options =>
            options.UseNpgsql("Host=localhost;Database=translation-only")
        );

        var sql = context
            .Set<EquityIssuer>()
            .Where(issuer =>
                UsEquityDirectory.MainLine(issuer).Active
                && UsEquityDirectory.MainLine(issuer).Security.MarketCapitalization > 0
                && UsEquityDirectory
                    .MainLine(issuer)
                    .Security.Listings.Any(listing => listing.Active)
            )
            .Select(issuer => new
            {
                issuer.Id,
                UsEquityDirectory.MainLine(issuer).Ticker,
                Line = UsEquityDirectory.MainLine(issuer),
            })
            .ToQueryString();

        sql.Should().Contain("CASE").And.Contain("PreviousEquityListingId");
    }

    // A scope's own context over the same store: a second expander would give it another service provider, and an empty store.
    [Fact]
    public async Task ContextBuiltFromAnothersOptions_ReadsTheSameStore()
    {
        var modules = new IModuleConfiguration[] { new CommonStocksModuleConfiguration() };
        await using var first = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            modules
        );
        first.Add(Company("AAAF", home: null));
        await first.SaveChangesAsync();

        await using var second = new EquiblesFinancialDbContext(
            (DbContextOptions<EquiblesFinancialDbContext>)first.GetService<IDbContextOptions>(),
            modules
        );

        (await second.Set<EquityIssuer>().CountAsync()).Should().Be(1);
    }

    private static EquityIssuer Company(string us, string home)
    {
        var issuer = new EquityIssuer { Name = us ?? home };
        if (us != null)
            UsEquityDirectory.SelectPrimary(issuer, us);
        if (home != null)
        {
            var security = new EquitySecurity { Issuer = issuer, Cusip = home + "-CUSIP" };
            var listing = new EquityListing
            {
                Security = security,
                Ticker = home,
                MarketCountryCode = "CA",
                MarketIdentifierCode = "XTSE",
            };
            security.Listings.Add(listing);
            issuer.Securities.Add(security);
            issuer.Presentation ??= new EquityIssuerPresentation
            {
                Issuer = issuer,
                Listing = listing,
            };
        }
        return issuer;
    }

    private static EquityListing Line(EquityIssuer issuer, string code, string country) =>
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(line => line.MarketIdentifierCode == code && line.MarketCountryCode == country);

    private static EquiblesFinancialDbContext Context(
        Action<DbContextOptionsBuilder<EquiblesFinancialDbContext>> provider
    )
    {
        var options =
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>().EnableServiceProviderCaching(
                false
            );
        provider(options);
        return new EquiblesFinancialDbContext(
            options.Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
    }
}
