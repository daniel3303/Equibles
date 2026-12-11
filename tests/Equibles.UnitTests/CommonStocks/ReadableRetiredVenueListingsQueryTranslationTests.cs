using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.CommonStocks;

/// <summary>
/// Pins the shape of the readable withdrawn-line rule in SQL: the alias test is its own EXISTS read from the alias
/// rows, never OR-ed into the ticker test, which scanned every line of the market per candidate.
/// </summary>
public class ReadableRetiredVenueListingsQueryTranslationTests
{
    [Fact]
    public void AliasShadow_IsItsOwnExistsFromTheAliasRows()
    {
        using var ctx = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseNpgsql("Host=localhost;Database=translation-only")
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

        var sql = new EquityIssuerRepository(ctx).GetReadableRetiredVenueListings().ToQueryString();

        sql.Should().Contain("FROM \"EquityListingTickerAlias\"");
        sql.Should().NotContain(" OR EXISTS");
        sql.Should().NotContain("OR (");
    }
}
