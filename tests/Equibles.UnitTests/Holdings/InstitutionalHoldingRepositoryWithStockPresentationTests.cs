using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Holdings;

public class InstitutionalHoldingRepositoryWithStockPresentationTests
{
    private static readonly DateOnly Quarter = new(2026, 6, 30);

    private static EquiblesFinancialDbContext NewNpgsqlContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .EnableServiceProviderCaching(false)
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
    }

    private static EquiblesFinancialDbContext NewInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
    }

    private static InstitutionalHolding Holding(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly reportDate,
        FilingType filingType = FilingType.Form13F
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            FilingDate = reportDate.AddDays(30),
            ReportDate = reportDate,
            FilingType = filingType,
            Shares = 100,
            Value = 1_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"acc-{holder.Cik}-{stock.Id:N}-{reportDate:yyyyMMdd}-{filingType}",
        };

    private static void AssertSingleQueryWithPresentationJoins(string sql)
    {
        sql.Should().NotContain("split-query mode");
        Regex.Matches(sql, @"\bSELECT\b", RegexOptions.IgnoreCase).Count.Should().Be(1);
        Regex
            .IsMatch(
                sql,
                @"LEFT JOIN ""EquityIssuerPresentation"" AS \w+ ON \w+\.""Id"" = \w+\.""EquityIssuerId""",
                RegexOptions.IgnoreCase
            )
            .Should()
            .BeTrue();
        Regex
            .Matches(sql, @"LEFT JOIN ""EquityListing""", RegexOptions.IgnoreCase)
            .Count.Should()
            .Be(2);
        Regex
            .IsMatch(
                sql,
                @"LEFT JOIN ""EquityListing"" AS \w+ ON \w+\.""EquityListingId"" = \w+\.""Id""",
                RegexOptions.IgnoreCase
            )
            .Should()
            .BeTrue();
        Regex
            .IsMatch(
                sql,
                @"LEFT JOIN ""EquityListing"" AS \w+ ON \w+\.""PreviousEquityListingId"" = \w+\.""Id""",
                RegexOptions.IgnoreCase
            )
            .Should()
            .BeTrue();
        sql.Should().NotContain("\"EquitySecurity\"");
    }

    [Fact]
    public void GetByHolderWithStock_TranslatesToSingleQueryWithPresentationLeftJoinsOnly()
    {
        using var db = NewNpgsqlContext();
        var holder = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = "1",
            Name = "Fund",
        };

        var sql = new InstitutionalHoldingRepository(db)
            .GetByHolderWithStock(holder, Quarter)
            .ToQueryString();

        AssertSingleQueryWithPresentationJoins(sql);
        sql.Should().NotContain("\"FilingType\" =");
    }

    [Fact]
    public void Get13FByHolderWithStock_TranslatesToSingleQueryWithPresentationLeftJoinsOnly()
    {
        using var db = NewNpgsqlContext();
        var holder = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = "1",
            Name = "Fund",
        };

        var sql = new InstitutionalHoldingRepository(db)
            .Get13FByHolderWithStock(holder, Quarter)
            .ToQueryString();

        AssertSingleQueryWithPresentationJoins(sql);
        sql.Should().Contain("\"FilingType\" =");
    }

    [Fact]
    public void Get13FByHoldersWithStock_TranslatesToSingleQueryWithPresentationLeftJoinsOnly()
    {
        using var db = NewNpgsqlContext();
        var first = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = "1",
            Name = "First",
        };
        var second = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = "2",
            Name = "Second",
        };

        var sql = new InstitutionalHoldingRepository(db)
            .Get13FByHoldersWithStock([first, second], Quarter)
            .ToQueryString();

        AssertSingleQueryWithPresentationJoins(sql);
        sql.Should().Contain("\"FilingType\" =");
    }

    [Fact]
    public async Task GetByHolderWithStock_LoadsPresentationAndListingsWithoutLazyLoadingProxies()
    {
        await using var db = NewInMemoryContext();
        var (holder, usOnly, standIn, noPresentation) = await SeedHolderPortfolio(db);

        var rows = await new InstitutionalHoldingRepository(db)
            .GetByHolderWithStock(holder, Quarter)
            .ToListAsync();

        rows.Should().HaveCount(4);
        AssertPresentationPopulated(
            rows.Where(r => r.FilingType == FilingType.Form13F).ToList(),
            usOnly,
            standIn,
            noPresentation
        );

        var schedule13G = rows.Single(r => r.FilingType == FilingType.Schedule13G);
        schedule13G.Issuer.Presentation.Should().NotBeNull();
        schedule13G.Issuer.Presentation.Listing.Ticker.Should().Be("MSFT");
        schedule13G.Issuer.Presentation.PreviousListing.Should().BeNull();
    }

    [Fact]
    public async Task Get13FByHolderWithStock_LoadsPresentationAndListingsWithoutLazyLoadingProxies()
    {
        await using var db = NewInMemoryContext();
        var (holder, usOnly, standIn, noPresentation) = await SeedHolderPortfolio(db);

        var rows = await new InstitutionalHoldingRepository(db)
            .Get13FByHolderWithStock(holder, Quarter)
            .ToListAsync();

        rows.Should().OnlyContain(r => r.FilingType == FilingType.Form13F);
        AssertPresentationPopulated(rows, usOnly, standIn, noPresentation);
    }

    [Fact]
    public async Task Get13FByHoldersWithStock_LoadsPresentationAndListingsWithoutLazyLoadingProxies()
    {
        await using var db = NewInMemoryContext();
        var (first, usOnly, standIn, noPresentation) = await SeedHolderPortfolio(db);
        var second = new InstitutionalHolder { Cik = "2", Name = "Second Partners" };
        db.Add(second);
        db.Add(Holding(standIn, second, Quarter));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new InstitutionalHoldingRepository(db)
            .Get13FByHoldersWithStock([first, second], Quarter)
            .ToListAsync();

        rows.Should().HaveCount(4);
        rows.Should().OnlyContain(r => r.FilingType == FilingType.Form13F);
        AssertPresentationPopulated(
            rows.Where(r => r.InstitutionalHolderId == first.Id).ToList(),
            usOnly,
            standIn,
            noPresentation
        );

        var secondRow = rows.Single(r => r.InstitutionalHolderId == second.Id);
        secondRow.Issuer.Presentation.Should().NotBeNull();
        secondRow.Issuer.Presentation.Listing.Ticker.Should().Be("SHOP");
        secondRow.Issuer.Presentation.PreviousListing.Should().NotBeNull();
        secondRow.Issuer.Presentation.PreviousListing.Ticker.Should().Be("SHOPF");
        secondRow.Issuer.Securities.Should().BeEmpty();
        UsEquityDirectory.MainLine(secondRow.Issuer).Ticker.Should().Be("SHOPF");
    }

    private static async Task<(
        InstitutionalHolder Holder,
        EquityIssuer UsOnly,
        EquityIssuer StandIn,
        EquityIssuer NoPresentation
    )> SeedHolderPortfolio(EquiblesFinancialDbContext db)
    {
        var usOnly = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Cik: "0000789019"
        );
        var standIn = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SHOPF",
            Cik: "0001594805"
        );
        Equibles.TestSupport.EquityIssuerSeed.PresentAtHome(standIn, "SHOP");
        var noPresentation = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: null,
            Name: "Unpresented Corp",
            Cik: "0000000099"
        );
        var holder = new InstitutionalHolder { Cik = "1", Name = "First Capital" };

        db.AddRange(usOnly, standIn, noPresentation, holder);
        db.AddRange(
            Holding(usOnly, holder, Quarter),
            Holding(usOnly, holder, Quarter, FilingType.Schedule13G),
            Holding(standIn, holder, Quarter),
            Holding(noPresentation, holder, Quarter)
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        return (holder, usOnly, standIn, noPresentation);
    }

    private static void AssertPresentationPopulated(
        List<InstitutionalHolding> rows,
        EquityIssuer usOnly,
        EquityIssuer standIn,
        EquityIssuer noPresentation
    )
    {
        rows.Should().HaveCount(3);

        var usRow = rows.Single(r => r.EquityIssuerId == usOnly.Id);
        usRow.Issuer.Presentation.Should().NotBeNull();
        usRow.Issuer.Presentation.Listing.Should().NotBeNull();
        usRow.Issuer.Presentation.Listing.Ticker.Should().Be("MSFT");
        usRow.Issuer.Presentation.PreviousListing.Should().BeNull();
        usRow.Issuer.Securities.Should().BeEmpty();
        UsEquityDirectory.MainLine(usRow.Issuer).Ticker.Should().Be("MSFT");

        var standInRow = rows.Single(r => r.EquityIssuerId == standIn.Id);
        standInRow.Issuer.Presentation.Should().NotBeNull();
        standInRow.Issuer.Presentation.Listing.Should().NotBeNull();
        standInRow.Issuer.Presentation.Listing.Ticker.Should().Be("SHOP");
        standInRow.Issuer.Presentation.Listing.MarketCountryCode.Should().Be("CA");
        standInRow.Issuer.Presentation.PreviousListing.Should().NotBeNull();
        standInRow.Issuer.Presentation.PreviousListing.Ticker.Should().Be("SHOPF");
        standInRow.Issuer.Presentation.PreviousListing.MarketCountryCode.Should().Be("US");
        standInRow.Issuer.Securities.Should().BeEmpty();
        UsEquityDirectory.MainLine(standInRow.Issuer).Ticker.Should().Be("SHOPF");

        var noPresentationRow = rows.Single(r => r.EquityIssuerId == noPresentation.Id);
        noPresentationRow.Issuer.Should().NotBeNull();
        noPresentationRow.Issuer.Presentation.Should().BeNull();
        noPresentationRow.Issuer.Securities.Should().BeEmpty();
        UsEquityDirectory.MainLine(noPresentationRow.Issuer).Should().BeNull();
    }
}
