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

    private FtdImportService BuildService(ILogger<FtdImportService> logger = null)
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
            logger ?? Substitute.For<ILogger<FtdImportService>>(),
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

    private const string EarlierCusip = "74051N102";
    private const string OwnCusip = "69344A719";

    [Theory]
    [InlineData(CusipWithdrawalProof.LaterUser, 0)]
    [InlineData(CusipWithdrawalProof.OwnershipNamesOther, 0)]
    [InlineData(CusipWithdrawalProof.BeforeFirstReport, 0)]
    [InlineData(CusipWithdrawalProof.InDoubt, 1)]
    public async Task RecordListedCusips_PairJudgedAnotherSecuritys_IsNotRecordedAgain(
        CusipWithdrawalProof proof,
        int expected
    )
    {
        var checkmate = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CMPI",
            Name: "Checkmate Pharmaceuticals, Inc.",
            Cik: "1651431",
            Cusip: "162818108",
            SecondaryTickers: ["CORV"],
            ReferenceTickers: ["CORV"]
        );
        await Save(checkmate, Judged(checkmate.Id, proof));

        var recorded = await InvokeRecordListedCusips(
            BuildService(),
            Candidates(checkmate.Id, "CORV", "22026V105")
        );

        recorded.Should().Be(expected);
        (await FreshContext().Set<EquityListingCusipEvidence>().CountAsync()).Should().Be(expected);
    }

    [Theory]
    [InlineData(CusipWithdrawalProof.BeforeFirstReport, false)]
    [InlineData(CusipWithdrawalProof.InDoubt, true)]
    public async Task SeedInactiveCusips_PairJudgedAnotherSecuritys_IsNotRecordedAgain(
        CusipWithdrawalProof proof,
        bool expected
    )
    {
        var requestedAt = DateTime.UtcNow.AddMinutes(-2);
        var delistedOn = new DateOnly(2020, 5, 28);
        var sweepStartedAt = requestedAt.AddMinutes(1);
        var checkmate = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CMPI",
            Name: "Checkmate Pharmaceuticals, Inc.",
            Cik: "1651431",
            Cusip: "162818108"
        );
        var listing = new EquityListingRetirementEvidence
        {
            EquityIssuerId = checkmate.Id,
            ListedTicker = "CORV",
            DelistedOn = delistedOn,
            HistoricalCusipBackfillRequestedAt = requestedAt,
            HistoricalCusipBackfillCandidates = ["22026V105"],
            HistoricalCusipBackfillCandidateOn = delistedOn,
            HistoricalCusipBackfillSweepStartedAt = sweepStartedAt,
        };
        await Save(checkmate, listing, Judged(checkmate.Id, proof));
        var method = typeof(FtdImportService).GetMethod(
            "SeedInactiveCusips",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        var matches = new Dictionary<Guid, (string Cusip, DateOnly SettlementDate)>
        {
            [listing.Id] = ("22026V105", delistedOn),
        };

        await (Task<int>)
            method.Invoke(BuildService(), [matches, sweepStartedAt, CancellationToken.None])!;

        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().Be(expected);
        // Settled, so the next sweep does not offer it again.
        (await read.Set<EquityListingRetirementEvidence>().SingleAsync())
            .HistoricalCusipBackfillAmbiguous.Should()
            .Be(!expected);
    }

    [Theory]
    [InlineData("the listed sweep")]
    [InlineData("the delisted sweep")]
    public async Task EitherSweep_NumberIsARetiredCusipOfTheMainShare_LeavesItOne(string sweep)
    {
        // A claim beside the alias would make the number resolve nowhere.
        const string former = "22026V105";
        var requestedAt = DateTime.UtcNow.AddMinutes(-2);
        var delistedOn = new DateOnly(2020, 5, 28);
        var sweepStartedAt = requestedAt.AddMinutes(1);
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Renamed Company",
            Cik: "42",
            Cusip: "162818108",
            SecondaryTickers: ["OLD"],
            ReferenceTickers: ["OLD"]
        );
        var listing = new EquityListingRetirementEvidence
        {
            EquityIssuerId = issuer.Id,
            ListedTicker = "OLD",
            DelistedOn = delistedOn,
            HistoricalCusipBackfillRequestedAt = requestedAt,
            HistoricalCusipBackfillCandidates = [former],
            HistoricalCusipBackfillCandidateOn = delistedOn,
            HistoricalCusipBackfillSweepStartedAt = sweepStartedAt,
        };
        await Save(
            issuer,
            listing,
            new EquityIssuerCusipAlias { EquityIssuerId = issuer.Id, Cusip = former }
        );

        if (sweep == "the listed sweep")
            await InvokeRecordListedCusips(BuildService(), Candidates(issuer.Id, "OLD", former));
        else
            await (Task<int>)
                typeof(FtdImportService)
                    .GetMethod(
                        "SeedInactiveCusips",
                        BindingFlags.NonPublic | BindingFlags.Instance
                    )!
                    .Invoke(
                        BuildService(),
                        [
                            new Dictionary<Guid, (string Cusip, DateOnly SettlementDate)>
                            {
                                [listing.Id] = (former, delistedOn),
                            },
                            sweepStartedAt,
                            CancellationToken.None,
                        ]
                    )!;

        await using var read = FreshContext();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await read.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be(former);
    }

    private static CusipHandoverVerdict Judged(Guid issuerId, CusipWithdrawalProof proof) =>
        new()
        {
            EquityIssuerId = issuerId,
            ListedTicker = "CORV",
            Cusip = "22026V105",
            Verdict = CusipHandoverOutcome.Undecided,
            Reason = CusipHandoverReason.NoHandover,
            WithdrawalProof = proof,
        };

    [Fact]
    public async Task RecordListedCusips_EarlierUserAndTheFundsOwnNumber_RecordsTheOwnAlone()
    {
        var pgim = await SeedPinc();
        await Save(EarlierSpan(), OwnSpan());
        var logger = Substitute.For<ILogger<FtdImportService>>();

        await InvokeRecordListedCusips(
            BuildService(logger),
            Candidates(pgim.Id, "PINC", EarlierCusip, OwnCusip)
        );

        (await Recorded(pgim)).Should().Equal(OwnCusip);
        Levels(logger).Should().Equal(LogLevel.Information);
    }

    [Fact]
    public async Task RecordListedCusips_OwnNumberNotPublishedYet_RefusesTheEarlierAndWarnsOnce()
    {
        var pgim = await SeedPinc();
        await Save(EarlierSpan());
        var logger = Substitute.For<ILogger<FtdImportService>>();

        foreach (var _ in new[] { 1, 2 })
            await InvokeRecordListedCusips(
                BuildService(logger),
                Candidates(pgim.Id, "PINC", EarlierCusip)
            );

        (await Recorded(pgim)).Should().BeEmpty();
        Levels(logger).Should().Equal(LogLevel.Warning, LogLevel.Information);
    }

    [Fact]
    public async Task RecordListedCusips_LaterNumberBelongsToAnotherIssuer_IsNoProof()
    {
        var pgim = await SeedPinc();
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Other Trust",
            Cik: "0000000009",
            Cusip: OwnCusip
        );
        await Save(other, EarlierSpan(), OwnSpan());
        var logger = Substitute.For<ILogger<FtdImportService>>();

        await InvokeRecordListedCusips(
            BuildService(logger),
            Candidates(pgim.Id, "PINC", EarlierCusip, OwnCusip)
        );

        // Refused on its dates alone: one warning says the fund's own number is not known, the
        // other that another issuer holds the later one.
        (await Recorded(pgim))
            .Should()
            .BeEmpty();
        Levels(logger).Should().Equal(LogLevel.Warning, LogLevel.Warning);
    }

    [Fact]
    public async Task RecordListedCusips_NumberOnAnotherIssuer_WarnsOnceWithTheHolder()
    {
        var pgim = await SeedPinc();
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Other Trust",
            Cik: "0000000009"
        );
        await Save(other, OwnSpan(), Claim(other, OwnCusip));
        var logger = Substitute.For<ILogger<FtdImportService>>();

        foreach (var _ in new[] { 1, 2 })
            await InvokeRecordListedCusips(
                BuildService(logger),
                Candidates(pgim.Id, "PINC", OwnCusip)
            );

        (await Recorded(pgim)).Should().BeEmpty();
        logger
            .ReceivedCalls()
            .Where(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            )
            .Should()
            .ContainSingle()
            .Which.GetArguments()[2]!
            .ToString()
            .Should()
            .Contain(OwnCusip)
            .And.Contain(other.Id.ToString());
    }

    [Fact]
    public async Task RecordListedCusips_NumberTheIssuerAlreadyHolds_WarnsOfNothing()
    {
        var pgim = await SeedPinc();
        await Save(OwnSpan(), Claim(pgim, OwnCusip));
        var logger = Substitute.For<ILogger<FtdImportService>>();

        await InvokeRecordListedCusips(BuildService(logger), Candidates(pgim.Id, "PINC", OwnCusip));

        Levels(logger).Should().NotContain(LogLevel.Warning);
    }

    [Theory]
    [InlineData("no span")]
    [InlineData("span within the grace")]
    [InlineData("on the issuer's own cover page")]
    [InlineData("issuer number shared with the fund's own")]
    public async Task RecordListedCusips_PairMayBeTheFundsOwn_Records(string scenario)
    {
        var pgim = await SeedPinc();
        if (scenario == "span within the grace")
            await Save(Span(EarlierCusip, new(2017, 6, 26), new(2026, 5, 12)));
        else if (scenario != "no span")
            await Save(EarlierSpan());
        if (scenario == "on the issuer's own cover page")
            await Save(
                new EquityIssuerTickerEvidence
                {
                    EquityIssuerId = pgim.Id,
                    Ticker = "PINC",
                    FiledDate = new DateOnly(2022, 2, 1),
                    SourceDocumentId = Guid.NewGuid(),
                    AccessionNumber = "0001000000-22-000001",
                }
            );
        if (scenario == "issuer number shared with the fund's own")
            await Save(
                new EquityIssuerCusipAlias { EquityIssuerId = pgim.Id, Cusip = "74051N201" }
            );

        await InvokeRecordListedCusips(BuildService(), Candidates(pgim.Id, "PINC", EarlierCusip));

        (await Recorded(pgim)).Should().Equal(EarlierCusip);
    }

    [Theory]
    [InlineData(true, new[] { OwnCusip })]
    [InlineData(false, new string[0])]
    public async Task RecordListedCusips_IncompletePriceHistory_LeavesOutOnlyWhatCannotBeTold(
        bool priced,
        string[] expected
    )
    {
        // Prices missing before the first stored one only move the first trading day earlier.
        var pgim = await SeedPinc(priced, backfilled: false);
        await Save(EarlierSpan(), OwnSpan());

        await InvokeRecordListedCusips(
            BuildService(),
            Candidates(pgim.Id, "PINC", EarlierCusip, OwnCusip)
        );

        (await Recorded(pgim)).Should().Equal(expected);
    }

    [Fact]
    public async Task RecordListedCusips_IncompletePriceHistoryAndNoSpan_LeavesThePairOut()
    {
        var pgim = await SeedPinc(backfilled: false);

        await InvokeRecordListedCusips(BuildService(), Candidates(pgim.Id, "PINC", OwnCusip));

        (await Recorded(pgim)).Should().BeEmpty();
    }

    [Fact]
    public async Task RecordListedCusips_ClaimWithdrawnWhileItWaitsForTheLock_IsNotStoredAgain()
    {
        var pgim = await SeedPinc();
        await Save(EarlierSpan(), OwnSpan(), Claim(pgim, EarlierCusip), Claim(pgim, OwnCusip));
        await using var withdrawing = _fixture.CreateDbContext();
        await using var transaction = await new EquityIssuerRepository(
            withdrawing
        ).BeginCusipIdentityWrite();

        var recording = InvokeRecordListedCusips(
            BuildService(),
            Candidates(pgim.Id, "PINC", EarlierCusip, OwnCusip)
        );
        await using (var watch = _fixture.CreateDbContext())
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (
                !await watch
                    .Database.SqlQuery<bool>(
                        $"""
                        SELECT EXISTS (
                            SELECT 1 FROM pg_locks
                            WHERE locktype = 'advisory' AND NOT granted) AS "Value"
                        """
                    )
                    .SingleAsync()
            )
            {
                recording.IsCompleted.Should().BeFalse("the recorder takes the identity lock");
                DateTime.UtcNow.Should().BeBefore(deadline);
                await Task.Delay(50);
            }
        }
        await withdrawing
            .Set<EquityListingCusipEvidence>()
            .Where(claim => claim.Cusip == EarlierCusip)
            .ExecuteDeleteAsync();
        await transaction.CommitAsync();

        (await recording).Should().Be(0);
        (await Recorded(pgim)).Should().Equal(OwnCusip);
    }

    // Premier, Inc. traded as PINC until 2025-11-26; the fund first traded on 2026-06-11.
    private async Task<EquityIssuer> SeedPinc(bool priced = true, bool backfilled = true)
    {
        var pgim = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "PAAA",
            Name: "PGIM ETF Trust",
            Cik: "1727074",
            EntityType: "investment",
            SecondaryTickers: ["PINC"],
            ReferenceTickers: ["PINC"],
            PriceHistoryBackfilledTickers: backfilled ? ["PINC"] : []
        );
        await Save(pgim);
        if (priced)
            await Save(FirstPrice(pgim));
        return pgim;
    }

    private static EquityDailyStockPrice FirstPrice(EquityIssuer pgim) =>
        new()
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
        };

    private static FailToDeliverCusipSpan EarlierSpan() =>
        Span(EarlierCusip, new(2017, 6, 26), new(2025, 11, 26));

    private static FailToDeliverCusipSpan OwnSpan() =>
        Span(OwnCusip, new(2026, 6, 12), new(2026, 11, 30));

    private static EquityListingCusipEvidence Claim(EquityIssuer issuer, string cusip) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            ListedTicker = "PINC",
            Cusip = cusip,
        };

    private static IEnumerable<LogLevel> Levels(ILogger logger) =>
        logger
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0]!);

    private async Task<List<string>> Recorded(EquityIssuer issuer)
    {
        await using var read = _fixture.CreateDbContext();
        return await read.Set<EquityListingCusipEvidence>()
            .Where(claim => claim.EquityIssuerId == issuer.Id)
            .Select(claim => claim.Cusip)
            .ToListAsync();
    }

    private async Task Save(params object[] entities)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(entities);
        await seed.SaveChangesAsync();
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
