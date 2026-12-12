using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Mcp.Contracts;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// Pins that <c>GetTopHolders</c> serves only 13F holdings. A filer can also have a
/// Schedule 13D/G row in the same table (beneficial-ownership disclosure) whose event
/// ReportDate coincides with the 13F quarter end — Vanguard Capital Management LLC files
/// both, so its real 13F-HR Apple holding (953,847,648, DFND) and its Schedule 13G
/// sole-dispositive-power figure (1,099,168,953) sat in the table at 2026-03-31. The
/// per-stock top-holders query did not filter by filing type, so the same filer rendered
/// twice and its institutional ownership double-counted (GH-4449). The holder-portfolio and
/// market-wide surfaces were already made 13F-only (GH-3690); this pins the remaining
/// per-stock holder surface.
/// </summary>
public class InstitutionalHoldingsToolsGetTopHoldersExcludes13DGTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new ErrorsModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    [Fact]
    public async Task GetTopHolders_FilerHasBoth13FAnd13GAtSameDate_ExcludesThe13GRow()
    {
        await using var db = NewDb();

        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var vanguardCapital = new InstitutionalHolder
        {
            Cik = "0002100119",
            Name = "VANGUARD CAPITAL MANAGEMENT LLC",
        };
        db.AddRange(apple, vanguardCapital);

        var quarterEnd = new DateOnly(2026, 3, 31);

        // The real 13F-HR holding — investment discretion DFND ("Defined").
        db.Add(
            MakeHolding(
                vanguardCapital,
                apple,
                quarterEnd,
                FilingType.Form13F,
                InvestmentDiscretion.Defined,
                shares: 953_847_648,
                value: 242_077_000_000,
                accession: "13f-hr"
            )
        );
        // The Schedule 13G beneficial-ownership row — sole dispositive power, larger than the
        // 13F holding. Its ReportDate lands on the same 2026-03-31 quarter end, so an
        // unfiltered per-stock query returns it alongside the 13F holding.
        db.Add(
            MakeHolding(
                vanguardCapital,
                apple,
                quarterEnd,
                FilingType.Schedule13G,
                InvestmentDiscretion.Sole,
                shares: 1_099_168_953,
                value: 278_958_100_000,
                accession: "sc-13g"
            )
        );
        var principal = MakeHolding(
            vanguardCapital,
            apple,
            quarterEnd,
            FilingType.Form13F,
            InvestmentDiscretion.Sole,
            shares: 9_000_000_000L,
            value: 45_000_000L,
            accession: "principal"
        );
        principal.ShareType = ShareType.Principal;
        db.Add(principal);
        await db.SaveChangesAsync();

        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(db),
            new InstitutionalHolderRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(db),
                new StockSplitRepository(db)
            ),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InstitutionalHoldingsTools>>()
        );

        var output = await sut.GetTopHolders("AAPL");

        // The real 13F holding is served (guards against a false pass on an error string).
        output.Should().Contain("953,847,648");
        // The Schedule 13G sole-dispositive-power figure must never render as a holding row.
        output.Should().NotContain("1,099,168,953");
        output.Should().NotContain("9,000,000,000");
        // The filer appears exactly once, not twice.
        CountOccurrences(output, "VANGUARD CAPITAL MANAGEMENT LLC").Should().Be(1);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // A former ticker of a company that trades under another one now reads the company's holders, under its current
    // ticker, led by the note the host's retired-ticker source gives; a ticker that trades never reaches the source.
    [Fact]
    public async Task GetTopHolders_FormerTicker_ReadsTheCompanyLedByTheHostNote()
    {
        await using var db = NewDb();
        EquityIssuer renamed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEWT",
            Name: "Renamed Corp."
        );
        var former = UsEquityDirectory.GetOrAddListing(renamed, "OLDT");
        former.Active = false;
        var holder = new InstitutionalHolder { Cik = "0000000001", Name = "FIRST HOLDER LLC" };
        db.AddRange(renamed, holder);
        db.Add(
            MakeHolding(
                holder,
                renamed,
                new DateOnly(2026, 3, 31),
                FilingType.Form13F,
                InvestmentDiscretion.Sole,
                shares: 1_234_567,
                value: 12_345_670,
                accession: "13f-hr"
            )
        );
        await db.SaveChangesAsync();
        var source = Substitute.For<IRetiredTickerSource>();
        source
            .Resolve("OLDT", RetiredTickerRead.Company)
            .Returns(
                new RetiredTickerMatch(renamed, former, "NEWT", "Note: 'OLDT' is a former ticker.")
            );
        var sut = new InstitutionalHoldingsTools(
            new InstitutionalHoldingRepository(db),
            new InstitutionalHolderRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new StockCombinedQuarterService(
                new InstitutionalHoldingRepository(db),
                new StockSplitRepository(db)
            ),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InstitutionalHoldingsTools>>(),
            retiredTickers: source
        );

        var former13F = await sut.GetTopHolders("OLDT");
        var current = await sut.GetTopHolders("NEWT");

        former13F.Should().StartWith("Note: 'OLDT' is a former ticker.").And.Contain("1,234,567");
        current.Should().NotContain("former ticker").And.Contain("1,234,567");
        await source.Received(1).Resolve("OLDT", RetiredTickerRead.Company);
        await source.DidNotReceive().Resolve("NEWT", Arg.Any<RetiredTickerRead>());
    }

    private static InstitutionalHolding MakeHolding(
        InstitutionalHolder holder,
        EquityIssuer stock,
        DateOnly reportDate,
        FilingType filingType,
        InvestmentDiscretion discretion,
        long shares,
        long value,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            FilingType = filingType,
            Shares = shares,
            Value = value,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = discretion,
            AccessionNumber = accession,
        };
}
