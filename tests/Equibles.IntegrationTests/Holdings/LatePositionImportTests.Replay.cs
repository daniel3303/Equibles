using System.IO.Compression;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

public partial class LatePositionImportTests
{
    private const string Other = "000004100";
    private const string Former = "000003100";
    private Guid _other;

    private async Task OtherIssuer(EquiblesFinancialDbContext db)
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "OTHER", Name: "Other", Cusip: Other);
        _other = issuer.Id;
        var series = Series();
        series.EquityIssuerId = _other;
        series.Cusip = Former;
        series.ChainCusips = [Other];
        db.AddRange(
            issuer,
            series,
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = _other,
                Cusip = Former,
                LastSettledOn = Last,
                ProofKind = CusipHandoverProof.OwnRecord,
            },
            new CusipHandoverVerdict
            {
                EquityIssuerId = _other,
                Cusip = Former,
                ListedTicker = "PREV",
                Verdict = CusipHandoverOutcome.Proven,
                ProofKind = CusipHandoverProof.OwnRecord,
                LastSettledOn = Last,
                NextCusip = Other,
                NextStartsOn = Last.AddDays(1),
            }
        );
        await db.SaveChangesAsync();
    }

    private async Task Hold(EquiblesFinancialDbContext db)
    {
        db.Add(
            new LateCusipQuarter
            {
                SeriesId = _series,
                ReportDate = Report,
                NearestIsHeld = true,
            }
        );
        await db.Set<LateCusipSeries>()
            .Where(s => s.Id == _series)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DecisionVersion, 2L));
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Replay_AdditionReplacesOneIssuer_RecoversOtherLiveLeg(
        bool reversed,
        bool twice
    )
    {
        await using var db = fixture.CreateDbContext();
        await OtherIssuer(db);
        var original = new[] { Leg(Former), Leg(Old), Leg(Live, 12000, 120) };
        if (reversed)
            Array.Reverse(original);
        await Import(original);
        if (twice)
            await Import([Leg(Former, 17000, 170)], "b", "NEW HOLDINGS");
        await Import([Leg(Other, 18000, 180)], "c", "NEW HOLDINGS");
        await Hold(db);
        await Worker(db).Reconcile(default);
        (await db.Set<InstitutionalHolding>().CountAsync(h => h.EquityIssuerId == _issuer))
            .Should()
            .Be(0);
        for (var pass = 0; pass < 2; pass++)
        {
            if (reversed)
                await Import([Leg(Other, 18000, 180)], "c", "NEW HOLDINGS");
            await Import(original);
            if (twice)
                await Import([Leg(Former, 17000, 170)], "b", "NEW HOLDINGS");
            await AssertHolding(db, _issuer, "a", Live, 120);
            await AssertHolding(db, _other, "c", Other, 180);
        }
        await Import([Leg(Old)], "d", "RESTATEMENT");
        await Import(original);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    private static async Task AssertHolding(
        EquiblesFinancialDbContext db,
        Guid issuer,
        string accession,
        string cusip,
        long count
    )
    {
        var h = await db.Set<InstitutionalHolding>()
            .AsNoTracking()
            .SingleAsync(row => row.EquityIssuerId == issuer && row.ReportDate == Report);
        (h.AccessionNumber, h.Cusip, h.Shares).Should().Be((accession, cusip, count));
        h.ManagerEntries.Sum(m => m.Shares).Should().Be(count);
        var rollup = await db.Set<InstitutionalFiling>()
            .AsNoTracking()
            .SingleAsync(f => f.AccessionNumber == accession);
        (rollup.PositionCount, rollup.TotalValue).Should().Be((1, count * 100));
    }

    [Theory]
    [InlineData("held", false)]
    [InlineData("off price", false)]
    [InlineData("pending", false)]
    [InlineData("held", true)]
    [InlineData("off price", true)]
    [InlineData("pending", true)]
    public async Task Replay_WithheldAddition_CannotOwnTheBaseKey(string state, bool additionFirst)
    {
        await using var db = fixture.CreateDbContext();
        if (state == "held")
            await Hold(db);
        if (state == "pending")
            await db.Set<LateCusipSeries>().ExecuteDeleteAsync();
        for (var pass = 0; pass < 2; pass++)
        {
            if (additionFirst)
                await Import([Leg(value: 5000)], "b", "NEW HOLDINGS");
            await Import([Leg(Live)]);
            await AssertHolding(db, _issuer, "a", Live, 100);
            await Import([Leg(value: 5000)], "b", "NEW HOLDINGS");
            await AssertHolding(db, _issuer, "a", Live, 100);
        }
        await Import([Leg(value: 5000)], "c", "RESTATEMENT");
        await Import([Leg(Live)]);
        (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
        (await db.Set<InstitutionalFiling>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Replay_WithdrawnAddition_RestoresTheEarlierLiveKeyFromItsSource()
    {
        await using var db = fixture.CreateDbContext();
        await Import([Leg(Live)]);
        await Import([Leg(Old, 15000, 150)], "b", "NEW HOLDINGS");
        await AssertHolding(db, _issuer, "b", Old, 150);
        await Hold(db);
        await Worker(db).Reconcile(default);
        (await db.Set<HoldingsLateRecoveryFiling>().Select(f => f.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo(["a", "b"]);
        await Import([Leg(Live)]);
        await Import([Leg(Old, 15000, 150)], "b", "NEW HOLDINGS");
        await AssertHolding(db, _issuer, "a", Live, 100);
    }

    [Fact]
    public async Task Record_WithheldAddition_LeavesEarlierEvidenceActive()
    {
        await using var db = fixture.CreateDbContext();
        using var prior = Filing([Leg(Live)]);
        using var addition = Filing([Leg(value: 5000)], "b", "NEW HOLDINGS");
        await Importer(false).RecordLate(prior, new HashSet<string> { "a" }, Min, default);
        await Importer(false).RecordLate(addition, new HashSet<string> { "b" }, Min, default);
        (await db.Set<LateCusipPosition>().SingleAsync(p => p.AccessionNumber == "a"))
            .SupersededBy.Should()
            .BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_CorruptOldCount_NeverQualifiesByRepairOrMissingPrice(bool benchmark)
    {
        await using var db = fixture.CreateDbContext();
        await OtherIssuer(db);
        if (!benchmark)
            await db.Set<CusipArchiveFiling>().ExecuteDeleteAsync();
        var parts = Enumerable
            .Range(1, 4)
            .Select(i => Leg(Other, 1000 * i, 1000 * i))
            .Append(Leg(Old, 12000, 12000))
            .ToArray();
        await Import(parts);
        var old = await db.Set<LateCusipPosition>().SingleAsync(p => p.IsLate);
        old.Reason.Should().Be(LatePositionReason.Pending);
        old.RawShares.Should().Be(12000);
        old.PublishedShares.Should().Be(0);
        (await db.Set<InstitutionalHolding>().SingleAsync()).Shares.Should().Be(100);
    }

    [Theory]
    [InlineData("duplicate", false)]
    [InlineData("duplicate", true)]
    [InlineData("swapped", false)]
    [InlineData("swapped", true)]
    [InlineData("zero", false)]
    [InlineData("zero", true)]
    public async Task Import_CompanionStillGetsOrdinaryShareRepairs(string shape, bool recording)
    {
        await using var db = fixture.CreateDbContext();
        await OtherIssuer(db);
        await db.Set<CusipArchiveFiling>().ExecuteDeleteAsync();
        Parsed13FHolding Broken(string number)
        {
            var part = shape switch
            {
                "zero" => Leg(number, 12000, 0),
                "swapped" => Leg(number, 120, 12000),
                _ => Leg(number, 12000, 12000),
            };
            part.VotingAuthSole = 120;
            return part;
        }
        Parsed13FHolding[] parts =
        [
            Broken(Old),
            Broken(Live),
            Broken(Other),
            Broken(Other),
            Broken(Other),
        ];
        for (var pass = 0; pass < 2; pass++)
        {
            Array.Reverse(parts);
            if (recording)
            {
                using var archive = Filing(parts);
                await Importer(false)
                    .RecordLate(archive, new HashSet<string> { "a" }, Min, default);
            }
            else
                await Import(parts);
        }
        var old = await db.Set<LateCusipPosition>().SingleAsync(p => p.Cusip == Old);
        old.PublishedShares.Should().Be(0);
        old.Reason.Should().NotBe(LatePositionReason.Untested);
        var live = await db.Set<LateCusipPosition>().SingleAsync(p => p.Cusip == Live);
        live.RawShares.Should().Be(shape == "zero" ? 0 : 12000);
        live.PublishedShares.Should().Be(120);
        live.PublishedFiledValue.Should().Be(12000);
        if (!recording)
        {
            var holdings = await db.Set<InstitutionalHolding>().ToListAsync();
            holdings.Single(h => h.Cusip == Live).Shares.Should().Be(120);
            holdings.Single(h => h.Cusip == Other).Shares.Should().Be(360);
            holdings.Sum(h => h.ManagerEntries.Sum(m => m.Shares)).Should().Be(480);
            (await db.Set<InstitutionalFiling>().SingleAsync()).TotalValue.Should().Be(48000);
            await CheckCoverage(db, parts);
        }
        else
            (await db.Set<InstitutionalHolding>().CountAsync()).Should().Be(0);
    }

    private async Task CheckCoverage(EquiblesFinancialDbContext db, Parsed13FHolding[] parts)
    {
        var failures = new HoldingsImportFailureRepository(db);
        var holdings = new InstitutionalHoldingRepository(db);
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
            failures,
            holdings,
            new EquityIssuerRepository(db),
            null,
            null,
            NullLogger<HoldingsCusipRescanService>.Instance,
            Options.Create(new WorkerOptions { EnforceLateCusipPositions = true })
        );
        (await scan.WithoutSettledFilings(named, numbers, default)).Should().BeEmpty();
        var audit = new HoldingsArchiveCoverageService(
            Importer(),
            null,
            new ProcessedDataSetRepository(db),
            new InstitutionalHolderRepository(db),
            holdings,
            failures,
            new HoldingsCusipRescanRepository(db),
            new HoldingsRealtimeReplaySignal(),
            NullLogger<HoldingsArchiveCoverageService>.Instance
        );
        (await audit.Audit(source, Min, default)).Should().BeTrue("no replay batch is open");
        (await failures.GetAll().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_CompanionStraddlesSplit_OnlyTheLiveCountIsRebased(bool recording)
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer,
                EquityListingId = await db.Set<EquityListing>().Select(l => l.Id).SingleAsync(),
                EffectiveDate = Report.AddDays(10),
                Numerator = 2m,
                Denominator = 1m,
                ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
                PriceSeriesTicker = "CO",
                Source = StockSplitSource.External,
                PriceAdjustmentAppliedTime = DateTime.UtcNow,
            }
        );
        for (var index = 0; index < 3; index++)
        {
            var holder = new InstitutionalHolder { Cik = $"30{index}", Name = "Filer" };
            db.AddRange(
                holder,
                new InstitutionalHolding
                {
                    EquityIssuerId = _issuer,
                    InstitutionalHolderId = holder.Id,
                    AccessionNumber = $"control-{index}",
                    Cusip = Live,
                    ReportDate = Report,
                    FilingDate = Report.AddDays(2),
                    Value = 20000,
                    FiledValue = 20000,
                    Shares = 100,
                }
            );
        }
        await db.SaveChangesAsync();
        Parsed13FHolding[] parts = [Leg(Old, 5000, 100), Leg(Live, 24000, 240)];
        if (recording)
        {
            using var archive = Filing(parts);
            await Importer(false).RecordLate(archive, new HashSet<string> { "a" }, Min, default);
        }
        else
            await Import(parts);
        var live = await db.Set<LateCusipPosition>().SingleAsync(p => p.Cusip == Live);
        live.RawShares.Should().Be(240);
        live.PublishedShares.Should().Be(120);
        (await db.Set<LateCusipPosition>().SingleAsync(p => p.Cusip == Old))
            .Reason.Should()
            .Be(LatePositionReason.OffPrice);
        if (!recording)
        {
            var holding = await db.Set<InstitutionalHolding>()
                .SingleAsync(h => h.AccessionNumber == "a");
            holding.Shares.Should().Be(120);
            holding.ManagerEntries.Single().Shares.Should().Be(120);
            await CheckCoverage(db, parts);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task Import_ThousandsOnBothLegs_UsesOneBasis(
        bool corroborated,
        bool recording,
        bool conflict
    )
    {
        await using var db = fixture.CreateDbContext();
        await OtherIssuer(db);
        var old = Leg(Old, 50, 500);
        var live = Leg(Live, 50, 500);
        if (conflict)
            old.InvestmentDiscretion = "DFND";
        Parsed13FHolding[] parts = corroborated ? [live, Leg(Other, 50, 500), old] : [live, old];
        for (var pass = 0; pass < 2; pass++)
        {
            Array.Reverse(parts);
            if (recording)
            {
                using var archive = Filing(parts);
                await Importer(false)
                    .RecordLate(archive, new HashSet<string> { "a" }, Min, default);
            }
            else
                await Import(parts);
            await Worker(db, !recording).Reconcile(default);
        }
        var rows = await db.Set<LateCusipPosition>()
            .AsNoTracking()
            .Where(p => p.EquityIssuerId == _issuer)
            .ToListAsync();
        var retired = rows.Single(p => p.Cusip == Old);
        retired
            .Reason.Should()
            .Be(conflict ? LatePositionReason.Fit : LatePositionReason.Duplicate);
        rows.Should().OnlyContain(p => p.RawValue == 50 && p.RawShares == 500);
        rows.Sum(p => p.PublishedShares).Should().Be(conflict ? 1000 : 500);
        rows.Single(p => p.Cusip == Live)
            .PublishedFiledValue.Should()
            .Be(corroborated ? 50000L : null);
        (await db.Set<HoldingsLateRecoveryFiling>().CountAsync()).Should().Be(0);
        if (recording)
            return;
        var h = await db.Set<InstitutionalHolding>()
            .SingleAsync(row => row.EquityIssuerId == _issuer);
        h.Shares.Should().Be(conflict ? 1000 : 500);
        h.ManagerEntries.Sum(m => m.Shares).Should().Be(h.Shares);
        h.FiledValue.Should().Be(corroborated ? h.Shares * 100 : null);
        h.Value.Should().Be(h.Shares * 100);
        await CheckCoverage(db, parts);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("empty")]
    [InlineData("archive")]
    public async Task Refresh_BadSource_DoesNotStarveOtherBooksOrKnownBreaches(string failure)
    {
        await using var db = fixture.CreateDbContext();
        await OtherIssuer(db);
        await Import([Leg()]);
        await Hold(db);
        var edgar = Substitute.For<ISecEdgarClient>();
        var restored = false;
        var filed = Report.AddDays(40);
        var attempts = new List<string>();
        for (var index = 0; index <= 10; index++)
        {
            var cik = (600 + index).ToString();
            var accession = $"filing-{index:00}";
            var holder = new InstitutionalHolder { Cik = cik, Name = "Filer " + cik };
            db.AddRange(
                holder,
                new ProcessedFiling { AccessionNumber = accession },
                new InstitutionalHolding
                {
                    EquityIssuerId = _other,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = Report,
                    FilingDate = filed,
                    FilingType = FilingType.Form13F,
                    ShareType = ShareType.Shares,
                    Cusip = Other,
                    AccessionNumber = accession,
                    Shares = 100,
                }
            );
            edgar
                .GetCompanyFilings(cik, null, Report, filed)
                .Returns(_ =>
                {
                    attempts.Add(cik);
                    if (!restored && cik != "610" && failure == "empty")
                        return new List<FilingData>();
                    return new List<FilingData>
                    {
                        new()
                        {
                            AccessionNumber = accession,
                            FilingDate = filed,
                            Form = "13F-HR",
                            ReportDate = Report,
                        },
                    };
                });
            edgar
                .GetDocumentContent(accession, cik, Arg.Any<CancellationToken>())
                .Returns(_ =>
                    !restored && cik != "610" && failure == "unreadable"
                        ? Task.FromException<string>(new InvalidDataException("Incomplete filing"))
                        : Task.FromResult(
                            Submission(false)
                                .Replace("<cik>123</cik>", $"<cik>{cik}</cik>")
                                .Replace(Live, Other)
                        )
                );
        }
        if (failure == "archive")
        {
            db.Add(
                new CusipArchiveFiling
                {
                    Cusip = Former,
                    FilerCik = "700",
                    ReportDate = Report,
                    FilingDate = filed,
                    AccessionNumber = "archive",
                    Shares = 100,
                    PositionsRead = true,
                }
            );
            edgar
                .DownloadStream(Arg.Any<string>())
                .Returns(_ =>
                {
                    if (!restored)
                        return Task.FromException<Stream>(
                            new InvalidDataException("Incomplete archive")
                        );
                    var stream = new MemoryStream();
                    using var source = Filing([Leg(Former)], "archive", cik: "700");
                    using (
                        var target = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true)
                    )
                        foreach (var entry in source.Entries)
                        {
                            using var input = entry.Open();
                            using var destination = target.CreateEntry(entry.Name).Open();
                            input.CopyTo(destination);
                        }
                    stream.Position = 0;
                    return Task.FromResult<Stream>(stream);
                });
        }
        await db.SaveChangesAsync();
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            Importer(),
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Realtime13FIngestionService>.Instance
        );
        var service = new LatePositionService(
            db,
            Importer(),
            new HoldingsDataSetClient(edgar, NullLogger<HoldingsDataSetClient>.Instance),
            ingestion,
            new HoldingsRealtimeReplaySignal(),
            NullLogger<LatePositionService>.Instance
        );

        async Task Pass() => await service.Refresh(Min.ToDateTime(TimeOnly.MinValue), default);
        await Pass();
        (await db.Set<InstitutionalHolding>().CountAsync(h => h.EquityIssuerId == _issuer))
            .Should()
            .Be(0);
        (await db.Set<HoldingsLateRecoveryFiling>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(_issuer);
        await Pass();
        (await db.Set<LateCusipPosition>().AnyAsync(p => p.FilerCik == "610")).Should().BeTrue();
        (await db.Set<ProcessedFiling>().CountAsync()).Should().Be(11);
        (await db.Set<InstitutionalHolding>().CountAsync(h => h.EquityIssuerId == _other))
            .Should()
            .Be(11);
        if (failure != "archive")
        {
            attempts.Count(cik => cik == "600").Should().Be(1);
            (await db.Set<LateCusipPosition>().AnyAsync(p => p.FilerCik == "600"))
                .Should()
                .BeFalse();
        }
        restored = true;
        await Pass();
        var retried = failure == "archive" ? "700" : "600";
        (await db.Set<LateCusipPosition>().AnyAsync(p => p.FilerCik == retried)).Should().BeTrue();
        (await db.Set<ProcessedFiling>().CountAsync()).Should().Be(11);
    }

    [Fact]
    public async Task Refresh_CancelledSource_PropagatesCancellation()
    {
        await using var db = fixture.CreateDbContext();
        db.Add(
            new CusipArchiveFiling
            {
                Cusip = Old,
                FilerCik = Cik,
                ReportDate = Report,
                FilingDate = Report.AddDays(40),
                AccessionNumber = "archive",
                Shares = 100,
                PositionsRead = true,
            }
        );
        await db.SaveChangesAsync();
        using var cancel = new CancellationTokenSource();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
            {
                cancel.Cancel();
                return Task.FromCanceled<Stream>(cancel.Token);
            });
        var service = new LatePositionService(
            db,
            Importer(false),
            new HoldingsDataSetClient(edgar, NullLogger<HoldingsDataSetClient>.Instance),
            null,
            new HoldingsRealtimeReplaySignal(),
            NullLogger<LatePositionService>.Instance
        );
        var act = () => service.Refresh(Min.ToDateTime(TimeOnly.MinValue), cancel.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await db.Set<LateCusipPosition>().CountAsync()).Should().Be(0);
    }
}
