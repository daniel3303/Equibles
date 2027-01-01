using System.Data.Common;
using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit.Abstractions;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public partial class LatePositionImportTests(ParadeDbFixture fixture, ITestOutputHelper output)
    : IAsyncLifetime
{
    private const string Old = "000001100";
    private const string Live = "000009100";
    private const string Cik = "123";
    private static readonly DateOnly Report = new(2024, 3, 31);
    private static readonly DateOnly Last = new(2024, 2, 15);
    private static readonly DateOnly Min = new(2020, 1, 1);
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly Probe _probe = new();
    private ServiceProvider _services;
    private Guid _issuer;
    private Guid _series;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _services = new ServiceCollection()
            .AddScoped(_ => fixture.CreateDbContext(o => o.AddInterceptors(_probe)))
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<InstitutionalHolderRepository>()
            .AddScoped<InstitutionalHoldingRepository>()
            .AddScoped<HoldingsImportFailureRepository>()
            .AddScoped<ProcessedFilingRepository>()
            .AddScoped<Form13FConfidentialFilingRepository>()
            .BuildServiceProvider();
        await using var db = fixture.CreateDbContext();
        var issuer = EquityIssuerSeed.Create(Ticker: "CO", Name: "Company", Cusip: Live);
        _issuer = issuer.Id;
        var series = Series();
        _series = series.Id;
        db.AddRange(
            issuer,
            series,
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = issuer.Id,
                Cusip = Old,
                LastSettledOn = Last,
                ProofKind = CusipHandoverProof.OwnRecord,
            },
            new CusipHandoverVerdict
            {
                EquityIssuerId = issuer.Id,
                Cusip = Old,
                ListedTicker = "OLDER",
                Verdict = CusipHandoverOutcome.Proven,
                ProofKind = CusipHandoverProof.OwnRecord,
                LastSettledOn = Last,
                NextCusip = Live,
                NextStartsOn = Last.AddDays(1),
            }
        );
        for (var index = 0; index < 3; index++)
            db.Add(
                new CusipArchiveFiling
                {
                    Cusip = Live,
                    AccessionNumber = $"price-{index}",
                    FilerCik = $"20{index}",
                    ReportDate = Report,
                    FilingDate = Report.AddDays(40),
                    PositionsRead = true,
                    Shares = 100,
                    FiledValue = 10000,
                }
            );
        await db.SaveChangesAsync();
    }

    private LateCusipSeries Series() =>
        new()
        {
            EquityIssuerId = _issuer,
            Cusip = Old,
            LastSettledOn = Last,
            QuarterBefore = new(2023, 12, 31),
            QuarterAfter = Report,
            IsActive = true,
            IsConverted = true,
            ChainStatus = LateCusipChainStatus.Complete,
            ChainCusips = [Live],
            ChainStartsOn = [Last.AddDays(1)],
        };

    public Task DisposeAsync() => _services.DisposeAsync().AsTask();

    private HoldingsImportService Importer(bool enforce = true)
    {
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new Dictionary<(Guid, string, DateOnly), decimal>
                    {
                        [(_issuer, null, Report)] = 100,
                        [(_other, null, Report)] = 100,
                    }
                )
            );
        return new HoldingsImportService(
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HoldingsImportService>.Instance,
            Options.Create(new WorkerOptions { EnforceLateCusipPositions = enforce }),
            prices,
            _bus
        );
    }

    private LatePositionService Worker(EquiblesFinancialDbContext db, bool enforce = true) =>
        new(
            db,
            Importer(enforce),
            null,
            null,
            new HoldingsRealtimeReplaySignal(),
            NullLogger<LatePositionService>.Instance
        );

    private static Parsed13FHolding Leg(
        string cusip = Old,
        long value = 10000,
        long shares = 100
    ) =>
        new()
        {
            Cusip = cusip,
            Shares = shares,
            Value = value,
            ShareType = "SH",
            InvestmentDiscretion = "SOLE",
            TitleOfClass = "COM",
            VotingAuthSole = shares,
        };

    private static ZipArchive Filing(
        Parsed13FHolding[] parts,
        string accession = "a",
        string amendment = null,
        DateOnly? report = null,
        string cik = Cik
    ) =>
        new Realtime13FArchiveBuilder().Build([
            new Parsed13FFiling
            {
                Cik = cik,
                AccessionNumber = accession,
                PeriodOfReport = report ?? Report,
                FilingDate = (report ?? Report).AddDays(40),
                FilingManagerName = "Manager",
                IsAmendment = amendment != null,
                AmendmentType = amendment,
                Holdings = [.. parts],
            },
        ]);

    private async Task<ImportResult> Import(
        Parsed13FHolding[] parts,
        string accession = "a",
        string amendment = null,
        DateOnly? report = null,
        bool enforce = true
    )
    {
        using var source = Filing(parts, accession, amendment, report);
        return await Importer(enforce).ImportDataSet(source, Min, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_OffPriceOldLeg_PreservesLiveAndRawEvidenceOnReplay(bool reverse)
    {
        var parts = new[] { Leg(value: 5000), Leg(Live, 12000, 120) };
        if (reverse)
            Array.Reverse(parts);
        await Import(parts, enforce: false);
        await Import(parts);
        await Import(parts);
        await using var db = fixture.CreateDbContext();
        var holding = await db.Set<InstitutionalHolding>().SingleAsync();
        (holding.Cusip, holding.Shares, holding.FiledValue).Should().Be((Live, 120L, (long?)12000));
        holding.ManagerEntries.Should().ContainSingle().Which.Shares.Should().Be(120);
        var evidence = await db.Set<LateCusipPosition>().ToListAsync();
        evidence.Should().HaveCount(2);
        var old = evidence.Single(p => p.IsLate);
        old.Reason.Should().Be(LatePositionReason.OffPrice);
        old.SeriesId.Should().Be(_series);
        old.RawValue.Should().Be(5000);
        old.SourceLegs.Should().Contain("Discretion");
        old.PublishedShares.Should().Be(0);
        (await db.Set<InstitutionalFiling>().SingleAsync()).TotalValue.Should().Be(12000);
    }

    [Theory]
    [InlineData("match", 100)]
    [InlineData("votes", 200)]
    [InlineData("manager", 200)]
    [InlineData("discretion", 200)]
    [InlineData("zero", 200)]
    public async Task Import_DualReport_RequiresPositiveValuesAndMatchingProvenance(
        string change,
        long shares
    )
    {
        var old = Leg();
        var live = Leg(Live);
        if (change == "votes")
            live.VotingAuthSole = 90;
        if (change == "manager")
            live.OtherManagers = "2";
        if (change == "discretion")
            live.InvestmentDiscretion = "DFND";
        if (change == "zero")
            old.Value = live.Value = 0;
        await Import([old, live]);
        await using var db = fixture.CreateDbContext();
        var holding = await db.Set<InstitutionalHolding>().SingleAsync();
        holding.Shares.Should().Be(shares);
        var part = await db.Set<LateCusipPosition>().SingleAsync(p => p.Cusip == Old);
        (part.Reason == LatePositionReason.Duplicate).Should().Be(change == "match");
        if (change == "zero")
            holding.FiledValue.Should().BeNull();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("undated")]
    [InlineData("disputed")]
    [InlineData("candidate")]
    [InlineData("withdrawn")]
    public async Task Import_IncompleteEvidence_IntentionalPending(string change)
    {
        await using var db = fixture.CreateDbContext();
        var series = await db.Set<LateCusipSeries>().SingleAsync();
        if (change == "missing")
            db.Remove(series);
        if (change == "candidate")
            series.IsConverted = false;
        if (change == "undated")
        {
            series.LastSettledOn = null;
            (await db.Set<EquityIssuerCusipAlias>().SingleAsync()).LastSettledOn = null;
        }
        if (change == "disputed")
            series.ChainStatus = LateCusipChainStatus.Disputed;
        if (change == "withdrawn")
            (await db.Set<CusipHandoverVerdict>().SingleAsync()).WithdrawalProof =
                CusipWithdrawalProof.LaterUser;
        await db.SaveChangesAsync();
        var result = await Import([Leg()]);
        result.IsComplete.Should().BeTrue();
        result.IntentionalExclusion.Should().BeTrue();
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<LateCusipPosition>().SingleAsync())
            .Reason.Should()
            .Be(LatePositionReason.Pending);
    }

    [Fact]
    public async Task Record_ReversedAndRepeated_OnlyWritesEvidence()
    {
        await using var db = fixture.CreateDbContext();
        foreach (var reverse in new[] { false, true })
        {
            var legs = new[] { Leg(value: 5000), Leg(Live) };
            if (reverse)
                Array.Reverse(legs);
            using var archive = Filing(legs);
            await Importer(false).RecordLate(archive, new HashSet<string> { "a" }, Min, default);
        }
        var evidence = await db.Set<LateCusipPosition>().AsNoTracking().ToListAsync();
        evidence.Should().HaveCount(2).And.OnlyContain(p => !p.IsApplied);
        await Worker(db, false).Reconcile(default);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalHolder>().CountAsync()).Should().Be(0);
        (await db.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(0);
        (await db.Set<ProcessedFiling>().CountAsync()).Should().Be(0);
        _bus.ReceivedCalls().Should().BeEmpty();
        await Worker(db).Reconcile(default);
        (await db.Set<HoldingsLateRecoveryFiling>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(_issuer);
    }

    [Fact]
    public async Task Import_AdditionThenAllHeldRestatement_CannotBeUndoneByOlderReplay()
    {
        await Import([Leg(Live)]);
        await Import([Leg(value: 6000)], "b", "NEW HOLDINGS");
        await using var db = fixture.CreateDbContext();
        var restated = await Import([Leg(value: 4000)], "c", "RESTATEMENT");
        restated.IntentionalExclusion.Should().BeTrue();
        await Import([Leg(value: 10000)], "b", "NEW HOLDINGS");
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
        (await db.Set<LateCusipPosition>().SingleAsync(p => p.AccessionNumber == "b"))
            .SupersededBy.Should()
            .Be("c");
    }

    // An older parser stored rows of the filing under another quarter. The filing that replaced it since
    // speaks for its own quarter only.
    [Fact]
    public async Task Import_ReplacedFilingIsStoredUnderAnotherQuarter_StillClearsThoseRows()
    {
        var other = Report.AddMonths(-3);
        await Import([Leg(value: 6000)]);
        await Import([Leg(value: 4000)], "c", "RESTATEMENT");
        await Import([Leg(Live)], "other", report: other);
        await using var db = fixture.CreateDbContext();
        await db.Set<InstitutionalHolding>()
            .ExecuteUpdateAsync(set => set.SetProperty(h => h.AccessionNumber, "a"));

        var replayed = await Import([Leg(value: 6000)]);

        replayed.IntentionalExclusion.Should().BeTrue();
        replayed.VacatedDates.Should().Equal(other);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Import_SeriesReplacedAtEqualVersion_RetriesFreshCapture()
    {
        var replacement = Series();
        replacement.ChainStatus = LateCusipChainStatus.Disputed;
        _probe.BeforeLock = async () =>
        {
            await using var db = fixture.CreateDbContext();
            await db.Set<LateCusipSeries>().ExecuteDeleteAsync();
            db.Add(replacement);
            await db.SaveChangesAsync();
        };
        var result = await Import([Leg()]);
        result.IsComplete.Should().BeTrue();
        result.ConflictedFilings.Should().BeEmpty();
        await using var read = fixture.CreateDbContext();
        var stored = await read.Set<LateCusipPosition>().SingleAsync();
        stored.SeriesId.Should().Be(replacement.Id);
        stored.Reason.Should().Be(LatePositionReason.Pending);
    }

    [Fact]
    public async Task Import_LegClassesAndEarlyShares_BypassLateDecision()
    {
        var call = Leg(value: 4000);
        call.PutCall = "Call";
        var bond = Leg(value: 4000);
        bond.ShareType = "PRN";
        await Import([call, bond, Leg(value: 4000)]);
        await Import([Leg(value: 4000)], "before", report: new(2023, 12, 31));
        await using var db = fixture.CreateDbContext();
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(3);
        (await db.Set<LateCusipPosition>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reconcile_BreachWithdrawsMergedPositionAndQueuesRelease()
    {
        await Import([Leg(), Leg(Live, 12000, 120)]);
        await using var db = fixture.CreateDbContext();
        var quarter = new LateCusipQuarter
        {
            SeriesId = _series,
            ReportDate = Report,
            NearestIsHeld = true,
            IsHeld = false,
        };
        db.Add(quarter);
        await db.Set<LateCusipSeries>()
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DecisionVersion, 2L));
        await db.SaveChangesAsync();
        await Worker(db).Reconcile(default);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
        (await db.Set<EquityIssuerCusipAlias>().CountAsync()).Should().Be(1);
        var failures = new HoldingsImportFailureRepository(db);
        var coverage = new HoldingsImportCoverage(
            failures,
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );
        (await coverage.GetIncompleteReason(default, _issuer)).Should().Contain("being reconciled");
        (await failures.GetWithheldBeyondRescans().CountAsync()).Should().Be(0);
        await Import([Leg(), Leg(Live, 12000, 120)]);
        (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(120);
        await failures.Resolve("a", default);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(0);
        await db.Set<LateCusipQuarter>()
            .ExecuteUpdateAsync(set => set.SetProperty(q => q.NearestIsHeld, false));
        await db.Set<LateCusipSeries>()
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DecisionVersion, 3L));
        await Worker(db).Reconcile(default);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(1);
        await Import([Leg(), Leg(Live, 12000, 120)]);
        (await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync()).Shares.Should().Be(220);
    }

    // The alias had no last day, so the filing counted as late and waited. Evidence then dates the number
    // past the quarter-end: its shares are the issuer's ordinary ones.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_LateFilingBecomesOrdinary_RestoresItsSharesOnce(bool withLiveLeg)
    {
        Parsed13FHolding[] parts = withLiveLeg ? [Leg(), Leg(Live, 12000, 120)] : [Leg()];
        await using var db = fixture.CreateDbContext();
        await DateOldNumber(db, null, version: 1);
        await Import(parts);
        (await db.Set<InstitutionalHolding>().AsNoTracking().SumAsync(h => h.Shares))
            .Should()
            .Be(withLiveLeg ? 120 : 0);
        (await OldLeg(db)).Reason.Should().Be(LatePositionReason.Pending);
        await DateOldNumber(db, new(2024, 4, 15), version: 2);

        await Worker(db).Reconcile(default);

        var failures = new HoldingsImportFailureRepository(db);
        (await failures.GetLateRecoveries().SingleAsync()).AccessionNumber.Should().Be("a");
        var attempt = (await failures.GetAll().AsNoTracking().SingleAsync()).LastAttemptAt;
        await Worker(db).Reconcile(default);
        (await failures.GetAll().AsNoTracking().SingleAsync())
            .LastAttemptAt.Should()
            .Be(attempt, "the replay is queued already");

        await Import(parts);
        await failures.Resolve("a", default);
        var restored = await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
        (restored.Shares, restored.FiledValue)
            .Should()
            .Be(withLiveLeg ? (220L, (long?)22000) : (100L, (long?)10000));
        var settled = await OldLeg(db);
        await Worker(db).Reconcile(default);
        (await OldLeg(db)).CheckedAt.Should().Be(settled.CheckedAt, "nothing is left to check");
        (await failures.GetLateRecoveries().CountAsync()).Should().Be(0);
    }

    // Without enforcement the shares were never withheld, so there is nothing to recover.
    [Fact]
    public async Task Reconcile_RecordedLateFilingBecomesOrdinary_RetiresTheEvidenceAlone()
    {
        await using var db = fixture.CreateDbContext();
        await DateOldNumber(db, null, version: 1);
        await Import([Leg()], enforce: false);
        using (var archive = Filing([Leg()]))
            await Importer(false).RecordLate(archive, new HashSet<string> { "a" }, Min, default);
        var published = await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
        await DateOldNumber(db, new(2024, 4, 15), version: 2);

        await Worker(db, false).Reconcile(default);

        var retired = await OldLeg(db);
        (retired.SupersededBy, retired.IsApplied).Should().Be(("a", false));
        await Worker(db, false).Reconcile(default);
        (await OldLeg(db)).CheckedAt.Should().Be(retired.CheckedAt, "nothing is left to check");
        var after = await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync();
        (after.Id, after.Shares, after.Value, after.FiledValue, after.Cusip)
            .Should()
            .Be(
                (
                    published.Id,
                    published.Shares,
                    published.Value,
                    published.FiledValue,
                    published.Cusip
                )
            );
        (await db.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(0);

        // Enforcement that starts later has nothing to undo either.
        await Worker(db).Reconcile(default);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(0);
    }

    private static Task<LateCusipPosition> OldLeg(EquiblesFinancialDbContext db) =>
        db.Set<LateCusipPosition>().AsNoTracking().SingleAsync(p => p.Cusip == Old);

    // What a conversion and the quarter pass leave behind when they date the number anew.
    private static async Task DateOldNumber(
        EquiblesFinancialDbContext db,
        DateOnly? last,
        long version
    )
    {
        await db.Set<EquityIssuerCusipAlias>()
            .ExecuteUpdateAsync(set => set.SetProperty(alias => alias.LastSettledOn, last));
        await db.Set<LateCusipSeries>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(series => series.LastSettledOn, last)
                    .SetProperty(series => series.DecisionVersion, version)
            );
    }

    [Fact]
    public async Task Import_CommandCount_IsBoundedPerFiling()
    {
        _probe.Count = 0;
        await Import([Leg(Live)], "ordinary", enforce: false);
        var ordinary = _probe.Count;
        _probe.Count = 0;
        await Import([Leg(Live)], "ordinary");
        var enabled = _probe.Count;
        _probe.Count = 0;
        await Import(Enumerable.Range(0, 100).Select(_ => Leg()).ToArray(), "affected");
        output.WriteLine(
            $"Commands: ordinary {ordinary}, enabled {enabled}, 100 late rows {_probe.Count}"
        );
        _probe.Count.Should().BeLessThan(ordinary + 30);
    }

    [Fact]
    public async Task Import_OneMissingValue_NeverUsesAPartialFiledSum()
    {
        var old = Leg();
        old.MissingValue = true;
        await Import([old, Leg(Live)]);
        await using var db = fixture.CreateDbContext();
        var holding = await db.Set<InstitutionalHolding>().SingleAsync();
        holding.Shares.Should().Be(200);
        holding.FiledValue.Should().BeNull();
        (await db.Set<LateCusipPosition>().SingleAsync(p => p.IsLate)).RawValue.Should().BeNull();
    }

    [Fact]
    public async Task Import_VotesOmittedInXml_CannotProveADuplicate()
    {
        var old = new Filing13FXmlParser()
            .ParseInformationTable(
                $"""
                <informationTable><infoTable><cusip>{Old}</cusip><value>10000</value>
                <shrsOrPrnAmt><sshPrnamt>100</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <investmentDiscretion>SOLE</investmentDiscretion></infoTable></informationTable>
                """
            )
            .Single();
        var live = Leg(Live);
        live.VotingAuthSole = 0;
        await Import([old, live]);
        await using var db = fixture.CreateDbContext();
        (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(200);
    }

    [Fact]
    public async Task Import_InheritedHoldAtUnreadQuarter_DiagnosticCannotRelease()
    {
        await using var db = fixture.CreateDbContext();
        var series = await db.Set<LateCusipSeries>().SingleAsync();
        var june = new DateOnly(2024, 6, 30);
        series.StopsBefore = june;
        db.Add(
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = Report,
                NearestIsHeld = true,
            }
        );
        await db.SaveChangesAsync();
        await Import([Leg()], report: june);
        (await db.Set<LateCusipPosition>().SingleAsync())
            .Reason.Should()
            .Be(LatePositionReason.Held);
    }

    [Theory]
    [InlineData(false, LatePositionReason.Provisional)]
    [InlineData(true, LatePositionReason.Pending)]
    public async Task Import_Provisional_RequiresThreeIndependentFilers(
        bool incomplete,
        LatePositionReason reason
    )
    {
        await using var db = fixture.CreateDbContext();
        (await db.Set<LateCusipSeries>().SingleAsync()).StopsBefore = Report;
        var price = await db.Set<CusipArchiveFiling>().SingleAsync(f => f.FilerCik == "202");
        price.PositionsRead = !incomplete;
        db.Add(
            new CusipArchiveFiling
            {
                Cusip = Live,
                FilerCik = "0000000200",
                AccessionNumber = "repeat",
                ReportDate = Report,
                FilingDate = Report.AddDays(40),
                PositionsRead = true,
                Shares = 100,
                FiledValue = 10000,
            }
        );
        await db.SaveChangesAsync();
        await Import([Leg()]);
        (await db.Set<LateCusipPosition>().SingleAsync()).Reason.Should().Be(reason);
    }

    [Fact]
    public async Task Import_OffPriceCarry_OnlyClearsProspectively()
    {
        await Import([Leg(value: 5000)]);
        await Import([Leg(value: 0)], "b", report: new(2024, 6, 30));
        await using var db = fixture.CreateDbContext();
        var september = new DateOnly(2024, 9, 30);
        db.Add(
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = september,
                LiveCusip = Live,
                LivePrice = 100,
                LivePriceFilers = 3,
            }
        );
        await db.SaveChangesAsync();
        await Import([Leg()], "c", report: september);
        await Import([Leg(value: 0)], "d", report: new(2024, 12, 31));
        (
            await db.Set<LateCusipPosition>()
                .OrderBy(p => p.ReportDate)
                .Select(p => p.Reason)
                .ToListAsync()
        )
            .Should()
            .Equal(
                LatePositionReason.OffPrice,
                LatePositionReason.Carried,
                LatePositionReason.Fit,
                LatePositionReason.Untested
            );
    }

    [Fact]
    public async Task Recovery_ExistingFailureKeepsItsWarning_StaleResolutionCannotClearTheLink()
    {
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            "a",
            Cik,
            Report.AddDays(40),
            Report,
            HoldingsImportFailureReason.UnreadableSource,
            default
        );
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await failures.EnqueueLate(_issuer, "a", Cik, Report.AddDays(40), default);
            await tx.CommitAsync();
        }
        await failures.Resolve("a", default, DateTime.UtcNow.AddDays(-1));
        (await failures.GetWithheldBeyondRescans().SingleAsync())
            .Reason.Should()
            .Be(HoldingsImportFailureReason.UnreadableSource);
        (await failures.GetLateRecoveries().CountAsync()).Should().Be(1);
        await failures.Resolve("a", default);
        (await failures.GetLateRecoveries().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Audit_AppliedDecision_OnlyRequestsMissingLiveLeg()
    {
        var parts = new[] { Leg(value: 5000), Leg(Live) };
        await Import(parts);
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        var audit = new HoldingsArchiveCoverageService(
            Importer(),
            null,
            new ProcessedDataSetRepository(db),
            new InstitutionalHolderRepository(db),
            new InstitutionalHoldingRepository(db),
            failures,
            new HoldingsCusipRescanRepository(db),
            new HoldingsRealtimeReplaySignal(),
            NullLogger<HoldingsArchiveCoverageService>.Instance
        );
        using var source = Filing(parts);
        (await audit.Audit(source, Min, default)).Should().BeTrue("no replay batch is open");
        (await failures.GetAll().CountAsync()).Should().Be(0);
        await db.Set<InstitutionalHolding>().ExecuteDeleteAsync();
        (await audit.Audit(source, Min, default)).Should().BeTrue("no replay batch is open");
        (await failures.GetAll().SingleAsync())
            .Reason.Should()
            .Be(HoldingsImportFailureReason.MissingSourcePosition);
    }

    [Fact]
    public async Task Refresh_ArchiveBackfill_ReadsFullLegsAndResumesWithoutAnotherDownload()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new CusipArchiveFiling
            {
                Cusip = Old,
                AccessionNumber = "a",
                FilerCik = Cik,
                ReportDate = Report,
                FilingDate = Report.AddDays(40),
                PositionsRead = false,
                Shares = 10,
                FiledValue = 1,
            }
        );
        await db.SaveChangesAsync();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
            {
                var stream = new MemoryStream();
                using var source = Filing([Leg(), Leg(Live)]);
                using (var target = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var entry in source.Entries)
                    {
                        using var input = entry.Open();
                        using var outputStream = target.CreateEntry(entry.Name).Open();
                        input.CopyTo(outputStream);
                    }
                stream.Position = 0;
                return Task.FromResult<Stream>(stream);
            });
        var service = new LatePositionService(
            db,
            Importer(false),
            new HoldingsDataSetClient(edgar, NullLogger<HoldingsDataSetClient>.Instance),
            null,
            new HoldingsRealtimeReplaySignal(),
            NullLogger<LatePositionService>.Instance
        );
        await service.Refresh(Min.ToDateTime(TimeOnly.MinValue), default);
        await service.Refresh(Min.ToDateTime(TimeOnly.MinValue), default);
        await edgar.Received(1).DownloadStream(Arg.Any<string>());
        var old = await db.Set<LateCusipPosition>().SingleAsync(p => p.IsLate);
        old.Reason.Should().Be(LatePositionReason.Duplicate);
        old.RawShares.Should().Be(100);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("main")]
    [InlineData("fund")]
    [InlineData("preferred")]
    public async Task Import_ExcludedIdentity_DoesNotWithhold(string state)
    {
        await using var db = fixture.CreateDbContext();
        var security = await db.Set<EquitySecurity>().SingleAsync();
        if (state == "same")
            (await db.Set<EquityIssuerCusipAlias>().SingleAsync()).ProofKind =
                CusipHandoverProof.SameNumber;
        else if (state == "main")
            security.Cusip = Old;
        else if (state == "fund")
            security.SecurityType = EquitySecurityKind.ExchangeTradedFund;
        else
            security.RegistrationType = ListedSecurityType.PreferredShares;
        await db.SaveChangesAsync();
        await Import([Leg(value: 4000)]);
        (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(100);
        (await db.Set<LateCusipPosition>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Import_BetweenAuthoritativeDates_ReadyAndUntested()
    {
        await using var db = fixture.CreateDbContext();
        (await db.Set<LateCusipSeries>().SingleAsync()).ChainStartsOn = [Report.AddDays(1)];
        (await db.Set<CusipHandoverVerdict>().SingleAsync()).NextStartsOn = Report.AddDays(1);
        await db.SaveChangesAsync();
        await Import([Leg(value: 5000)]);
        var row = await db.Set<LateCusipPosition>().SingleAsync();
        row.Reason.Should().Be(LatePositionReason.Untested);
        row.LiveCusip.Should().BeNull();
        row.PublishedShares.Should().Be(100);
    }

    [Fact]
    public async Task Import_StalePrice_RequiresThreeOtherFilers()
    {
        await using var db = fixture.CreateDbContext();
        for (var index = 0; index < 3; index++)
            db.Add(
                new CusipArchiveFiling
                {
                    Cusip = Old,
                    FilerCik = $"90{index}",
                    AccessionNumber = $"prior-{index}",
                    ReportDate = new(2023, 12, 31),
                    FilingDate = new(2024, 2, 1),
                    PositionsRead = true,
                    Shares = 100,
                    FiledValue = 5000,
                }
            );
        await db.SaveChangesAsync();
        await Import([Leg(value: 5000)]);
        (await db.Set<LateCusipPosition>().AsNoTracking().SingleAsync())
            .Reason.Should()
            .Be(LatePositionReason.Stale);
        await db.Set<CusipArchiveFiling>().Where(f => f.FilerCik == "902").ExecuteDeleteAsync();
        await Import([Leg(value: 5000)]);
        (await db.Set<LateCusipPosition>().AsNoTracking().SingleAsync())
            .Reason.Should()
            .Be(LatePositionReason.OffPrice);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Import_PersistentVersionDrift_RetriesOnceWithoutClaimingAnIdentityConflict()
    {
        var attempts = 0;
        async Task Drift()
        {
            await using var db = fixture.CreateDbContext();
            await db.Set<LateCusipSeries>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(s => s.DecisionVersion, s => s.DecisionVersion + 1)
                );
            if (++attempts < 3)
                _probe.BeforeLock = Drift;
        }
        _probe.BeforeLock = Drift;
        var result = await Import([Leg()]);
        attempts.Should().Be(2);
        result.IsComplete.Should().BeFalse();
        result.ConflictedFilings.Should().BeEmpty();
        await using var read = fixture.CreateDbContext();
        (await read.Set<LateCusipPosition>().CountAsync()).Should().Be(0);
        (await read.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Import_FailureAfterJudgement_RollsBackTheEvidenceAndPosition()
    {
        _probe.FailInsert = true;
        var act = () => Import([Leg()]);
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("Simulated interruption");
        await using var db = fixture.CreateDbContext();
        (await db.Set<LateCusipPosition>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Recovery_PendingReplay_IsScopedUntilResolution()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.SweepWorkerName,
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.EnqueueRecovery("a", Cik, Report.AddDays(40), default);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await failures.EnqueueLate(_issuer, "a", Cik, Report.AddDays(40), default);
            await tx.CommitAsync();
        }
        var coverage = new HoldingsImportCoverage(
            failures,
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );
        (await coverage.GetIncompleteReason(Report, _issuer)).Should().Contain("being reconciled");
        (await coverage.GetIncompleteReason(Report, Guid.NewGuid())).Should().BeNull();
        (await coverage.GetIncompleteReason(Report)).Should().BeNull();
        await failures.Resolve("a", default);
        (await coverage.GetIncompleteReason(Report, _issuer)).Should().BeNull();
    }

    [Fact]
    public async Task Recovery_PendingRescan_DoesNotBlockTheCompanyTail()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new HoldingsCusipRescan
            {
                EquityIssuerId = _issuer,
                AffectedIssuerIds = [_issuer],
                Cusip = Old,
            }
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        var filed = Report.AddDays(40);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await failures.EnqueueLate(_issuer, "a", Cik, filed, default);
            await tx.CommitAsync();
        }
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(Cik, null, filed, null)
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "a",
                        Form = "13F-HR",
                        FilingDate = filed,
                        ReportDate = Report,
                    },
                }
            );
        var ingestion = Substitute.For<Realtime13FIngestionService>(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            Importer(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Realtime13FIngestionService>.Instance
        );
        ingestion
            .ReplayRecoveryTail(
                Arg.Any<IReadOnlyCollection<EdgarDailyIndexEntry>>(),
                Arg.Any<IReadOnlySet<string>>(),
                Min,
                Arg.Any<CancellationToken>()
            )
            .Returns(new RecoveryReplayResult(1, 1, 0, ["a"], true));
        await new HoldingsImportRecoveryService(
            failures,
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            NullLogger<HoldingsImportRecoveryService>.Instance
        ).Recover(Min, default);
        (await failures.GetLateRecoveries().CountAsync()).Should().Be(0);
        (await db.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task Refresh_RealtimeMergedPosition_ReadsTheOriginalAndWithdrawsTheWholeRow()
    {
        await Import([Leg(Live), Leg(value: 5000)], "b", "NEW HOLDINGS", enforce: false);
        await using var db = fixture.CreateDbContext();
        db.AddRange(
            new ProcessedFiling { AccessionNumber = "b" },
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = Report,
                NearestIsHeld = true,
            }
        );
        await db.SaveChangesAsync();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(Cik, null, Report, Report.AddDays(40))
            .Returns(
                new List<FilingData>
                {
                    new()
                    {
                        AccessionNumber = "b",
                        Form = "13F-HR/A",
                        FilingDate = Report.AddDays(40),
                        ReportDate = Report,
                    },
                    new()
                    {
                        AccessionNumber = "a",
                        Form = "13F-HR",
                        FilingDate = Report.AddDays(38),
                        ReportDate = Report,
                    },
                }
            );
        edgar.GetDocumentContent("a", Cik, Arg.Any<CancellationToken>()).Returns(Submission(false));
        edgar.GetDocumentContent("b", Cik, Arg.Any<CancellationToken>()).Returns(Submission(true));
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            Importer(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Realtime13FIngestionService>.Instance
        );
        var signal = new HoldingsRealtimeReplaySignal();
        var service = new LatePositionService(
            db,
            Importer(),
            null,
            ingestion,
            signal,
            NullLogger<LatePositionService>.Instance
        );
        await service.Refresh(Min.ToDateTime(TimeOnly.MinValue), default);
        await signal.WaitForRecoveryAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
        (await db.Set<HoldingsLateRecoveryFiling>().Select(f => f.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo(["a", "b"]);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
        (await db.Set<ProcessedFiling>().CountAsync()).Should().Be(1);
    }

    private static string Submission(bool addition)
    {
        var form = addition ? "13F-HR/A" : "13F-HR";
        var amendment = addition
            ? "<isAmendment>true</isAmendment><amendmentInfo><amendmentType>NEW HOLDINGS</amendmentType></amendmentInfo>"
            : "<isAmendment>false</isAmendment>";
        var old = addition
            ? $"""
                <infoTable><titleOfClass>COM</titleOfClass><cusip>{Old}</cusip><value>5000</value>
                <shrsOrPrnAmt><sshPrnamt>100</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt></infoTable>
                """
            : "";
        return $"""
            <SEC-DOCUMENT>
            <DOCUMENT>
            <TYPE>{form}
            <FILENAME>primary_doc.xml
            <TEXT><XML><edgarSubmission>
            <headerData><submissionType>{form}</submissionType><filerInfo>
            <filer><credentials><cik>{Cik}</cik></credentials></filer>
            <periodOfReport>03-31-2024</periodOfReport></filerInfo></headerData>
            <formData><coverPage>{amendment}<filingManager><name>Manager</name></filingManager>
            <reportType>13F HOLDINGS REPORT</reportType></coverPage>
            <summaryPage><tableEntryTotal>{(addition ? 2 : 1)}</tableEntryTotal>
            <tableValueTotal>{(addition ? 15000 : 10000)}</tableValueTotal></summaryPage>
            </formData></edgarSubmission></XML></TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>INFORMATION TABLE
            <FILENAME>infotable.xml
            <TEXT><XML><informationTable><infoTable><titleOfClass>COM</titleOfClass>
            <cusip>{Live}</cusip><value>10000</value>
            <shrsOrPrnAmt><sshPrnamt>100</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
            </infoTable>{old}</informationTable></XML></TEXT>
            </DOCUMENT>
            </SEC-DOCUMENT>
            """;
    }

    [Fact]
    public async Task Convergence_LatePresentationLabel_QueuesReplayInsteadOfRelabelling()
    {
        await Import([Leg(value: 5000)], enforce: false);
        await using var db = fixture.CreateDbContext();
        db.Add(
            new EquityListingCusipEvidence
            {
                EquityIssuerId = _issuer,
                ListedTicker = "ALT",
                Cusip = "000004100",
            }
        );
        await db.SaveChangesAsync();
        await db.Set<InstitutionalHolding>()
            .ExecuteUpdateAsync(set => set.SetProperty(h => h.ListedTicker, "CO"));
        await using var tx = await db.Database.BeginTransactionAsync();
        await HoldingLabelConvergenceService.ConvergeWithin(
            db,
            new EquityIssuerRepository(db),
            [_issuer],
            NullLogger.Instance,
            default,
            enforceLatePositions: true
        );
        await tx.CommitAsync();
        (await db.Set<InstitutionalHolding>().AsNoTracking().SingleAsync())
            .ListedTicker.Should()
            .Be("CO");
        (await db.Set<HoldingsLateRecoveryFiling>().SingleAsync()).AccessionNumber.Should().Be("a");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rescan_DuplicateOrWithheld_RequiresTheSurvivingLiveAmount(bool duplicate)
    {
        Parsed13FHolding[] parts = [Leg(value: duplicate ? 10000 : 5000), Leg(Live)];
        await Import(parts);
        await using var db = fixture.CreateDbContext();
        using var source = Filing(parts);
        var numbers = new HashSet<string> { Old, Live };
        var named = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            source,
            numbers,
            Min,
            default
        );
        var scan = new HoldingsCusipRescanService(
            null,
            new HoldingsReplayBatchRepository(db),
            null,
            null,
            null,
            new HoldingsImportFailureRepository(db),
            new InstitutionalHoldingRepository(db),
            new EquityIssuerRepository(db),
            null,
            null,
            NullLogger<HoldingsCusipRescanService>.Instance,
            Options.Create(new WorkerOptions { EnforceLateCusipPositions = true })
        );
        (await scan.WithoutSettledFilings(named, numbers, default)).Should().BeEmpty();
        await db.Set<InstitutionalHolding>().ExecuteDeleteAsync();
        (await scan.WithoutSettledFilings(named, numbers, default)).Should().ContainSingle();
    }

    [Fact]
    public async Task Import_ConfirmedSplit_AdjustsEachCountOnceAndReconcilesManagers()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer,
                EquityListingId = await db.Set<EquityListing>().Select(l => l.Id).SingleAsync(),
                EffectiveDate = new(2024, 3, 10),
                Numerator = 2,
                Denominator = 1,
                ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
                PriceSeriesTicker = "CO",
            }
        );
        await db.SaveChangesAsync();
        await Import([Leg(value: 6000, shares: 30), Leg(value: 14000, shares: 70)]);
        await Import([Leg(value: 14000, shares: 70), Leg(value: 6000, shares: 30)]);
        var row = await db.Set<InstitutionalHolding>().SingleAsync();
        row.Shares.Should().Be(200);
        row.ManagerEntries.Select(m => m.Shares).Should().BeEquivalentTo([60L, 140L]);
        var decision = await db.Set<LateCusipPosition>().SingleAsync();
        decision.RawShares.Should().Be(100);
        decision.PublishedShares.Should().Be(200);
        decision.SplitFactor.Should().Be(2);
    }

    [Fact]
    public async Task Merge_TransfersEvidenceAndCollapsesScopedLinksWithoutForgingANewStamp()
    {
        await Import([Leg(value: 5000)]);
        await using var db = fixture.CreateDbContext();
        var survivor = EquityIssuerSeed.Create(Ticker: "NEW", Name: "Survivor");
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "KYG017191142",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        db.AddRange(
            survivor,
            evidence,
            new HoldingsLateRecoveryFiling { EquityIssuerId = survivor.Id, AccessionNumber = "a" },
            new HoldingsLateRecoveryFiling { EquityIssuerId = _issuer, AccessionNumber = "a" }
        );
        await db.SaveChangesAsync();
        var result = await new EquityIssuerMergeManager(
            db,
            new EquityIssuerRepository(db),
            []
        ).Merge(
            new EquityIssuerMergeRequest
            {
                RetiredIssuerId = _issuer,
                SurvivingIssuerId = survivor.Id,
                EvidenceKind = "gleif-related-isin",
                EvidenceSourceRecordIds = [evidence.Id],
                MergedBy = "operator@example.org",
                Execute = true,
            }
        );
        result.Refusals.Should().BeEmpty();
        var leg = await db.Set<LateCusipPosition>().AsNoTracking().SingleAsync();
        leg.EquityIssuerId.Should().Be(survivor.Id);
        leg.SeriesId.Should().Be(_series);
        leg.DecisionVersion.Should().Be(1);
        (await db.Set<HoldingsLateRecoveryFiling>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(survivor.Id);
    }

    [Fact]
    public async Task Reconcile_BreachWhileRecoveryIsPending_WithdrawsWithoutPostponingAgain()
    {
        await Import([Leg(), Leg(Live, 12000, 120)]);
        await using var db = fixture.CreateDbContext();
        var failures = new HoldingsImportFailureRepository(db);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await failures.EnqueueLate(_issuer, "a", Cik, Report.AddDays(40), default);
            await tx.CommitAsync();
        }
        db.Add(
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = Report,
                NearestIsHeld = true,
            }
        );
        await db.Set<LateCusipSeries>()
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DecisionVersion, 2L));
        await db.SaveChangesAsync();

        await Worker(db).Reconcile(default);

        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        var attempt = (await failures.GetAll().AsNoTracking().SingleAsync()).LastAttemptAt;
        await Worker(db).Reconcile(default);
        (await failures.GetAll().AsNoTracking().SingleAsync()).LastAttemptAt.Should().Be(attempt);
        (await failures.GetLateRecoveries().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Realtime_AllWithheldOriginal_CompletesWithoutAnEmptyImportFailure()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = Report,
                NearestIsHeld = true,
            }
        );
        await db.SaveChangesAsync();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDocumentContent("a", Cik, Arg.Any<CancellationToken>())
            .Returns(Submission(false).Replace(Live, Old, StringComparison.Ordinal));
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            Importer(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Realtime13FIngestionService>.Instance
        );
        var count = await ingestion.IngestSpecificFilings(
            [
                new EdgarDailyIndexEntry
                {
                    AccessionNumber = "a",
                    Cik = Cik,
                    DateFiled = Report.AddDays(40),
                    FormType = "13F-HR",
                },
            ],
            Min,
            default
        );
        count.Should().Be(1);
        (await db.Set<ProcessedFiling>().SingleAsync()).AccessionNumber.Should().Be("a");
        (await db.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await db.Set<LateCusipPosition>().SingleAsync())
            .Reason.Should()
            .Be(LatePositionReason.Held);
    }

    private sealed class Probe : DbCommandInterceptor
    {
        public int Count;
        public bool FailInsert;
        public Func<Task> BeforeLock;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData data,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            if (FailInsert && command.CommandText.Contains("INSERT INTO \"InstitutionalHolding\""))
                throw new InvalidOperationException("Simulated interruption");
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData data,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            if (FailInsert && command.CommandText.Contains("INSERT INTO \"InstitutionalHolding\""))
                throw new InvalidOperationException("Simulated interruption");
            if (BeforeLock != null && command.CommandText.Contains("FOR NO KEY UPDATE"))
            {
                var act = BeforeLock;
                BeforeLock = null;
                await act();
            }
            return result;
        }
    }
}
