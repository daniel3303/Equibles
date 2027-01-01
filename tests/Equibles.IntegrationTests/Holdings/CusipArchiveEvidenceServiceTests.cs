using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class CusipArchiveEvidenceServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string First = "2023q1_form13f.zip";
    private const string Second = "2023q2_form13f.zip";
    private const string Ninth = "2023q4_form13f.zip";
    private const string SummerOf2024 = "01jun2024-31aug2024_form13f.zip";
    private const string LastOf2024 = "01sep2024-30nov2024_form13f.zip";
    private const string Old = "000001100";
    private const string Next = "000009100";
    private const string Later = "000004100";
    private static readonly DateOnly WindowEnd = new(2023, 9, 30);
    private static readonly DateOnly FourthEnd = new(2023, 12, 31);
    private static readonly DateOnly SeventhEnd = new(2024, 9, 30);
    private static readonly DateTime Oldest = new(2021, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private Guid _issuerId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        // The archives before the two below name nobody.
        _edgar.DownloadStream(default).ReturnsForAnyArgs(_ => Archive([], []));
        Serve(
            First,
            [
                ("a-1", "0000123", "01-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("a-2", "0000123", "15-FEB-2023", "31-DEC-2022", "13F-HR/A"),
                ("b-1", "0000456", "02-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("c-1", "0000789", "03-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("d-1", "0000789", "03-FEB-2023", "31-MAR-2022", "13F-HR/A"),
                ("e-1", "0000789", "03-FEB-2023", "31-DEC-2021", "13F-HR/A"),
                ("e-2", "0000456", "03-FEB-2023", "31-DEC-2021", "13F-HR/A"),
            ],
            [
                ("a-1", Old, "COM", "", 100),
                ("a-1", Old, "COM", "", 50),
                ("a-2", Old, "COM", "", 170),
                ("b-1", Old, "CALL", "Call", 900),
                ("c-1", Next, "COM NEW", "", 60),
                ("c-1", "OTHER", "COM", "", 5),
                ("d-1", Next, "COM NEW", "", 40),
                ("e-1", Next, "COM NEW", "", 30),
                ("e-2", Old, "COM", "", 20),
            ]
        );
        Serve(
            Second,
            [
                ("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
                ("c-2", "0000789", "03-MAY-2023", "31-DEC-2022", "13F-HR/A"),
            ],
            [
                ("a-3", Old, "COM", "", 10),
                ("a-3", Next, "COM", "", 160),
                ("a-3", Later, "CL B", "", 7),
                ("c-2", Next, "COM NEW", "", 61),
            ]
        );

        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        _issuerId = issuer.Id;
        await using var context = fixture.CreateDbContext();
        context.Add(issuer);
        context.AddRange(
            Processed(First),
            Processed(Second),
            Candidate(Old, new DateOnly(2022, 12, 31), Next)
        );
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Read_StoresEveryFilingOfTheNumberAndTheNextOnesInsideTheWindowOnly()
    {
        (await Read()).Should().Be(false, "no archive is left");

        (await Filings())
            .Select(row => (row.Cusip, row.AccessionNumber, row.FilerCik, row.Shares))
            .Should()
            .BeEquivalentTo([
                (Old, "a-1", "123", 150L),
                (Old, "a-2", "123", 170L),
                (Old, "b-1", "456", (long?)null),
                (Old, "a-3", "123", 10L),
                (Next, "c-1", "789", 60L),
                (Next, "c-2", "789", 61L),
                (Old, "e-2", "456", 20L),
                (Next, "d-1", "789", 40L),
                (Next, "a-3", "123", 160L),
            ]);
        var rows = (await Filings())
            .Where(row => row.AccessionNumber != "a-3")
            .ToDictionary(row => row.AccessionNumber);
        rows["a-1"].IsAmendment.Should().BeFalse();
        rows["a-2"].IsAmendment.Should().BeTrue();
        rows["a-2"].FilingDate.Should().Be(new DateOnly(2023, 2, 15));
        rows["a-2"].ReportDate.Should().Be(new DateOnly(2022, 12, 31));
        rows["b-1"].PositionsRead.Should().BeTrue("the filing is read; it holds options only");
        rows["c-1"].TitleOfClass.Should().Be("COM NEW");
    }

    [Fact]
    public async Task Read_SumsTheFiledValueOverTheRowsOfTheSharesHeldOutright()
    {
        Serve(
            Second,
            [
                ("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
                ("b-3", "0000456", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
            ],
            [
                $"a-3\t{Old}\tCOM\tSH\t\t10\t1200",
                $"a-3\t{Old}\tCOM\tSH\t\t30\t3700",
                $"a-3\t{Old}\tPUT\tSH\tPut\t50\t6000",
                $"a-3\t{Old}\tCALL\tSH\tCall\t70\t8000",
                $"a-3\t{Old}\tNOTE\tPRN\t\t90\t9000",
                $"b-3\t{Old}\tCALL\tSH\tCall\t70\t8000",
                $"b-3\t{Old}\tNOTE\tPRN\t\t90\t9000",
            ]
        );

        await Read();

        (await Filings())
            .Where(row => row.AccessionNumber is "a-3" or "b-3")
            .Select(row => (row.AccessionNumber, row.Shares, row.FiledValue, row.PositionsRead))
            .Should()
            .BeEquivalentTo([("a-3", 40L, 4900L, true), ("b-3", (long?)null, (long?)null, true)]);
    }

    // The archive states a value of 5000 for every row, and a share count that repeats it is odd.
    [Fact]
    public async Task Read_OneNumberOfAFilingIsNotStatedPlainly_LeavesTheOtherRead()
    {
        Serve(
            Second,
            [("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR")],
            [("a-3", Old, "COM", "", 5000), ("a-3", Next, "COM", "", 160)]
        );

        await Read();

        (await Filings())
            .Where(row => row.AccessionNumber == "a-3")
            .Select(row => (row.Cusip, row.PositionsRead))
            .Should()
            .BeEquivalentTo([(Old, false), (Next, true)]);
    }

    [Fact]
    public async Task Read_MoreArchivesThanAPassTakes_GoesOnAndEndsTheNextNumberWithTheWindow()
    {
        // The window of a handover before 31 December 2022 ends on 30 September 2023.
        Serve(
            Ninth,
            [
                ("f-1", "0000789", "04-NOV-2023", "30-SEP-2023", "13F-HR"),
                ("g-1", "0000789", "05-NOV-2023", "31-DEC-2023", "13F-HR"),
            ],
            [("f-1", Next, "COM NEW", "", 70), ("g-1", Next, "COM NEW", "", 80)]
        );
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Processed(Ninth));
            await context.SaveChangesAsync();
        }

        (await Read()).Should().Be(true, "the ninth archive is left");
        (await Read()).Should().Be(false);

        (await Filings()).Should().ContainSingle(row => row.AccessionNumber == "f-1");
        (await Filings()).Should().NotContain(row => row.AccessionNumber == "g-1");
    }

    [Fact]
    public async Task Read_QueuesNoImportAndNoRescan()
    {
        await Read();

        await using var context = fixture.CreateDbContext();
        (await context.Set<HoldingsCusipRescan>().CountAsync()).Should().Be(0);
        (await context.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await context.Set<ProcessedDataSet>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Read_SecondRun_DownloadsAndStoresNothing()
    {
        await Read();
        var before = await Filings();
        _edgar.ClearReceivedCalls();

        (await Read()).Should().Be(false);

        (await Filings()).Should().BeEquivalentTo(before);
        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
    }

    [Fact]
    public async Task Read_NewCandidate_ReadsTheArchivesForItAlone()
    {
        await Read();
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Candidate(Later, new DateOnly(2023, 6, 30)));
            // Would come back if the older number were read again.
            await context
                .Set<CusipArchiveFiling>()
                .Where(row => row.AccessionNumber == "a-1")
                .ExecuteDeleteAsync();
            await context.SaveChangesAsync();
        }

        await Read();

        var rows = await Filings();
        rows.Should().ContainSingle(row => row.Cusip == Later).Which.Shares.Should().Be(7);
        rows.Should().NotContain(row => row.AccessionNumber == "a-1");
    }

    [Fact]
    public async Task Read_ArchiveUnavailable_KeepsTheEarlierOneAndGoesOnFromThere()
    {
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(Second)))
            .Returns<Task<Stream>>(_ => throw new IOException("unavailable"));

        await Read();
        (await Filings()).Should().HaveCount(6);

        Serve(
            Second,
            [("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR")],
            [("a-3", Old, "COM", "", 10)]
        );
        _edgar.ClearReceivedCalls();
        await Read();

        (await Filings()).Should().HaveCount(7);
        await _edgar.ReceivedWithAnyArgs(1).DownloadStream(default);
    }

    [Fact]
    public async Task Read_ProgressCannotBeSaved_LeavesNoneForALaterSave()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(new FailedArchiveProgressSave { At = 1 })
        );

        await Read(context);
        await context.SaveChangesAsync();

        (await Filings()).Should().BeEmpty();
        (await context.Set<CusipArchiveRead>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Read_NoOpenCandidate_AsksForNothing()
    {
        await using (var context = fixture.CreateDbContext())
            await context
                .Set<CusipHandoverCandidate>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsNotCommon, true));

        (await Read()).Should().BeNull();

        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
    }

    // The window ends on 30 September 2023, the third quarter-end after the change.
    [Fact]
    public async Task Read_OldNumberReportedAfterTheWindow_StoresTheNextOneAtThoseQuarterEndsOnly()
    {
        await SeedLateReports();
        await ReadAll();

        (await Reads())
            .Where(row => row.Cusip == Next && row.ReportDate > WindowEnd)
            .Select(row => (row.ReportDate, row.ReadThrough))
            .Should()
            .BeEquivalentTo([
                ((DateOnly?)FourthEnd, new DateOnly(2024, 11, 30)),
                ((DateOnly?)SeventhEnd, new DateOnly(2024, 11, 30)),
            ]);
        (await Filings())
            .Where(row => row.Cusip == Next && row.ReportDate > WindowEnd)
            .GroupBy(row => row.ReportDate)
            .Select(quarter => (quarter.Key, quarter.Count()))
            .Should()
            .BeEquivalentTo([(FourthEnd, 6), (SeventhEnd, 6)]);
    }

    // The next number is replaced after the window, so the candidate is not compared with the later one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_NextNumberIsReplacedAfterTheWindow_ReadsTheOneInUseAtTheLateQuarterEnd(
        bool readWhole
    )
    {
        await SeedLateReports();
        await using (var context = fixture.CreateDbContext())
        {
            var candidate = await context.Set<CusipHandoverCandidate>().SingleAsync();
            candidate.RuleVersion = UnrecordedCusipRule.Version;
            candidate.ChainCusips = [Next, Later];
            candidate.ChainStartsOn = [new(2022, 12, 2), new(2024, 7, 1)];
            if (readWhole)
                context.Add(Candidate(Later, new DateOnly(2024, 12, 31)));
            await context.SaveChangesAsync();
        }

        await ReadAll();

        (await Reads())
            .Where(row => row.Cusip == Later)
            .Select(row => row.ReportDate)
            .Should()
            .Equal((DateOnly?)(readWhole ? null : SeventhEnd));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_VersionOneCandidate_ReadsWholeAndComparedNumbersOnly(bool staleChain)
    {
        await SeedLateReports();
        await using (var context = fixture.CreateDbContext())
        {
            var candidate = await context.Set<CusipHandoverCandidate>().SingleAsync();
            candidate.RuleVersion = 1;
            candidate.ChainCusips = staleChain ? [Next, Later] : null;
            candidate.ChainStartsOn = staleChain ? [new(2022, 12, 2), new(2024, 7, 1)] : null;
            await context.SaveChangesAsync();
        }

        await ReadAll();

        var reads = await Reads();
        reads.Should().Contain(row => row.Cusip == Old && row.ReportDate == null);
        reads.Should().Contain(row => row.Cusip == Next && row.ReportDate == SeventhEnd);
        reads.Should().NotContain(row => row.Cusip == Later);
    }

    [Theory]
    [InlineData("downgraded")]
    [InlineData("now main")]
    public async Task Read_PreviouslyCoveredCandidate_UsesOnlyTheOrdinaryComparisons(string change)
    {
        await SeedLateReports();
        await using (var context = fixture.CreateDbContext())
        {
            var candidate = await context.Set<CusipHandoverCandidate>().SingleAsync();
            var series = Watched(isActive: true, isConverted: false);
            candidate.RuleVersion = UnrecordedCusipRule.Version;
            candidate.ChainCusips = series.ChainCusips;
            candidate.ChainStartsOn = series.ChainStartsOn;
            context.Add(series);
            await context.SaveChangesAsync();

            // The archive runs before the quarter pass can reconcile the previous watch.
            if (change == "downgraded")
                candidate.RuleVersion = 1;
            else
                (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Old;
            await context.SaveChangesAsync();
        }

        await ReadAll();

        var reads = await Reads();
        reads.Should().Contain(row => row.Cusip == Old && row.ReportDate == null);
        reads.Should().Contain(row => row.Cusip == Next && row.ReportDate == SeventhEnd);
        reads.Should().NotContain(row => row.Cusip == Later);
    }

    private LateCusipSeries Watched(bool isActive, bool isConverted) =>
        new()
        {
            EquityIssuerId = _issuerId,
            Cusip = Old,
            IsActive = isActive,
            IsConverted = isConverted,
            LastSettledOn = new(2022, 12, 1),
            QuarterBefore = new(2022, 9, 30),
            QuarterAfter = new(2022, 12, 31),
            ChainCusips = [Next, Later],
            ChainStartsOn = [new(2022, 12, 2), new(2024, 7, 1)],
            ChainStatus = LateCusipChainStatus.Complete,
        };

    private async Task RecordAlias(EquiblesFinancialDbContext context, bool proven)
    {
        (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Later;
        context.Add(
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = _issuerId,
                Cusip = Old,
                LastSettledOn = new(2022, 12, 1),
                ProofKind = CusipHandoverProof.OwnRecord,
            }
        );
        if (proven)
            context.Add(
                new CusipHandoverVerdict
                {
                    EquityIssuerId = _issuerId,
                    ListedTicker = "OLD",
                    Cusip = Old,
                    Verdict = CusipHandoverOutcome.Proven,
                    ProofKind = CusipHandoverProof.OwnRecord,
                    NextCusip = Next,
                    NextStartsOn = new(2022, 12, 2),
                }
            );
    }

    [Theory]
    [InlineData(LateCusipChainStatus.Gap)]
    [InlineData(LateCusipChainStatus.Disputed)]
    [InlineData(LateCusipChainStatus.Unproven)]
    [InlineData(LateCusipChainStatus.Complete)] // Proof disappeared before the next quarter pass.
    public async Task Read_UnverifiedChain_ReadsTheAliasWholeOnly(LateCusipChainStatus status)
    {
        await SeedLateReports();
        await using (var context = fixture.CreateDbContext())
        {
            context.Remove(await context.Set<CusipHandoverCandidate>().SingleAsync());
            var series = Watched(isActive: true, isConverted: true);
            series.ChainStatus = status;
            await RecordAlias(context, proven: status != LateCusipChainStatus.Complete);
            context.Add(series);
            await context.SaveChangesAsync();
        }

        await ReadAll();

        (await Reads())
            .Select(row => (row.Cusip, row.ReportDate))
            .Should()
            .Equal((Old, (DateOnly?)null));
    }

    // The number was converted, or had been before there were candidates.
    [Theory]
    [InlineData("closed candidate", true)]
    [InlineData("no candidate", true)]
    [InlineData("no candidate", false)]
    public async Task Read_WatchedNumberIsNotOffered_ReadsItAndTheOneInUseAtItsLateQuarterEnds(
        string state,
        bool isActive
    )
    {
        await SeedLateReports();
        await using (var context = fixture.CreateDbContext())
        {
            var candidate = await context.Set<CusipHandoverCandidate>().SingleAsync();
            if (state == "no candidate")
                context.Remove(candidate);
            else
                candidate.ClosedOn = new(2024, 12, 1);
            await RecordAlias(context, proven: true);
            context.Add(Watched(isActive, isConverted: isActive));
            await context.SaveChangesAsync();
        }

        await ReadAll();

        (await Reads())
            .Select(row => (row.Cusip, row.ReportDate))
            .Should()
            .BeEquivalentTo(
                isActive
                    ? new (string, DateOnly?)[]
                    {
                        (Old, null),
                        (Next, FourthEnd),
                        (Later, SeventhEnd),
                    }
                    : []
            );
    }

    [Fact]
    public async Task Read_LateQuarterEndsAreRead_DownloadsNothingAndLeavesNoArchive()
    {
        await SeedLateReports();
        await ReadAll();
        _edgar.ClearReceivedCalls();

        (await Read()).Should().Be(false);

        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
    }

    [Theory]
    [InlineData("no next number")]
    [InlineData("not common")]
    [InlineData("closed")]
    public async Task Read_CandidateIsNotFollowed_AddsNoLateQuarterEnd(string state)
    {
        await SeedLateReports();
        await ReadWindow();
        await using (var context = fixture.CreateDbContext())
        {
            var candidate = await context.Set<CusipHandoverCandidate>().SingleAsync();
            if (state == "no next number")
                candidate.NextCusip = null;
            else if (state == "not common")
                candidate.IsNotCommon = true;
            else
                candidate.ClosedOn = new(2024, 12, 1);
            await context.SaveChangesAsync();
        }
        _edgar.ClearReceivedCalls();

        await Read();

        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
        (await Reads()).Should().NotContain(row => row.ReportDate > WindowEnd);
    }

    [Fact]
    public async Task Refresh_LateQuarterEndsUnreadThenPartlyThenRead_GivesTheSameContinuity()
    {
        await SeedLateReports();
        await ReadWindow();
        (await Reads()).Should().NotContain(row => row.ReportDate > WindowEnd);
        await Refresh();
        var before = await Continuities();
        var row = before.Should().ContainSingle().Subject;
        (row.Before, row.After, row.SameCount, row.LateFilers).Should().Be((6, 6, 6, 6));
        row.ArchivesReadThrough.Should().Be(new DateOnly(2024, 11, 30));

        // Stopped by an archive in the middle, which leaves the later quarter-end unread.
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(SummerOf2024)))
            .Returns<Task<Stream>>(_ => throw new IOException("unavailable"));
        await Read();
        (await Reads())
            .Where(read => read.ReportDate > WindowEnd)
            .Select(read => (read.ReportDate, read.ReadThrough))
            .Should()
            .BeEquivalentTo([((DateOnly?)FourthEnd, new DateOnly(2024, 5, 31))]);
        await SameAsBefore();

        Serve(SummerOf2024, [], Array.Empty<string>());
        await ReadAll();
        (await Filings()).Should().Contain(filing => IsLateNext(filing, SeventhEnd));
        await SameAsBefore();

        // As the stored rows stay, and as they are computed anew from everything stored.
        async Task SameAsBefore()
        {
            await Refresh();
            (await Continuities()).Should().BeEquivalentTo(before);
            await using (var context = fixture.CreateDbContext())
                await context.Set<CusipHolderContinuity>().ExecuteDeleteAsync();
            await Refresh();
            var anew = await Continuities();
            anew.Should()
                .BeEquivalentTo(before, options => options.Excluding(stored => stored.ComputedAt));
            before = anew;
        }
    }

    // The archive is needed for a late quarter-end alone: the window was read past it.
    [Fact]
    public async Task Read_ArchiveOfALateQuarterEndIsUnavailable_StillReadsTheNewestForTheWindow()
    {
        await SeedLateReports();
        await ReadWindow();
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(SummerOf2024)))
            .Returns<Task<Stream>>(_ => throw new IOException("unavailable"));
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Processed("01dec2024-28feb2025_form13f.zip"));
            await context.SaveChangesAsync();
        }

        await Read();
        await Refresh();

        var newest = new DateOnly(2025, 2, 28);
        (await Reads())
            .Where(read => read.ReportDate == null || read.ReportDate <= WindowEnd)
            .Should()
            .HaveCount(8)
            .And.OnlyContain(read => read.ReadThrough == newest);
        (await Continuities()).Should().ContainSingle(row => row.ArchivesReadThrough == newest);
        (await Reads())
            .Single(read => read.ReportDate == FourthEnd)
            .ReadThrough.Should()
            .Be(new DateOnly(2024, 5, 31), "its own later archives still wait for the missing one");
    }

    private static bool IsLateNext(CusipArchiveFiling filing, DateOnly quarter) =>
        filing.Cusip == Next && filing.ReportDate == quarter;

    // Six filers move from the old number to the next one. Two quarter-ends after the window still have
    // shares under the old number; at the two between them it has options, or quantities not read.
    private async Task SeedLateReports()
    {
        ServeQuarter(First, "FEB-2023", "31-DEC-2022", (Next, "", 103));
        ServeQuarter("2022q4_form13f.zip", "NOV-2022", "30-SEP-2022", (Old, "", 103));
        ServeQuarter(Second, "MAY-2023", "31-MAR-2023", (Next, "", 103));
        ServeQuarter(
            "01jan2024-29feb2024_form13f.zip",
            "FEB-2024",
            "31-DEC-2023",
            (Old, "", 10),
            (Next, "", 90)
        );
        ServeQuarter(
            "01mar2024-31may2024_form13f.zip",
            "MAY-2024",
            "31-MAR-2024",
            (Old, "Call", 10),
            (Next, "", 90)
        );
        // The archive states a value of 5000 for every row, so these shares are not read.
        ServeQuarter(SummerOf2024, "AUG-2024", "30-JUN-2024", (Old, "", 5000), (Next, "", 90));
        ServeQuarter(LastOf2024, "NOV-2024", "30-SEP-2024", (Old, "", 10), (Next, "", 90));
        await using var context = fixture.CreateDbContext();
        context.Add(Processed(LastOf2024));
        (await context.Set<CusipHandoverCandidate>().SingleAsync()).NextCusip = Next;
        await context.SaveChangesAsync();
    }

    private void ServeQuarter(
        string name,
        string filed,
        string period,
        params (string Cusip, string PutCall, long Amount)[] held
    )
    {
        var filers = Enumerable.Range(1, 6).ToList();
        Serve(
            name,
            filers
                .Select(filer =>
                    ($"{period}-{filer}", $"{filer}", $"0{filer}-{filed}", period, "13F-HR")
                )
                .ToArray(),
            filers
                .SelectMany(filer =>
                    held.Select(row =>
                        ($"{period}-{filer}", row.Cusip, "COM", row.PutCall, row.Amount)
                    )
                )
                .ToArray()
        );
    }

    // Thirteen archives are two passes, and the late quarter-ends are known after the second.
    private async Task ReadWindow()
    {
        (await Read()).Should().Be(true);
        (await Read()).Should().Be(false);
    }

    private async Task ReadAll()
    {
        for (var pass = 0; pass < 4; pass++)
            await Read();
    }

    private static ProcessedDataSet Processed(string name) =>
        new() { FileName = name, ParserVersion = ProcessedDataSet.CurrentParserVersion };

    private CusipHandoverCandidate Candidate(
        string cusip,
        DateOnly quarterAfter,
        params string[] compared
    ) =>
        new()
        {
            EquityIssuerId = _issuerId,
            Cusip = cusip,
            Symbol = "CO",
            LastSettledOn = quarterAfter.AddDays(-30),
            QuarterBefore = quarterAfter.AddDays(1).AddMonths(-3).AddDays(-1),
            QuarterAfter = quarterAfter,
            ComparedCusips = [.. compared],
        };

    private void Serve(
        string name,
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        (string Accession, string Cusip, string Title, string PutCall, long Amount)[] positions
    ) =>
        Serve(
            name,
            submissions,
            positions
                .Select(row =>
                    $"{row.Accession}\t{row.Cusip}\t{row.Title}\tSH\t{row.PutCall}\t{row.Amount}\t5000"
                )
                .ToArray()
        );

    private void Serve(
        string name,
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        string[] positions
    ) =>
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(name)))
            .Returns(_ => Archive(submissions, positions));

    private static Stream Archive(
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        string[] positions
    )
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(
                archive,
                "INFOTABLE.tsv",
                "ACCESSION_NUMBER\tCUSIP\tTITLEOFCLASS\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE",
                positions
            );
            Write(
                archive,
                "SUBMISSION.tsv",
                "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE",
                submissions.Select(row =>
                    $"{row.Accession}\t{row.Cik}\t{row.Filed}\t{row.Period}\t{row.Type}"
                )
            );
        }
        stream.Position = 0;
        return stream;
    }

    private static void Write(
        ZipArchive archive,
        string name,
        string header,
        IEnumerable<string> rows
    )
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(string.Join('\n', rows.Prepend(header)) + "\n");
    }

    private async Task<bool?> Read()
    {
        await using var context = fixture.CreateDbContext();
        return await Read(context);
    }

    private Task<bool?> Read(EquiblesFinancialDbContext context) =>
        Service(context).Read(Oldest, CancellationToken.None);

    private async Task Refresh()
    {
        await using var context = fixture.CreateDbContext();
        await new CusipHolderContinuityService(
            Service(context),
            new CusipHandoverCandidateRepository(context),
            new CusipHolderContinuityRepository(context),
            new CusipArchiveReadRepository(context),
            new CusipArchiveFilingRepository(context),
            NullLogger<CusipHolderContinuityService>.Instance
        ).Refresh(Oldest, CancellationToken.None);
    }

    private CusipArchiveEvidenceService Service(EquiblesFinancialDbContext context) =>
        new(
            new CusipHandoverCandidateRepository(context),
            new CusipHandoverVerdictRepository(context),
            new LateCusipSeriesRepository(context),
            new CusipArchiveReadRepository(context),
            new CusipArchiveFilingRepository(context),
            new ProcessedDataSetRepository(context),
            new HoldingsDataSetClient(_edgar, NullLogger<HoldingsDataSetClient>.Instance),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                NullLogger<ErrorReporter>.Instance
            ),
            NullLogger<CusipArchiveEvidenceService>.Instance
        );

    private async Task<List<CusipArchiveRead>> Reads()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<CusipArchiveRead>().AsNoTracking().ToListAsync();
    }

    private async Task<List<CusipHolderContinuity>> Continuities()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipHolderContinuity>().AsNoTracking().ToListAsync();
    }

    private async Task<List<CusipArchiveFiling>> Filings()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<CusipArchiveFiling>().AsNoTracking().ToListAsync();
    }
}
