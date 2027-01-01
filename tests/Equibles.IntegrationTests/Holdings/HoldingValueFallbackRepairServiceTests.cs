using System.Text.Json;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Contracts;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Worker.Steps;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins the back-catalogue heal: abandoned zero-value rows get the filer's figure published (and
/// the rollups they feed re-derived), implausible derivations get reset for honest repricing, and
/// a second pass over a healed database is a no-op.
/// </summary>
public class HoldingValueFallbackRepairServiceTests : IDisposable
{
    private static readonly IModuleConfiguration[] Modules =
    [
        new CommonStocksModuleConfiguration(),
        new HoldingsModuleConfiguration(),
        new CorporateActionsModuleConfiguration(),
    ];

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ILogger<HoldingValueFallbackRepairService> _logger = Substitute.For<
        ILogger<HoldingValueFallbackRepairService>
    >();
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    // The revise-filed phase consults this map exactly like the recalculator consults the
    // provider: an absent pair means "price has not arrived", never zero.
    private readonly Dictionary<
        (Guid CommonStockId, string ListedTicker, DateOnly Date),
        decimal
    > _prices = [];

    public void Dispose()
    {
        foreach (var ctx in _contexts)
        {
            ctx.Dispose();
        }
    }

    private EquiblesFinancialDbContext CreateSharedContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(_dbName)
            .Options;

        var ctx = new EquiblesFinancialDbContext(options, Modules);
        ctx.Database.EnsureCreated();
        _contexts.Add(ctx);
        return ctx;
    }

    private IServiceScopeFactory CreateScopeFactory(int failingScope = 0)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var opened = 0;

        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                if (++opened == failingScope)
                    throw new InvalidOperationException("the database went away");
                var ctx = CreateSharedContext();

                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);

                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });

        return scopeFactory;
    }

    private HoldingValueFallbackRepairService CreateService(
        int reviseRowsPerPass = HoldingValueFallbackRepairService.MaxRowsPerCycle,
        int failingScope = 0
    )
    {
        var priceProvider = Substitute.For<IStockPriceProvider>();
        priceProvider
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => new Dictionary<(Guid, string, DateOnly), decimal>(_prices));

        return new HoldingValueFallbackRepairService(
            CreateScopeFactory(failingScope),
            priceProvider,
            _logger
        )
        {
            ReviseRowsPerPass = reviseRowsPerPass,
        };
    }

    private async Task<InstitutionalHolding> SeedHolding(
        long value,
        long? filedValue,
        long shares,
        bool valuePending = false,
        bool valueUnavailable = false,
        ValueSource valueSource = ValueSource.Derived,
        string accession = null,
        int valueRetryCount = 0,
        DateTime? valueLastRetryAt = null,
        ShareType shareType = ShareType.Shares
    )
    {
        var seedContext = CreateSharedContext();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: Guid.NewGuid().ToString()[..4],
            Name: "Issuer"
        );
        var holder = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = Guid.NewGuid().ToString()[..10],
            Name = "Filer",
        };
        var holding = new InstitutionalHolding
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            ReportDate = new DateOnly(2026, 3, 31),
            FilingDate = new DateOnly(2026, 5, 10),
            Shares = shares,
            Value = value,
            FiledValue = filedValue,
            ValuePending = valuePending,
            ValueUnavailable = valueUnavailable,
            ValueSource = valueSource,
            ValueRetryCount = valueRetryCount,
            ValueLastRetryAt = valueLastRetryAt,
            ShareType = shareType,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = accession ?? Guid.NewGuid().ToString()[..20],
            ManagerEntries =
            [
                new HoldingManagerEntry
                {
                    ManagerNumber = 1,
                    ManagerName = "Leg",
                    Shares = shares,
                    Value = value,
                },
            ],
        };

        seedContext.Set<EquityIssuer>().Add(stock);
        seedContext.Set<InstitutionalHolder>().Add(holder);
        seedContext.Set<InstitutionalHolding>().Add(holding);
        await seedContext.SaveChangesAsync();
        return holding;
    }

    [Fact]
    public async Task Repair_PrincipalPublishesFiledValuesAndNeverRepricesThem()
    {
        var accession = Guid.NewGuid().ToString()[..20];
        var rows = new List<InstitutionalHolding>();
        for (var i = 0; i < 3; i++)
        {
            var holding = await SeedHolding(
                45_000_000L,
                45_000L,
                900_000L,
                valueUnavailable: i == 1,
                valuePending: i == 2,
                accession: accession,
                shareType: ShareType.Principal
            );
            PriceAt(holding, 50m);
            rows.Add(holding);
        }
        using (var stockContext = CreateSharedContext())
        {
            foreach (
                EquityIssuer stock in await stockContext
                    .Set<EquityIssuer>()
                    .Include(issuer => issuer.Presentation.Listing.Security)
                    .ToListAsync()
            )
            {
                stock.Presentation.Listing.Security.SharesOutstanding = 100_000;
                stock.Presentation.Listing.Security.MarketCapitalization = 5_000_000;
            }
            await stockContext.SaveChangesAsync();
        }
        var service = CreateService();
        (await service.Repair(CancellationToken.None)).Should().Be(3);
        var impossibleRepair = new ImpossiblePositionRepairService(
            CreateScopeFactory(),
            Substitute.For<ILogger<ImpossiblePositionRepairService>>()
        );
        (await impossibleRepair.Repair(CancellationToken.None)).Should().Be(0);
        foreach (var row in rows)
        {
            var actual = await Reload(row.Id);
            actual.Shares.Should().Be(900_000L);
            actual.Value.Should().Be(45_000L);
            actual.ValueSource.Should().Be(ValueSource.Filed);
            actual.ValuePending.Should().BeFalse();
            actual.ValueUnavailable.Should().BeFalse();
            actual.ManagerEntries.Should().ContainSingle().Which.Value.Should().Be(45_000L);
        }
        (await service.Repair(CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Repair_PrincipalWithoutFiledValueBecomesUnavailable()
    {
        var row = await SeedHolding(
            45_000_000L,
            null,
            900_000L,
            valuePending: true,
            shareType: ShareType.Principal
        );
        var service = CreateService();
        (await service.Repair(CancellationToken.None)).Should().Be(1);
        var actual = await Reload(row.Id);
        actual.Value.Should().Be(0L);
        actual.ValuePending.Should().BeFalse();
        actual.ValueUnavailable.Should().BeTrue();
        (await service.Repair(CancellationToken.None)).Should().Be(0);
    }

    private async Task<InstitutionalHolding> Reload(Guid holdingId)
    {
        var verifyContext = CreateSharedContext();
        return await verifyContext
            .Set<InstitutionalHolding>()
            .Include(h => h.ManagerEntries)
            .FirstAsync(h => h.Id == holdingId);
    }

    private void PriceAt(InstitutionalHolding holding, decimal close) =>
        _prices[(holding.EquityIssuerId, holding.ListedTicker, holding.ReportDate)] = close;

    // The production signature (SG Americas / AAPL, 2026-06-30): the filer reports the VALUE
    // column in thousands, the close arrived after the publish decision, and every row froze
    // serving $6.7M for a $6.7B position — shares × close ÷ filed lands dead on 1,000×. The
    // revision phase needs the signature corroborated across the accession, so most tests seed
    // a filing of several such rows.
    private async Task<List<InstitutionalHolding>> SeedThousandsFiling(
        int count,
        string accession = null
    )
    {
        accession ??= Guid.NewGuid().ToString()[..20];
        var holdings = new List<InstitutionalHolding>();
        for (var i = 0; i < count; i++)
        {
            var holding = await SeedHolding(
                value: 6_701_245L,
                filedValue: 6_701_245L,
                shares: 23_158_850,
                valueSource: ValueSource.Filed,
                accession: accession
            );
            PriceAt(holding, 289.36m);
            holdings.Add(holding);
        }
        return holdings;
    }

    // ── Phase 1: mis-published thousands-scale filed values ────────────

    [Fact]
    public async Task Repair_CorroboratedThousandsScaleFiling_IsResetForRepricing()
    {
        var holdings = await SeedThousandsFiling(count: 3);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(3);
        foreach (var holding in holdings)
        {
            var updated = await Reload(holding.Id);
            updated.ValuePending.Should().BeTrue("the recalculator republishes it under the guard");
            updated.Value.Should().Be(0L);
            updated.ValueSource.Should().Be(ValueSource.Derived);
            updated.ValueRetryCount.Should().Be(0);
            updated.ValueLastRetryAt.Should().BeNull();
            updated.ManagerEntries.Single().Value.Should().Be(0L);
        }
    }

    [Fact]
    public async Task Repair_UncorroboratedInBandRow_IsStampedNotReset()
    {
        // One in-band row alone can also be a legitimately-Filed depositary row whose stored
        // price basis error lands the recomputation inside the band — resetting it would make
        // the recalculator publish ~1,000× the filer's own figure, terminally. Below the
        // corroboration bar the row keeps the filer's figure and the bulk re-import stays its
        // healer.
        var holding = (await SeedThousandsFiling(count: 1)).Single();

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(6_701_245L);
        updated.ValueSource.Should().Be(ValueSource.Filed);
        updated.ValueLastRetryAt.Should().NotBeNull("an examined ambiguous row must retire");
    }

    [Fact]
    public async Task Repair_CorroboratedFiling_StampsItsOutOfBandRowInstead()
    {
        // Four in-band legs corroborate the filing; the fifth priced row is out of band (a
        // depositary-basis publish, derived ~40× filed) and must keep the filer's figure.
        var accession = "0001313360-26-000003";
        await SeedThousandsFiling(count: 4, accession: accession);
        var depositary = await SeedHolding(
            value: 2_000_000L,
            filedValue: 2_000_000L,
            shares: 800_000,
            valueSource: ValueSource.Filed,
            accession: accession
        );
        PriceAt(depositary, 100m);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(4);
        var updated = await Reload(depositary.Id);
        updated.Value.Should().Be(2_000_000L);
        updated.ValueSource.Should().Be(ValueSource.Filed);
        updated.ValuePending.Should().BeFalse();
        updated.ValueLastRetryAt.Should().NotBeNull("an examined legitimate publish must retire");
    }

    [Fact]
    public async Task Repair_FiledPublishWithoutPrice_StaysUnstampedForALaterCycle()
    {
        // No usable price yet (series still backfilling). The row must stay in the candidate
        // set — stamping it would close the exact price-arrives-later race this phase exists
        // to close.
        var holding = await SeedHolding(
            value: 6_701_245L,
            filedValue: 6_701_245L,
            shares: 23_158_850,
            valueSource: ValueSource.Filed
        );

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(6_701_245L);
        updated.ValueLastRetryAt.Should().BeNull();
    }

    [Fact]
    public async Task Repair_DeferredRowsFillTheWindow_ThePlaceMovesPastThemAndWrapsAround()
    {
        var holdings = new List<InstitutionalHolding>();
        for (var i = 0; i < 3; i++)
            holdings.Add(
                await SeedHolding(
                    value: 6_701_245L,
                    filedValue: 6_701_245L,
                    shares: 23_158_850,
                    valueSource: ValueSource.Filed
                )
            );
        var last = holdings.OrderBy(holding => holding.Id).Last();
        string place = null;

        // A new round each time: only the frontier carries over.
        await RepairFrom(place, Guid.NewGuid(), saved => place = saved);
        Frontier(place).Should().NotBeEmpty("two rows without a price fill the first window");
        PriceAt(last, 1m);
        await RepairFrom(place, Guid.NewGuid(), saved => place = saved);

        (await Reload(last.Id)).ValueLastRetryAt.Should().NotBeNull("the second window reached it");
        Frontier(place).Should().BeEmpty("the next round starts from the first row again");
    }

    [Fact]
    public async Task Repair_LaterPhaseFails_TheNextAttemptRunsThatPhaseAndNoSecondRevision()
    {
        var holdings = new List<InstitutionalHolding>();
        for (var i = 0; i < 5; i++)
        {
            holdings.Add(
                await SeedHolding(
                    value: 6_701_245L,
                    filedValue: 6_701_245L,
                    shares: 23_158_850,
                    valueSource: ValueSource.Filed
                )
            );
            PriceAt(holdings[^1], 1m);
        }
        var stuck = await SeedHolding(value: 0, filedValue: 45_000L, shares: 900_000);
        async Task<int> Examined()
        {
            var examined = 0;
            foreach (var holding in holdings)
                if ((await Reload(holding.Id)).ValueLastRetryAt != null)
                    examined++;
            return examined;
        }
        string place = null;
        var round = Guid.NewGuid();

        // Each phase opens one scope: principal values, the revision, then the stuck zeros.
        await FluentActions
            .Awaiting(() => RepairFrom(place, round, saved => place = saved, failingScope: 3))
            .Should()
            .ThrowAsync<AggregateException>();
        (await Examined()).Should().Be(2, "one window was revised before the later phase failed");
        (await Reload(stuck.Id)).Value.Should().Be(0);

        await RepairFrom(place, round, saved => place = saved);
        (await Examined()).Should().Be(2, "the round's window is spent");
        (await Reload(stuck.Id)).Value.Should().Be(45_000L);

        await RepairFrom(place, Guid.NewGuid(), saved => place = saved);
        // The healed row is a candidate too now, so it may take one of the window's two places.
        (await Examined())
            .Should()
            .BeGreaterThan(2, "the next round revises the next window");
    }

    private Task<int> RepairFrom(
        string place,
        Guid round,
        Action<string> save,
        int failingScope = 0
    ) =>
        CreateService(reviseRowsPerPass: 2, failingScope)
            .Repair(
                new WorkerStepRun(
                    place,
                    round,
                    saved =>
                    {
                        save(saved);
                        return Task.CompletedTask;
                    }
                ),
                CancellationToken.None
            );

    private static Guid Frontier(string place) =>
        JsonSerializer.Deserialize<FiledValueRepairPlace>(place).Frontier;

    [Fact]
    public async Task Repair_FiledPublishWithZeroClose_StaysUnstampedForALaterCycle()
    {
        // A stored zero close derives 0 — out of band — and would retire a genuinely broken row
        // forever if it were allowed to stamp. A non-positive close must defer, never examine.
        var holdings = await SeedThousandsFiling(count: 3);
        foreach (var holding in holdings)
        {
            PriceAt(holding, 0m);
        }

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        foreach (var holding in holdings)
        {
            var updated = await Reload(holding.Id);
            updated.Value.Should().Be(6_701_245L);
            updated.ValueLastRetryAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task Repair_LadderExhaustFiledPublish_IsOutsideThisPhase()
    {
        // The retry ladder stamps ValueLastRetryAt on every advance, so an exhaust publish is
        // outside this phase by construction — it is the guard's documented accepted residual.
        var holding = await SeedHolding(
            value: 6_701_245L,
            filedValue: 6_701_245L,
            shares: 23_158_850,
            valueSource: ValueSource.Filed,
            valueRetryCount: 4,
            valueLastRetryAt: DateTime.UtcNow
        );
        PriceAt(holding, 289.36m);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        (await Reload(holding.Id)).Value.Should().Be(6_701_245L);
    }

    [Fact]
    public async Task Repair_UnavailableFiledRow_IsNeverRevived()
    {
        // A multi-leg merge can leave ValueUnavailable and a Filed label on one row; the
        // valuation was deliberately withheld (ImpossiblePositionGuard) and no phase may hand
        // it back to the repricing lane.
        var holding = await SeedHolding(
            value: 6_701_245L,
            filedValue: 6_701_245L,
            shares: 23_158_850,
            valueSource: ValueSource.Filed,
            valueUnavailable: true
        );
        PriceAt(holding, 289.36m);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        var updated = await Reload(holding.Id);
        updated.ValuePending.Should().BeFalse();
        updated.ValueLastRetryAt.Should().BeNull();
    }

    [Fact]
    public async Task Repair_ThousandsScaleReset_RealignsTheFilingRollup()
    {
        var accession = "0001313360-26-000003";
        var holdings = await SeedThousandsFiling(count: 3, accession: accession);

        var seedContext = CreateSharedContext();
        seedContext
            .Set<InstitutionalFiling>()
            .Add(
                new InstitutionalFiling
                {
                    Id = Guid.NewGuid(),
                    AccessionNumber = accession,
                    InstitutionalHolderId = holdings[0].InstitutionalHolderId,
                    FilingDate = holdings[0].FilingDate,
                    ReportDate = holdings[0].ReportDate,
                    PositionCount = 3,
                    TotalValue = 3 * 6_701_245L,
                }
            );
        await seedContext.SaveChangesAsync();

        await CreateService().Repair(CancellationToken.None);

        var verifyContext = CreateSharedContext();
        var filing = await verifyContext
            .Set<InstitutionalFiling>()
            .FirstAsync(f => f.AccessionNumber == accession);
        filing.TotalValue.Should().Be(0L, "the reset must not leave the thousands figure summed");
    }

    [Fact]
    public async Task Repair_ThousandsScaleReset_SecondRunIsANoOp()
    {
        await SeedThousandsFiling(count: 3);

        var service = CreateService();
        var firstRun = await service.Repair(CancellationToken.None);
        var secondRun = await service.Repair(CancellationToken.None);

        firstRun.Should().Be(3);
        secondRun.Should().Be(0, "a reset row is pending and outside every candidate set");
    }

    // ── Phase 2: stuck zeros ───────────────────────────────────────────

    [Fact]
    public async Task Repair_AbandonedZeroWithFiledValue_PublishesFiledValue()
    {
        var holding = await SeedHolding(value: 0L, filedValue: 11_917_694_981L, shares: 68_335_407);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(1);
        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(11_917_694_981L);
        updated.ValueSource.Should().Be(ValueSource.Filed);
        updated.ManagerEntries.Single().Value.Should().Be(11_917_694_981L);
    }

    [Theory]
    [InlineData(true, false)] // still pending — the repricing lane owns it
    [InlineData(false, true)] // unavailable — deliberately withheld, not abandoned
    public async Task Repair_PendingOrUnavailableZeroRows_AreLeftAlone(
        bool pending,
        bool unavailable
    )
    {
        var holding = await SeedHolding(
            value: 0L,
            filedValue: 500_000L,
            shares: 1000,
            valuePending: pending,
            valueUnavailable: unavailable
        );

        await CreateService().Repair(CancellationToken.None);

        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(0L);
        updated.ValueSource.Should().Be(ValueSource.Derived);
    }

    [Fact]
    public async Task Repair_ZeroWithoutFiledValueAndNoRetries_IsLeftAlone()
    {
        // ValueRetryCount = 0 means the row was never on the ladder — a legitimately derived
        // zero (a sub-dollar position), not an abandoned one. No phase may touch it.
        var holding = await SeedHolding(value: 0L, filedValue: null, shares: 1000);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(0L);
        updated.ValueUnavailable.Should().BeFalse();
    }

    // ── Phase 4: abandoned zeros with no filed figure ──────────────────

    [Fact]
    public async Task Repair_AbandonedZeroWithoutFiledValue_IsMarkedUnavailable()
    {
        // The old ladder cleared ValuePending on give-up without stamping anything, leaving
        // "unknown" indistinguishable from "worth nothing" — invisible to every surface that
        // discloses unvalued rows through the flags.
        var holding = await SeedHolding(
            value: 0L,
            filedValue: null,
            shares: 1000,
            valueRetryCount: 4
        );

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(1);
        var updated = await Reload(holding.Id);
        updated.Value.Should().Be(0L);
        updated.ValueUnavailable.Should().BeTrue();
        updated.ValuePending.Should().BeFalse();
    }

    // ── Phase 3: implausible derivations ───────────────────────────────

    [Fact]
    public async Task Repair_ImplausibleImpliedPrice_ResetsRowForRepricing()
    {
        // The production signature: 273,201 shares carrying $13.66T — an implied
        // $50M/share. Reset to pending so the guarded recalculator re-derives it.
        var holding = await SeedHolding(
            value: 13_660_050_000_000L,
            filedValue: 1_092_804L,
            shares: 273_201
        );

        await CreateService().Repair(CancellationToken.None);

        var updated = await Reload(holding.Id);
        updated.ValuePending.Should().BeTrue();
        updated.Value.Should().Be(0L);
        updated.ValueRetryCount.Should().Be(0);
        updated.ValueLastRetryAt.Should().BeNull();
        updated.ManagerEntries.Single().Value.Should().Be(0L);
    }

    [Fact]
    public async Task Repair_BrkAClassImpliedPrice_IsNotTouched()
    {
        // ~$800k/share is a real price (BRK-A). Must never be treated as corrupt.
        var holding = await SeedHolding(value: 80_000_000_000L, filedValue: null, shares: 100_000);

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        (await Reload(holding.Id)).ValuePending.Should().BeFalse();
    }

    [Fact]
    public async Task Repair_FiledSourceRow_IsNeverReset()
    {
        // A filed value is the filer's own claim, not our derivation error — resetting it would
        // loop it through the fallback forever.
        var holding = await SeedHolding(
            value: 5_000_000_000_000L,
            filedValue: 5_000_000_000_000L,
            shares: 100,
            valueSource: ValueSource.Filed
        );

        var repaired = await CreateService().Repair(CancellationToken.None);

        repaired.Should().Be(0);
        (await Reload(holding.Id)).ValuePending.Should().BeFalse();
    }

    // ── Rollups ────────────────────────────────────────────────────────

    [Fact]
    public async Task Repair_HealedRow_RealignsFilingTotalAndStampsAumSnapshotDirty()
    {
        var accession = "0000919079-26-000006";
        var holding = await SeedHolding(
            value: 0L,
            filedValue: 9_571_400_000L,
            shares: 37_713_677,
            accession: accession
        );

        var seedContext = CreateSharedContext();
        seedContext
            .Set<InstitutionalFiling>()
            .Add(
                new InstitutionalFiling
                {
                    Id = Guid.NewGuid(),
                    AccessionNumber = accession,
                    InstitutionalHolderId = holding.InstitutionalHolderId,
                    FilingDate = holding.FilingDate,
                    ReportDate = holding.ReportDate,
                    PositionCount = 1,
                    TotalValue = 0L,
                }
            );
        await seedContext.SaveChangesAsync();

        await CreateService().Repair(CancellationToken.None);

        var verifyContext = CreateSharedContext();
        var filing = await verifyContext
            .Set<InstitutionalFiling>()
            .FirstAsync(f => f.AccessionNumber == accession);
        filing
            .TotalValue.Should()
            .Be(9_571_400_000L, "a healed position with a stale rollup just moves the lie up");

        var snapshot = await verifyContext
            .Set<AumQuarterlySnapshot>()
            .FirstAsync(s => s.ReportDate == holding.ReportDate);
        snapshot.DirtyAt.Should().NotBeNull("the drain worker must rebuild the quarter");
    }

    // ── Idempotency ────────────────────────────────────────────────────

    [Fact]
    public async Task Repair_SecondRunOverHealedDatabase_IsANoOp()
    {
        await SeedHolding(value: 0L, filedValue: 750_000L, shares: 500);
        await SeedHolding(value: 2_000_000_000_000L, filedValue: 1_000_000L, shares: 100);

        var service = CreateService();
        var firstRun = await service.Repair(CancellationToken.None);
        var secondRun = await service.Repair(CancellationToken.None);

        firstRun.Should().Be(2);
        secondRun.Should().Be(0);
    }
}
