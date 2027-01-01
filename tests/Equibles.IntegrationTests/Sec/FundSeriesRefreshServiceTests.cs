using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Contract for <see cref="FundSeriesRefreshService"/>: after <c>RebuildAllAsync</c> the
/// <see cref="FundSeries"/> directory holds one row per series taken from that series' latest NPORT
/// report — issuer-feed funds keyed by stock plus any non-empty series id, sweep-discovered trusts
/// keyed by registrant CIK + series id — with the report-header totals, stored and reported holdings
/// counts, the N-CEN type when on record, and a unique route slug. Superseded reports never linger;
/// untouched rows are pruned.
/// Exercised against ParadeDB because the service writes through FlexLabs <c>UpsertRange</c> and
/// <c>ExecuteDeleteAsync</c>, neither of which the in-memory provider supports.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FundSeriesRefreshServiceTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public FundSeriesRefreshServiceTests(ParadeDbFixture fixture) => _fixture = fixture;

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

    private FundSeriesRefreshService BuildService(
        List<FundClassTicker> classTickers = null,
        ILogger<FundSeriesRefreshService> logger = null
    )
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ => CreateScopeFromFixture(classTickers));
        return new FundSeriesRefreshService(
            scopeFactory,
            logger ?? NullLogger<FundSeriesRefreshService>.Instance
        );
    }

    // Each scope hands out a fresh context plus a repository bound to the same context, mirroring
    // how the worker resolves both from its request scope.
    private IServiceScope CreateScopeFromFixture(List<FundClassTicker> classTickers)
    {
        var ctx = FreshContext();
        var scope = Substitute.For<IServiceScope>();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
        provider.GetService(typeof(NportFilingRepository)).Returns(new NportFilingRepository(ctx));
        if (classTickers != null)
        {
            var edgar = Substitute.For<ISecEdgarClient>();
            edgar.GetFundClassTickers().Returns(Task.FromResult(classTickers));
            provider.GetService(typeof(ISecEdgarClient)).Returns(edgar);
        }
        scope.ServiceProvider.Returns(provider);
        return scope;
    }

    [Fact]
    public async Task RebuildAll_NativeIssuerWithoutListing_PreservesIdentityAcrossRefreshes()
    {
        await using var seed = FreshContext();
        var issuer = new EquityIssuer { Name = "Native fund registrant", Cik = "0000000097" };
        seed.Add(issuer);
        var filing = MakeFiling(
            issuer.Id,
            null,
            "0000000097-26-000001",
            "S000009700",
            "Native series",
            issuer.Name,
            new DateOnly(2026, 6, 30),
            1234.5678m,
            2345.6789m,
            1
        );
        AddHolding(filing, "037833100", 1234.5678m);
        seed.Add(filing);
        seed.Add(
            new NCenFiling
            {
                EquityIssuerId = issuer.Id,
                AccessionNumber = "0000000097-26-000002",
                FilingDate = new DateOnly(2026, 7, 30),
                InvestmentCompanyType = "N-2",
            }
        );
        await seed.SaveChangesAsync();
        var service = BuildService();
        await service.RebuildAllAsync(CancellationToken.None);
        await using var read = FreshContext();
        var first = await read.Set<FundSeries>().AsNoTracking().SingleAsync();
        first.EquityIssuerId.Should().Be(issuer.Id);
        first.IdentityKey.Should().Be($"cs:{issuer.Id}:S000009700");
        first.Slug.Should().Be("native-series-s000009700");
        first.FundType.Should().Be("N-2");
        first.Ticker.Should().BeNull();
        first.LatestNportFilingId.Should().Be(filing.Id);
        first.NetAssets.Should().Be(1234.5678m);
        first.PositionCount.Should().Be(1);
        await service.RebuildAllAsync(CancellationToken.None);
        var second = await read.Set<FundSeries>().AsNoTracking().SingleAsync();
        second.Id.Should().Be(first.Id);
        second.IdentityKey.Should().Be(first.IdentityKey);
        second.Slug.Should().Be(first.Slug);
        (
            await read
                .Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_class WHERE oid = to_regclass('\"CommonStock\"')"
                )
                .SingleAsync()
        )
            .Should()
            .Be(0);
        (await read.Set<EquityListing>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RebuildAll_MaterialisesTrackedAndTrustSeries_WithIdentityStatsAndSlug()
    {
        await using var seed = FreshContext();
        EquityIssuer cef = await SeedStock(seed, "GAB", "0000038777");
        var trackedFiling = MakeFiling(
            commonStockId: cef.Id,
            registrantCik: null,
            accession: "0000038777-25-000001",
            seriesId: "",
            seriesName: null,
            registrantName: "Gabelli Equity Trust",
            reportPeriod: new DateOnly(2025, 3, 31),
            netAssets: 1_000m,
            totalAssets: 1_100m,
            reportedHoldingCount: 2
        );
        AddHolding(trackedFiling, "037833100", 600m);
        AddHolding(trackedFiling, "594918104", 400m);

        var trustFiling = MakeFiling(
            commonStockId: null,
            registrantCik: "0001100663",
            accession: "0001100663-25-000002",
            seriesId: "S000002277",
            seriesName: "iShares Russell 2000 ETF",
            registrantName: "iShares Trust",
            reportPeriod: new DateOnly(2025, 3, 31),
            netAssets: 2_000m,
            totalAssets: 2_050m,
            reportedHoldingCount: 347
        );
        AddHolding(trustFiling, "037833100", 1_500m);

        seed.AddRange(trackedFiling, trustFiling);
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var tracked = await read.Set<FundSeries>().SingleAsync(s => s.EquityIssuerId == cef.Id);
        tracked.IdentityKey.Should().Be($"cs:{cef.Id}");
        tracked.Ticker.Should().Be("GAB");
        tracked.Slug.Should().Be("gabelli-equity-trust-gab");
        tracked.NetAssets.Should().Be(1_000m);
        tracked.TotalAssets.Should().Be(1_100m);
        tracked.PositionCount.Should().Be(2);
        tracked.ReportedHoldingCount.Should().Be(2);
        tracked.LatestNportFilingId.Should().Be(trackedFiling.Id);
        tracked.LatestReportPeriodDate.Should().Be(new DateOnly(2025, 3, 31));

        var trust = await read.Set<FundSeries>().SingleAsync(s => s.RegistrantCik == "0001100663");
        trust.IdentityKey.Should().Be("rc:0001100663:S000002277");
        trust.SeriesId.Should().Be("S000002277");
        trust.Ticker.Should().BeNull();
        trust.Slug.Should().Be("ishares-russell-2000-etf-s000002277");
        trust.NetAssets.Should().Be(2_000m);
        trust.PositionCount.Should().Be(1, "only the tracked-CUSIP holding is stored for a trust");
        trust.ReportedHoldingCount.Should().Be(347, "the full filing count survives filtering");
        trust.LatestNportFilingId.Should().Be(trustFiling.Id);
    }

    [Fact]
    public async Task RebuildAll_KeepsOnlyTheLatestReportPerSeries()
    {
        await using var seed = FreshContext();
        EquityIssuer cef = await SeedStock(seed, "ECF", "0000123456");
        var older = MakeFiling(
            cef.Id,
            null,
            "0000123456-24-000001",
            "",
            null,
            "Ellsworth Fund",
            new DateOnly(2024, 12, 31),
            netAssets: 500m,
            totalAssets: 550m
        );
        AddHolding(older, "037833100", 500m);
        var newer = MakeFiling(
            cef.Id,
            null,
            "0000123456-25-000002",
            "",
            null,
            "Ellsworth Fund",
            new DateOnly(2025, 3, 31),
            netAssets: 900m,
            totalAssets: 950m
        );
        AddHolding(newer, "037833100", 450m);
        AddHolding(newer, "594918104", 450m);
        seed.AddRange(older, newer);
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var row = await read.Set<FundSeries>().SingleAsync(s => s.EquityIssuerId == cef.Id);
        row.NetAssets.Should().Be(900m, "the newest report wins");
        row.PositionCount.Should().Be(2);
        row.LatestNportFilingId.Should().Be(newer.Id);
        row.LatestReportPeriodDate.Should().Be(new DateOnly(2025, 3, 31));
    }

    [Fact]
    public async Task RebuildAll_DistinctTrackedSeries_UsesSeriesScopedIdentity()
    {
        await using var seed = FreshContext();
        EquityIssuer trust = await SeedStock(seed, "AAXJ", "0001100663");
        var seriesA = MakeFiling(
            trust.Id,
            null,
            "0001100663-25-000001",
            "S000002277",
            "iShares Russell 2000 ETF",
            "iShares Trust",
            new DateOnly(2025, 3, 31),
            netAssets: 2_000m,
            totalAssets: 2_050m
        );
        var seriesB = MakeFiling(
            trust.Id,
            null,
            "0001100663-25-000002",
            "S000004310",
            "iShares Core S&P 500 ETF",
            "iShares Trust",
            new DateOnly(2025, 3, 31),
            netAssets: 3_000m,
            totalAssets: 3_050m
        );
        seed.AddRange(seriesA, seriesB);
        await seed.SaveChangesAsync();

        await BuildService([
                new FundClassTicker
                {
                    Cik = "0001100663",
                    SeriesId = "S000002277",
                    ClassId = "C000006768",
                    Symbol = "IWM",
                },
                new FundClassTicker
                {
                    Cik = "0001100663",
                    SeriesId = "S000004310",
                    ClassId = "C000012285",
                    Symbol = "IVV",
                },
            ])
            .RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<FundSeries>()
            .Where(s => s.EquityIssuerId == trust.Id)
            .OrderBy(s => s.SeriesId)
            .ToListAsync();
        rows.Should().HaveCount(2);
        rows.Select(s => s.IdentityKey)
            .Should()
            .Equal($"cs:{trust.Id}:S000002277", $"cs:{trust.Id}:S000004310");
        rows.Select(s => s.Ticker).Should().Equal("IWM", "IVV");
        rows.SelectMany(s => s.ClassTickers).Should().Equal("IWM", "IVV");
        rows.Select(s => s.Ticker).Should().NotContain(trust.Presentation.Listing.Ticker);
        rows.Select(s => s.Slug).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task RebuildAll_SeriesMovesBetweenPopulations_ReplacesConflictingSlugIdentity()
    {
        await using var seed = FreshContext();
        EquityIssuer trust = await SeedStock(seed, "AAXJ", "0001100663");
        var tracked = MakeFiling(
            trust.Id,
            null,
            "0001100663-25-000001",
            "S000002277",
            "iShares Russell 2000 ETF",
            "iShares Trust",
            new DateOnly(2024, 12, 31),
            netAssets: 2_000m,
            totalAssets: 2_050m
        );
        var swept = MakeFiling(
            null,
            "0001100663",
            "0001100663-25-000002",
            "S000002277",
            "iShares Russell 2000 ETF",
            "iShares Trust",
            new DateOnly(2025, 1, 31),
            netAssets: 2_100m,
            totalAssets: 2_150m
        );
        seed.AddRange(tracked, swept);
        seed.Set<FundSeries>()
            .Add(
                new FundSeries
                {
                    LatestNportFilingId = tracked.Id,
                    IdentityKey = $"cs:{trust.Id}:S000002277",
                    Slug = "ishares-russell-2000-etf-s000002277",
                    EquityIssuerId = trust.Id,
                    SeriesId = "S000002277",
                    SeriesName = "iShares Russell 2000 ETF",
                    LatestReportPeriodDate = tracked.ReportPeriodDate,
                    LatestFilingDate = tracked.FilingDate,
                }
            );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var row = await read.Set<FundSeries>().SingleAsync();
        row.IdentityKey.Should().Be("rc:0001100663:S000002277");
        row.Slug.Should().Be("ishares-russell-2000-etf-s000002277");
        row.EquityIssuerId.Should().BeNull();
        row.NetAssets.Should().Be(2_100m);
    }

    [Fact]
    public async Task RebuildAll_ReprocessedFilingChangesIdentity_ReplacesPriorFilingOwner()
    {
        await using var seed = FreshContext();
        EquityIssuer stock = await SeedStock(seed, "IVV", "0001100663");
        var filing = MakeFiling(
            stock.Id,
            null,
            "0001100663-25-000001",
            "S000002277",
            "iShares Core S&P 500 ETF",
            "iShares Trust",
            new DateOnly(2025, 1, 31),
            netAssets: 2_100m,
            totalAssets: 2_150m
        );
        seed.Add(filing);
        seed.Set<FundSeries>()
            .Add(
                new FundSeries
                {
                    LatestNportFilingId = filing.Id,
                    IdentityKey = $"cs:{stock.Id}",
                    Slug = "ishares-trust-ivv",
                    EquityIssuerId = stock.Id,
                    SeriesId = "",
                    SeriesName = "iShares Trust",
                    LatestReportPeriodDate = filing.ReportPeriodDate,
                    LatestFilingDate = filing.FilingDate,
                }
            );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var row = await read.Set<FundSeries>().SingleAsync();
        row.LatestNportFilingId.Should().Be(filing.Id);
        row.IdentityKey.Should().Be($"cs:{stock.Id}:S000002277");
        row.Slug.Should().Be("ishares-core-s-p-500-etf-s000002277");
        row.SeriesId.Should().Be("S000002277");
    }

    [Fact]
    public async Task RebuildAll_ReplacementUpsertFails_RollsBackConflictingSlugDeletion()
    {
        await using var seed = FreshContext();
        EquityIssuer trust = await SeedStock(seed, "AAXJ", "0001100663");
        var swept = MakeFiling(
            null,
            "0001100663",
            "0001100663-25-000002",
            "S000002277",
            "iShares Russell 2000 ETF",
            "iShares Trust",
            new DateOnly(2025, 1, 31),
            netAssets: 2_100m,
            totalAssets: 2_150m
        );
        seed.Add(swept);
        var previous = new FundSeries
        {
            LatestNportFilingId = Guid.NewGuid(),
            IdentityKey = $"cs:{trust.Id}:S000002277",
            Slug = "ishares-russell-2000-etf-s000002277",
            EquityIssuerId = trust.Id,
            SeriesId = "S000002277",
            SeriesName = "iShares Russell 2000 ETF",
            LatestReportPeriodDate = new DateOnly(2024, 12, 31),
            LatestFilingDate = new DateOnly(2025, 1, 30),
        };
        seed.Add(previous);
        await seed.SaveChangesAsync();

        var service = BuildService([
            new FundClassTicker
            {
                Cik = "0001100663",
                SeriesId = "S000002277",
                ClassId = "C000006768",
                Symbol = "SYMBOL-OVER-16-CHARS",
            },
        ]);

        Func<Task> act = () => service.RebuildAllAsync(CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();

        await using var read = FreshContext();
        var surviving = await read.Set<FundSeries>().SingleAsync();
        surviving.Id.Should().Be(previous.Id);
        surviving.IdentityKey.Should().Be(previous.IdentityKey);
        surviving.Slug.Should().Be(previous.Slug);
    }

    [Fact]
    public async Task RebuildAll_PopulatesFundType_FromLatestNCen()
    {
        await using var seed = FreshContext();
        EquityIssuer cef = await SeedStock(seed, "GAB", "0000038777");
        var filing = MakeFiling(
            cef.Id,
            null,
            "0000038777-25-000001",
            "",
            null,
            "Gabelli Equity Trust",
            new DateOnly(2025, 3, 31),
            netAssets: 1_000m,
            totalAssets: 1_100m
        );
        AddHolding(filing, "037833100", 1_000m);
        seed.Add(filing);
        seed.Add(
            new NCenFiling
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = cef.Id,
                AccessionNumber = "0000038777-25-000099",
                FilingDate = new DateOnly(2025, 2, 1),
                RegistrantName = "Gabelli Equity Trust",
                InvestmentCompanyType = "N-2",
                ReportEndingPeriod = new DateOnly(2024, 12, 31),
            }
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var row = await read.Set<FundSeries>().SingleAsync(s => s.EquityIssuerId == cef.Id);
        row.FundType.Should().Be("N-2");
    }

    [Theory]
    [InlineData("N-1A")]
    [InlineData("S-6")]
    [InlineData("N-2")]
    public async Task RebuildAll_SeriesWithoutTrackedStock_TakesTheTypeItsRegistrantStates(
        string registrationForm
    )
    {
        await using var seed = FreshContext();
        // SEC's N-PORT index pads the CIK, the N-CEN data sets do not.
        seed.AddRange(
            TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)),
            RegistrantReport("36405", registrationForm, new DateOnly(2025, 12, 31))
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000002839", registrationForm));
    }

    [Fact]
    public async Task RebuildAll_RegistrantWithSeveralSeries_GivesEachTheRegistrantsType()
    {
        await using var seed = FreshContext();
        seed.AddRange(
            TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)),
            TrustFiling("0000036405", "S000002848", new DateOnly(2026, 3, 31)),
            TrustFiling("0001100663", "S000004310", new DateOnly(2026, 3, 31)),
            RegistrantReport("36405", "N-1A", new DateOnly(2025, 12, 31))
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes())
            .Should()
            .Equal(("S000002839", "N-1A"), ("S000002848", "N-1A"), ("S000004310", null));
    }

    [Fact]
    public async Task RebuildAll_NewestReportPeriodWins_EvenWhenAnOlderPeriodIsFiledLater()
    {
        await using var seed = FreshContext();
        // The older period has both the later filing date and the higher accession number.
        seed.AddRange(
            TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)),
            RegistrantReport(
                "36405",
                "N-2",
                new DateOnly(2024, 12, 31),
                filed: new DateOnly(2026, 6, 1),
                accession: "0000036405-26-000020"
            ),
            RegistrantReport(
                "36405",
                "N-1A",
                new DateOnly(2025, 12, 31),
                filed: new DateOnly(2026, 3, 1),
                accession: "0000036405-26-000010"
            )
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000002839", "N-1A"));
    }

    [Theory]
    // Filed later under a lower accession number, so only the filing date can make it win.
    [InlineData(20, "0000036405-26-000005")]
    // Filed the same day, so the accession number decides.
    [InlineData(0, "0000036405-26-000020")]
    public async Task RebuildAll_AmendedReport_ReplacesTheReportItAmends(
        int daysAfterOriginal,
        string amendmentAccession
    )
    {
        await using var seed = FreshContext();
        var period = new DateOnly(2025, 12, 31);
        var filed = new DateOnly(2026, 3, 1);
        // The amendment is stored first, so row order cannot decide.
        seed.Add(
            RegistrantReport(
                "36405",
                "N-1A",
                period,
                filed: filed.AddDays(daysAfterOriginal),
                accession: amendmentAccession,
                isAmendment: true
            )
        );
        await seed.SaveChangesAsync();
        seed.AddRange(
            TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)),
            RegistrantReport("36405", "N-2", period, filed, accession: "0000036405-26-000010")
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000002839", "N-1A"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task RebuildAll_NewestReportStatesNoClassification_LeavesTheTypeEmpty(
        string registrationForm
    )
    {
        await using var seed = FreshContext();
        seed.AddRange(
            TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)),
            RegistrantReport("36405", "N-2", new DateOnly(2024, 12, 31)),
            RegistrantReport("36405", registrationForm, new DateOnly(2025, 12, 31))
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000002839", null));
    }

    [Theory]
    [InlineData(false, "N-1A")]
    [InlineData(true, null)]
    public async Task RebuildAll_TrackedStockWithoutItsOwnReport_UsesItsOnlyCik(
        bool hasSecondaryCik,
        string expected
    )
    {
        await using var seed = FreshContext();
        EquityIssuer trust = await SeedStock(seed, "AAXJ", "0001100663");
        if (hasSecondaryCik)
        {
            trust.SecondaryCiks = ["0000036405"];
        }
        seed.AddRange(
            TrackedFiling(trust.Id, "S000004310", new DateOnly(2026, 3, 31)),
            RegistrantReport("1100663", "N-1A", new DateOnly(2025, 12, 31))
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000004310", expected));
    }

    [Theory]
    [InlineData("N-2", 0)]
    [InlineData("N-1A", 1)]
    public async Task RebuildAll_TrackedStockStatesAType_KeepsItAndCountsADisagreement(
        string registrantForm,
        int disagreements
    )
    {
        await using var seed = FreshContext();
        EquityIssuer fund = await SeedStock(seed, "GAB", "0000038777");
        seed.AddRange(
            TrackedFiling(fund.Id, "S000009700", new DateOnly(2026, 3, 31)),
            new NCenFiling
            {
                EquityIssuerId = fund.Id,
                AccessionNumber = "0000038777-26-000099",
                FilingDate = new DateOnly(2026, 3, 1),
                InvestmentCompanyType = "N-2",
                ReportEndingPeriod = new DateOnly(2025, 12, 31),
            },
            RegistrantReport("38777", registrantForm, new DateOnly(2026, 1, 31))
        );
        await seed.SaveChangesAsync();
        var logger = Substitute.For<ILogger<FundSeriesRefreshService>>();

        await BuildService(logger: logger).RebuildAllAsync(CancellationToken.None);

        (await ReadFundTypes()).Should().Equal(("S000009700", "N-2"));
        logger
            .ReceivedCalls()
            .SelectMany(call => call.GetArguments())
            .OfType<IReadOnlyList<KeyValuePair<string, object>>>()
            .SelectMany(state => state)
            .Where(value => value.Key == "Disagreements")
            .Select(value => value.Value)
            .Should()
            .Equal(disagreements);
    }

    [Fact]
    public async Task RebuildAll_ExistingRowWithoutType_IsFilledOnceAndThenUnchanged()
    {
        await using var seed = FreshContext();
        seed.Add(TrustFiling("0000036405", "S000002839", new DateOnly(2026, 3, 31)));
        await seed.SaveChangesAsync();
        await BuildService().RebuildAllAsync(CancellationToken.None);
        (await ReadFundTypes()).Should().Equal(("S000002839", null));

        seed.Add(RegistrantReport("36405", "N-1A", new DateOnly(2025, 12, 31)));
        await seed.SaveChangesAsync();
        await BuildService().RebuildAllAsync(CancellationToken.None);
        await using var read = FreshContext();
        var filled = await read.Set<FundSeries>().AsNoTracking().SingleAsync();
        filled.FundType.Should().Be("N-1A");

        await BuildService().RebuildAllAsync(CancellationToken.None);

        // ComputedAt is the prune watermark, so every pass moves it.
        var again = await read.Set<FundSeries>().AsNoTracking().SingleAsync();
        again.Should().BeEquivalentTo(filled, options => options.Excluding(row => row.ComputedAt));
    }

    [Fact]
    public async Task RebuildAll_PrunesStaleRowsAndUpdatesExistingInPlace()
    {
        await using var seed = FreshContext();
        EquityIssuer cef = await SeedStock(seed, "GAB", "0000038777");
        var filing = MakeFiling(
            cef.Id,
            null,
            "0000038777-25-000001",
            "",
            null,
            "Gabelli Equity Trust",
            new DateOnly(2025, 3, 31),
            netAssets: 1_000m,
            totalAssets: 1_100m
        );
        AddHolding(filing, "037833100", 1_000m);
        seed.Add(filing);
        // A stale directory row no NPORT filing resolves to, plus an outdated row for the series
        // that still exists — the run must drop the first and overwrite the second.
        seed.AddRange(
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = "rc:9999999999:S000099999",
                Slug = "ghost-fund-s000099999",
                RegistrantCik = "9999999999",
                SeriesId = "S000099999",
                SeriesName = "Ghost Fund",
                RegistrantName = "Ghost Trust",
                LatestReportPeriodDate = new DateOnly(2020, 1, 1),
                LatestFilingDate = new DateOnly(2020, 1, 15),
                NetAssets = 42m,
                PositionCount = 1,
                ComputedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            },
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = $"cs:{cef.Id}",
                Slug = "stale-slug",
                EquityIssuerId = cef.Id,
                SeriesId = "",
                SeriesName = "Gabelli Equity Trust",
                RegistrantName = "Gabelli Equity Trust",
                Ticker = "GAB",
                LatestReportPeriodDate = new DateOnly(2024, 1, 1),
                LatestFilingDate = new DateOnly(2024, 1, 15),
                NetAssets = 1m,
                PositionCount = 99,
                ComputedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            }
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<FundSeries>().ToListAsync();
        rows.Should().ContainSingle("the ghost row with no current filing is pruned");
        rows[0].EquityIssuerId.Should().Be(cef.Id);
        rows[0].NetAssets.Should().Be(1_000m, "the surviving row is overwritten with fresh stats");
        rows[0].PositionCount.Should().Be(1);
        rows[0].Slug.Should().Be("gabelli-equity-trust-gab");
    }

    [Fact]
    public async Task ResolveIdentifier_ExactTickerAndVerifiedAlias_TranslateOnPostgres()
    {
        await using var db = FreshContext();
        db.AddRange(
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = "rc:1100663:S000004310",
                Slug = "ishares-core-sp-500-etf-s000004310",
                RegistrantCik = "1100663",
                SeriesId = "S000004310",
                SeriesName = "ISHARES CORE S&P 500 ETF",
                RegistrantName = "ISHARES TRUST",
                Ticker = "IVV",
            },
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = "rc:0000102909:S000002839",
                Slug = "vanguard-500-index-fund-s000002839",
                RegistrantCik = "0000102909",
                SeriesId = "S000002839",
                SeriesName = "VANGUARD 500 INDEX FUND",
                RegistrantName = "VANGUARD INDEX FUNDS",
                ClassTickers = ["VOO", "VFIAX"],
            }
        );
        await db.SaveChangesAsync();

        var repository = new FundSeriesRepository(db);
        var exact = await repository
            .ResolveIdentifier("ivv")
            .Select(f => f.SeriesName)
            .ToListAsync();
        var alias = await repository
            .ResolveIdentifier("VOO")
            .Select(f => f.SeriesName)
            .ToListAsync();
        var listedAlias = await repository
            .ResolveListedClassTicker("voo")
            .Select(f => f.SeriesName)
            .ToListAsync();
        var slugIsNotAListedTicker = await repository
            .ResolveListedClassTicker("vanguard-500-index-fund-s000002839")
            .ToListAsync();

        exact.Should().ContainSingle().Which.Should().Be("ISHARES CORE S&P 500 ETF");
        alias.Should().ContainSingle().Which.Should().Be("VANGUARD 500 INDEX FUND");
        listedAlias.Should().ContainSingle().Which.Should().Be("VANGUARD 500 INDEX FUND");
        slugIsNotAListedTicker.Should().BeEmpty();

        db.Add(
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = "rc:9999999999:S000099999",
                Slug = "conflicting-voo-series-s000099999",
                RegistrantCik = "9999999999",
                SeriesId = "S000099999",
                SeriesName = "CONFLICTING SERIES",
                RegistrantName = "CONFLICTING REGISTRANT",
                ClassTickers = ["VOO"],
            }
        );
        await db.SaveChangesAsync();

        var ambiguous = await repository.ResolveListedClassTicker("VOO").ToListAsync();
        ambiguous.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveListedClassTicker_SeriesAnotherIssuerOwns_NeverDescribesTheListing()
    {
        // CPII's shape: SEC's fund-class directory still names the trust's ended series while
        // another registrant's fund trades the symbol.
        await using var db = FreshContext();
        var trust = new EquityIssuer { Name = "Ended fund trust", Cik = "0001742912" };
        var claimant = new EquityIssuer { Name = "Live fund trust", Cik = "0001096012" };
        db.AddRange(trust, claimant);
        await db.SaveChangesAsync();
        db.Add(
            new FundSeries
            {
                LatestNportFilingId = Guid.NewGuid(),
                IdentityKey = $"cs:{trust.Id}:S000076008",
                Slug = "ended-fund-s000076008",
                EquityIssuerId = trust.Id,
                SeriesId = "S000076008",
                SeriesName = "ENDED FUND",
                ClassTickers = ["CPII"],
            }
        );
        await db.SaveChangesAsync();
        var repository = new FundSeriesRepository(db);

        var own = await repository
            .ResolveListedClassTicker("cpii", trust.Id)
            .Select(series => series.SeriesId)
            .ToListAsync();
        var other = await repository.ResolveListedClassTicker("CPII", claimant.Id).ToListAsync();

        own.Should().ContainSingle().Which.Should().Be("S000076008");
        other.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveListedClassTicker_IssuersSeriesWithNoClassTicker_ResolvesByItsNewestAnnualReport()
    {
        // DVIN's shape: SEC's fund-class directory lists no class for the series, and its newest
        // annual report lists the symbol on an exchange.
        await using var db = FreshContext();
        var trust = new EquityIssuer { Name = "Defined volatility trust", Cik = "0001580843" };
        var other = new EquityIssuer { Name = "Other trust", Cik = "0001580844" };
        db.AddRange(trust, other);
        await db.SaveChangesAsync();
        db.AddRange(
            OwnedSeries(trust, "S000091346", []),
            OwnedSeries(trust, "S000091347", []),
            OwnedSeries(trust, "S000091348", ["DVSP"])
        );
        db.AddRange(
            AnnualReport("S000091346", new DateOnly(2024, 10, 31), "DVQQ"),
            AnnualReport("S000091346", new DateOnly(2025, 10, 31), "DVIN"),
            AnnualReport("S000091347", new DateOnly(2025, 10, 31), "DVQQ")
        );
        await db.SaveChangesAsync();
        var repository = new FundSeriesRepository(db);

        async Task<List<string>> Resolve(string ticker, Guid issuerId) =>
            await repository
                .ResolveListedClassTicker(ticker, issuerId)
                .Select(series => series.SeriesId)
                .ToListAsync();

        (await Resolve("dvin", trust.Id)).Should().Equal("S000091346");
        (await Resolve("DVIN", other.Id)).Should().BeEmpty();
        // Only the newest report speaks: an older one listed DVQQ for the first series too.
        (await Resolve("DVQQ", trust.Id))
            .Should()
            .Equal("S000091347");
        (await Resolve("DVSP", trust.Id)).Should().Equal("S000091348");
    }

    [Fact]
    public async Task ResolveListedClassTicker_TwoSeriesOfTheIssuerListTheSymbol_ResolvesToNothing()
    {
        await using var db = FreshContext();
        var trust = new EquityIssuer { Name = "Defined volatility trust", Cik = "0001580843" };
        db.Add(trust);
        await db.SaveChangesAsync();
        db.AddRange(OwnedSeries(trust, "S000091346", []), OwnedSeries(trust, "S000091347", []));
        db.AddRange(
            AnnualReport("S000091346", new DateOnly(2025, 10, 31), "DVIN"),
            AnnualReport("S000091347", new DateOnly(2025, 10, 31), "DVIN")
        );
        await db.SaveChangesAsync();

        (
            await new FundSeriesRepository(db)
                .ResolveListedClassTicker("DVIN", trust.Id)
                .ToListAsync()
        )
            .Should()
            .BeEmpty();
    }

    private static FundSeries OwnedSeries(
        EquityIssuer owner,
        string seriesId,
        List<string> classTickers
    ) =>
        new()
        {
            LatestNportFilingId = Guid.NewGuid(),
            IdentityKey = $"cs:{owner.Id}:{seriesId}",
            Slug = $"fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = owner.Id,
            SeriesId = seriesId,
            SeriesName = $"FUND {seriesId}",
            ClassTickers = classTickers,
        };

    private static int _annualReports;

    private static NCenRegistrantReport AnnualReport(
        string seriesId,
        DateOnly period,
        string ticker
    )
    {
        var accession = $"0003000000-26-{Interlocked.Increment(ref _annualReports):D6}";
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = "1580843",
            FilingDate = period.AddDays(70),
            ReportEndingPeriod = period,
            DataSetYear = period.Year + 1,
            DataSetQuarter = 1,
        };
        var fund = new NCenFundReport
        {
            FundId = $"{accession}:{seriesId}",
            SeriesId = seriesId,
            RegistrantCik = "1580843",
            AccessionNumber = accession,
            FilingDate = report.FilingDate,
            ReportEndingPeriod = period,
        };
        fund.ExchangeListings.Add(
            new NCenFundExchangeListing { Exchange = "XNMS", Ticker = ticker }
        );
        report.Funds.Add(fund);
        return report;
    }

    [Fact]
    public void BuildSeriesTickerMap_RefusesSymbolsClaimedByMultipleSeries()
    {
        var map = FundSeriesRefreshService.BuildSeriesTickerMap([
            new FundClassTicker { SeriesId = "S000000001", Symbol = "DUP" },
            new FundClassTicker { SeriesId = "S000000002", Symbol = "DUP" },
            new FundClassTicker { SeriesId = "S000000002", Symbol = "UNIQUE" },
        ]);

        map.Should().NotContainKey("S000000001");
        map.Should().ContainKey("S000000002").WhoseValue.Should().Equal("UNIQUE");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildAll_UnavailableClassTickerDirectory_PreservesStoredTickerMetadata(
        bool returnsEmptyDirectory
    )
    {
        await using var seed = FreshContext();
        EquityIssuer trust = await SeedStock(seed, "VTI", "0000102909");
        var filing = MakeFiling(
            trust.Id,
            null,
            "0000102909-26-000001",
            "S000002848",
            "VANGUARD TOTAL STOCK MARKET INDEX FUND",
            "VANGUARD INDEX FUNDS",
            new DateOnly(2026, 3, 31),
            netAssets: 2_000m,
            totalAssets: 2_100m
        );
        seed.Add(filing);
        seed.Add(
            new FundSeries
            {
                LatestNportFilingId = filing.Id,
                IdentityKey = "rc:0000102909:S000002848",
                Slug = "vanguard-total-stock-market-index-fund-s000002848",
                RegistrantCik = "0000102909",
                SeriesId = "S000002848",
                Ticker = null,
                ClassTickers = ["VTI", "VTSAX"],
                LatestReportPeriodDate = filing.ReportPeriodDate,
                LatestFilingDate = filing.FilingDate,
            }
        );
        await seed.SaveChangesAsync();

        await BuildService(returnsEmptyDirectory ? [] : null)
            .RebuildAllAsync(CancellationToken.None);

        await using var read = FreshContext();
        var row = await read.Set<FundSeries>().SingleAsync();
        row.IdentityKey.Should().Be($"cs:{trust.Id}:S000002848");
        row.ClassTickers.Should().Equal("VTI", "VTSAX");
        row.Ticker.Should().BeNull();
        row.NetAssets.Should().Be(2_000m);
    }

    private static async Task<EquityIssuer> SeedStock(
        EquiblesFinancialDbContext ctx,
        string ticker,
        string cik
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Fund",
            Cik: cik
        );
        ctx.Add(stock);
        await ctx.SaveChangesAsync();
        return stock;
    }

    private async Task<List<(string SeriesId, string FundType)>> ReadFundTypes()
    {
        await using var read = FreshContext();
        var rows = await read.Set<FundSeries>().OrderBy(row => row.SeriesId).ToListAsync();
        return rows.Select(row => (row.SeriesId, row.FundType)).ToList();
    }

    private static NportFiling TrustFiling(string cik, string seriesId, DateOnly period) =>
        MakeFiling(
            null,
            cik,
            $"{cik}-26-{seriesId[^6..]}",
            seriesId,
            seriesId,
            cik,
            period,
            1m,
            1m
        );

    private static NportFiling TrackedFiling(Guid issuerId, string seriesId, DateOnly period) =>
        MakeFiling(
            issuerId,
            null,
            $"0000000001-26-{seriesId[^6..]}",
            seriesId,
            seriesId,
            seriesId,
            period,
            1m,
            1m
        );

    private static NCenRegistrantReport RegistrantReport(
        string cik,
        string registrationForm,
        DateOnly period,
        DateOnly? filed = null,
        string accession = null,
        bool isAmendment = false
    ) =>
        new()
        {
            AccessionNumber =
                accession ?? $"0004000000-26-{Interlocked.Increment(ref _annualReports):D6}",
            RegistrantCik = cik,
            InvestmentCompanyType = registrationForm,
            FilingDate = filed ?? period.AddDays(70),
            ReportEndingPeriod = period,
            IsAmendment = isAmendment,
            DataSetYear = period.Year + 1,
            DataSetQuarter = 1,
        };

    private static NportFiling MakeFiling(
        Guid? commonStockId,
        string registrantCik,
        string accession,
        string seriesId,
        string seriesName,
        string registrantName,
        DateOnly reportPeriod,
        decimal netAssets,
        decimal totalAssets,
        int? reportedHoldingCount = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = commonStockId,
            RegistrantCik = registrantCik,
            AccessionNumber = accession,
            FilingDate = reportPeriod.AddDays(30),
            RegistrantName = registrantName,
            SeriesName = seriesName,
            SeriesId = seriesId,
            ReportPeriodDate = reportPeriod,
            ReportPeriodEnd = reportPeriod.AddMonths(9),
            TotalAssets = totalAssets,
            NetAssets = netAssets,
            ReportedHoldingCount = reportedHoldingCount,
        };

    private static void AddHolding(NportFiling filing, string cusip, decimal valueUsd) =>
        filing.Holdings.Add(
            new NportHolding
            {
                Id = Guid.NewGuid(),
                Cusip = cusip,
                Name = cusip,
                Balance = valueUsd,
                Units = "NS",
                Currency = "USD",
                ValueUsd = valueUsd,
                PayoffProfile = "Long",
                AssetCategory = "EC",
                IssuerCategory = "CORP",
            }
        );
}
