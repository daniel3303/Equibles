using System.Reflection;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The listed-CUSIP sweep's identity guards. An exact authoritative reference ticker admits
/// the SEC CNS symbol+CUSIP pair directly because separate fund series under one filer can have
/// different six-digit prefixes. Other secondary symbols still require the stock's issuer prefix,
/// which is the guard against adopting a recycled symbol's historical CUSIP.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FtdImportServiceRecordListedCusipsTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public FtdImportServiceRecordListedCusipsTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            ctx.Dispose();
        return Task.CompletedTask;
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var ctx = _fixture.CreateDbContext();
        _contexts.Add(ctx);
        return ctx;
    }

    private FtdImportService BuildService()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = FreshContext();
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                sp.GetService(typeof(EquityIdentityManager))
                    .Returns(
                        new EquityIdentityManager(
                            new EquityIssuerRepository(ctx),
                            Substitute.For<IBus>()
                        )
                    );
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });

        return new FtdImportService(
            scopeFactory,
            Substitute.For<ISecEdgarClient>(),
            Substitute.For<ILogger<FtdImportService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions())
        );
    }

    private static async Task<int> InvokeRecordListedCusips(
        FtdImportService sut,
        Dictionary<Guid, Dictionary<string, HashSet<string>>> byStock
    )
    {
        var method = typeof(FtdImportService).GetMethod(
            "RecordListedCusips",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        return await (Task<int>)method.Invoke(sut, [byStock, CancellationToken.None])!;
    }

    private static Dictionary<Guid, Dictionary<string, HashSet<string>>> Candidates(
        Guid stockId,
        string listedTicker,
        params string[] cusips
    ) =>
        new()
        {
            [stockId] = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [listedTicker] = new HashSet<string>(cusips, StringComparer.OrdinalIgnoreCase),
            },
        };

    [Fact]
    public async Task RecordListedCusips_SiblingClassSharesIssuerPrefix_Records()
    {
        EquityIssuer alphabet = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "GOOGL",
            Name: "Alphabet Inc",
            Cik: "1652044",
            Cusip: "02079K305",
            SecondaryTickers: ["GOOG"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<EquityIssuer>().Add(alphabet);
            await seed.SaveChangesAsync();
        }

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(alphabet.Id, "GOOG", "02079K107")
        );

        recorded.Should().Be(1);
        using var verify = FreshContext();
        var listing = await verify.Set<EquityListingCusipEvidence>().SingleAsync();
        listing.EquityIssuerId.Should().Be(alphabet.Id);
        listing.ListedTicker.Should().Be("GOOG");
        listing.Cusip.Should().Be("02079K107");
    }

    [Fact]
    public async Task RecordListedCusips_ReferenceTickerWithDifferentIssuerPrefix_Records()
    {
        EquityIssuer ishares = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAXJ",
            Name: "iShares MSCI All Country Asia ex Japan ETF",
            Cik: "1100663",
            Cusip: "464288182",
            SecondaryTickers: ["IVV"],
            ReferenceTickers: ["AAXJ", "IVV"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<EquityIssuer>().Add(ishares);
            await seed.SaveChangesAsync();
        }

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(ishares.Id, "IVV", "464287200")
        );

        recorded.Should().Be(1);
        using var verify = FreshContext();
        var listing = await verify.Set<EquityListingCusipEvidence>().SingleAsync();
        listing.EquityIssuerId.Should().Be(ishares.Id);
        listing.ListedTicker.Should().Be("IVV");
        listing.Cusip.Should().Be("464287200");
    }

    [Fact]
    public async Task RecordListedCusips_ReferenceTickerWithoutPrimaryCusip_Records()
    {
        EquityIssuer fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FUND",
            Name: "Series Trust",
            Cik: "0000000003",
            SecondaryTickers: ["ETF1"],
            ReferenceTickers: ["ETF1"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<EquityIssuer>().Add(fund);
            await seed.SaveChangesAsync();
        }

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(fund.Id, "ETF1", "33333R107")
        );

        recorded.Should().Be(1);
        using var verify = FreshContext();
        var listing = await verify.Set<EquityListingCusipEvidence>().SingleAsync();
        listing.EquityIssuerId.Should().Be(fund.Id);
        listing.ListedTicker.Should().Be("ETF1");
        listing.Cusip.Should().Be("33333R107");
    }

    [Fact]
    public async Task RecordListedCusips_ForeignIssuerPrefix_RecordsNothing()
    {
        // The recycled-symbol case: an old archive file pairs this secondary symbol with a
        // DIFFERENT issuer's CUSIP (the symbol's previous owner). Without the prefix guard
        // that delisted issuer's 13F lines would import as this filer's sibling class.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAA",
            Name: "Current Symbol Owner Inc",
            Cik: "0000000001",
            Cusip: "111111111",
            SecondaryTickers: ["AAA-A"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<EquityIssuer>().Add(stock);
            await seed.SaveChangesAsync();
        }

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(stock.Id, "AAA-A", "999999109")
        );

        recorded.Should().Be(0);
        using var verify = FreshContext();
        (await verify.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RecordListedCusips_StockWithoutPrimaryCusip_RecordsNothing()
    {
        // A non-reference secondary symbol still has no authority without a primary
        // issuer prefix, so it is skipped rather than admitted on faith.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BBB",
            Name: "Unseeded Issuer Inc",
            Cik: "0000000002",
            SecondaryTickers: ["BBB-A"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<EquityIssuer>().Add(stock);
            await seed.SaveChangesAsync();
        }

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(stock.Id, "BBB-A", "22222R107")
        );

        recorded.Should().Be(0);
        using var verify = FreshContext();
        (await verify.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, new[] { "69344A719" })]
    [InlineData(false, new[] { "69344A719", "74051N102" })]
    public async Task RecordListedCusips_EarlierUserOfAFundsSymbol_RefusedOnceItsSpanIsKnown(
        bool earlierSpanKnown,
        string[] expected
    )
    {
        // Premier, Inc. traded as PINC until 2025-11-26; the fund first traded on 2026-06-11.
        EquityIssuer pgim = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "PAAA",
            Name: "PGIM ETF Trust",
            Cik: "1727074",
            EntityType: "investment",
            SecondaryTickers: ["PINC"],
            ReferenceTickers: ["PINC"],
            PriceHistoryBackfilledTickers: ["PINC"]
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Add(pgim);
            seed.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = pgim
                        .Securities.SelectMany(security => security.Listings)
                        .Single(listing => listing.Ticker == "PINC")
                        .Id,
                    SourceTicker = "PINC",
                    Date = new DateOnly(2026, 6, 11),
                    Open = 25,
                    High = 25,
                    Low = 25,
                    Close = 25,
                    AdjustedClose = 25,
                }
            );
            seed.Add(Span("69344A719", new(2026, 6, 12), new(2026, 11, 30)));
            if (earlierSpanKnown)
                seed.Add(Span("74051N102", new(2017, 6, 26), new(2025, 11, 26)));
            await seed.SaveChangesAsync();
        }

        await InvokeRecordListedCusips(
            BuildService(),
            Candidates(pgim.Id, "PINC", "74051N102", "69344A719")
        );

        using var verify = FreshContext();
        (await verify.Set<EquityListingCusipEvidence>().Select(claim => claim.Cusip).ToListAsync())
            .Should()
            .BeEquivalentTo(expected);
    }

    private static FailToDeliverCusipSpan Span(string cusip, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = cusip,
            Symbol = "PINC",
            FirstSettledOn = first,
            LastSettledOn = last,
        };
}
