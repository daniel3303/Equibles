using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

// Which reports get new attempts, through the real worker and the notification path, against a real store.
public partial class PerShareScaleGateTests
{
    private const int Max = Document.MaxXbrlFactsAttempts;

    // A filing several companies make grants one budget at version 28. A stored "Common" title asks for a read and
    // grants none, alone or beside that replay.
    [Theory]
    [InlineData(0, 25, Max - 1, true, false, Max)]
    [InlineData(0, 25, Max - 1, true, true, Max)]
    [InlineData(27, 27, Max, true, true, Max)]
    [InlineData(27, 27, Max, true, false, Max)]
    [InlineData(26, 28, Max - 1, true, true, 1)]
    [InlineData(26, 28, Max, true, true, 0)]
    [InlineData(26, 29, Max - 1, true, false, 1)]
    [InlineData(26, 26, Max - 1, false, true, 1)]
    [InlineData(26, 27, Max - 1, false, true, 1)]
    [InlineData(0, 25, Max - 1, false, false, 1)]
    public async Task Replay_SharedFiling_GrantsOneBudgetAndATitleNone(
        int version,
        int attemptVersion,
        int attempts,
        bool shared,
        bool title,
        int reads
    )
    {
        var filing = await SeedQuarterly(shared, title);
        await SetAttempts(filing, version, attempts, attemptVersion);

        await FailUntilNothingIsDue(filing, reads);
    }

    // The other company's copy counts whatever became of its envelope, for the sweep and for the attempts alike: a filing
    // the sweep selects for that replay must also get what the replay gives.
    [Theory]
    [InlineData(XbrlCaptureStatus.NotChecked, Max - 1)]
    [InlineData(XbrlCaptureStatus.NotPresent, Max - 1)]
    [InlineData(XbrlCaptureStatus.NotPresent, Max)]
    public async Task Replay_OtherCopyNotCaptured_StillGrantsTheSharedFilingBudget(
        XbrlCaptureStatus copy,
        int attempts
    )
    {
        var filing = await SeedQuarterly(shared: true, title: false, copy: copy);
        await SetAttempts(filing, 27, attempts, 27);

        await FailUntilNothingIsDue(filing, Max);
    }

    // While one process has the file open another one starts its sweep. Every opening is a counted attempt, so the two
    // together open it as often as there were attempts left.
    [Theory]
    [InlineData(DocumentTypeKind.Sec, Max - 1)]
    [InlineData(DocumentTypeKind.Sec, Max - 2)]
    [InlineData(DocumentTypeKind.Sec, 0)]
    [InlineData(DocumentTypeKind.European, Max - 1)]
    [InlineData(DocumentTypeKind.European, 0)]
    public async Task Replay_TwoProcessesAtOnce_OpenTheFileNoMoreThanItsAttempts(
        DocumentTypeKind kind,
        int attempts
    )
    {
        var version = XbrlFactExtractionService.CurrentVersion;
        var filing =
            kind == DocumentTypeKind.Sec
                ? await SeedQuarterly(shared: false, title: false)
                : await SeedUnread(2022);
        await SetAttempts(filing, 0, attempts, version);
        await using var firstReader = Fixture.CreateDbContext();
        await using var firstSweep = Fixture.CreateDbContext();
        await using var secondReader = Fixture.CreateDbContext();
        await using var secondSweep = Fixture.CreateDbContext();
        var opened = 0;
        var second = Worker(secondReader, FailingFor(filing, () => opened++), sweep: secondSweep);
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async _ =>
            {
                if (opened++ == 0)
                    await second.Run();
                return new MemoryStream([1, 2, 3], writable: false);
            });

        await Worker(firstReader, files, sweep: firstSweep).Run();
        await second.Run();

        opened.Should().Be(Max - attempts);
        (await Attempts(filing)).Should().Be((0, Max, version));
    }

    public enum DocumentTypeKind
    {
        Sec,
        European,
    }

    // A notification can arrive late or twice, and its read can fail. Together with the sweep the report gets what the
    // currency replay owes it once, and nothing when the replay leaves it out. An inline report without any attempt
    // left from before version 26 gets its own from the refusal replay.
    [Theory]
    [InlineData(XbrlType.JsonXbrl, Max - 1, 25, true, Max)]
    [InlineData(XbrlType.JsonXbrl, Max, 25, true, Max)]
    [InlineData(XbrlType.JsonXbrl, Max - 1, 26, true, Max)]
    [InlineData(XbrlType.JsonXbrl, Max - 1, 27, true, 1)]
    [InlineData(XbrlType.JsonXbrl, Max, 27, true, 0)]
    [InlineData(XbrlType.JsonXbrl, Max - 1, 25, false, 1)]
    [InlineData(XbrlType.JsonXbrl, Max, 25, false, 0)]
    [InlineData(XbrlType.InlineIxbrl, Max - 1, 25, true, Max)]
    [InlineData(XbrlType.InlineIxbrl, Max, 26, true, Max)]
    [InlineData(XbrlType.InlineIxbrl, Max - 1, 26, false, 1)]
    [InlineData(XbrlType.InlineIxbrl, Max, 26, false, 0)]
    [InlineData(XbrlType.InlineIxbrl, Max, 25, false, Max)]
    public async Task Notification_EuropeanReport_SpendsWithTheSweepWhatTheReplaysOwe(
        XbrlType type,
        int attempts,
        int attemptVersion,
        bool currencyInDoubt,
        int reads
    )
    {
        var report = await PreviousJsonRead();
        report.XbrlType = type;
        await SetAttempts(report, 24, attempts, attemptVersion);
        if (!currencyInDoubt)
            await SettleCurrency(report, "EUR");

        (await ReadsOfNotificationsAndSweeps(report)).Should().Be(reads);

        (await Attempts(report)).Version.Should().Be(24);
        (await Attempts(report)).Attempts.Should().Be(Max);
    }

    [Theory]
    [InlineData(0, 25, Max - 1, true, Max)]
    [InlineData(0, 25, Max, true, Max)]
    [InlineData(0, 25, Max - 1, false, 1)]
    [InlineData(0, 25, Max, false, 0)]
    [InlineData(26, 28, Max - 1, true, 1)]
    [InlineData(26, 28, Max, true, 0)]
    public async Task Notification_QuarterlyReport_GetsTheSharedFilingBudgetOnce(
        int version,
        int attemptVersion,
        int attempts,
        bool shared,
        int reads
    )
    {
        var filing = await SeedQuarterly(shared, title: true);
        await SetAttempts(filing, version, attempts, attemptVersion);

        (await ReadsOfNotificationsAndSweeps(filing)).Should().Be(reads);

        (await Attempts(filing)).Attempts.Should().Be(Max);
    }

    private async Task<int> ReadsOfNotificationsAndSweeps(Document report)
    {
        var reads = 0;
        for (var delivery = 0; delivery < 2; delivery++)
            reads += await DeliverFailing(report) ? 1 : 0;
        await using var reader = Fixture.CreateDbContext();
        // The sweep reads each batch in a scope of its own, which never saw the report before the notifications.
        await using var sweep = Fixture.CreateDbContext();
        await Worker(reader, FailingFor(report, () => reads++), sweep: sweep).Run();
        await Worker(reader, FailingFor(report, () => reads++), sweep: sweep).Run();
        for (var delivery = 0; delivery < 2; delivery++)
            reads += await DeliverFailing(report) ? 1 : 0;
        return reads;
    }

    // Without an answer a notification leaves the report to the sweep: no read, no attempt, no stamp.
    [Theory]
    [InlineData("failure")]
    [InlineData("archived")]
    [InlineData("not captured")]
    [InlineData("gone")]
    public async Task Read_NoAnswerToHave_IsUnknownAndLeavesTheReport(string cause)
    {
        var report = await PreviousJsonRead();
        await SetAttempts(report, 24, Max - 1, 25);
        var commands = new LookupCommands { Fails = cause == "failure" };
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(commands)
        );
        if (cause == "archived")
            DbContext.Add(
                new SecArchiveDocument
                {
                    DocumentId = report.Id,
                    AccessionNumber = "0000000001-26-000001",
                    FilerCik = "1",
                    Form = "20-F",
                }
            );
        if (cause == "not captured")
            report.XbrlStatus = XbrlCaptureStatus.NotPresent;
        await DbContext.SaveChangesAsync();

        var answer = await Entitlements(context)
            .Read(cause == "gone" ? Guid.NewGuid() : report.Id, CancellationToken.None);

        answer.Should().Be(AttemptEntitlement.Unknown);
        XbrlFactExtractionService.BeginAttempt(report, null, answer).Should().BeFalse();
        DbContext.Entry(report).State.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public async Task Read_Cancelled_IsNoAnswer()
    {
        var report = await PreviousJsonRead();
        using var stop = new CancellationTokenSource();
        await using var context = Fixture.CreateDbContext();
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Entitlements(context).Read(report.Id, stop.Token)
        );
    }

    // A document nothing was spent on costs one command, and a batch as many as one report.
    [Fact]
    public async Task Find_MoreReports_AsksNoMoreCommands()
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, Max - 1, 25);
        var inline = await Seed(2022, Right().Build(Lei));
        await SetAttempts(inline, 24, Max - 1, 25);
        var filing = await SeedQuarterly(shared: true, title: true);
        await SetAttempts(filing, 0, Max - 1, 25);
        var fresh = await SeedUnread(2021);
        var commands = new LookupCommands();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(commands)
        );
        async Task<(AttemptEntitlements Found, int Commands)> Find(params Document[] asked)
        {
            commands.Count = 0;
            var found = await AttemptEntitlementReader.Find(
                context,
                asked.Select(document => document.Id).ToList(),
                currencyScanned: true,
                CancellationToken.None
            );
            return (found, commands.Count);
        }

        (await Find(fresh)).Commands.Should().Be(1);
        (await Find(filing)).Commands.Should().Be(2);
        var one = await Find(json);
        var all = await Find(json, inline, filing, fresh);

        all.Commands.Should().Be(one.Commands);
        all.Found.Of(json.Id).Should().Be(AttemptEntitlement.Due);
        all.Found.Of(inline.Id).Should().Be(AttemptEntitlement.NotDue);
        all.Found.Of(filing.Id).Should().Be(AttemptEntitlement.Due);
        all.Found.Of(fresh.Id).Should().Be(AttemptEntitlement.NotDue);
    }

    // The sweep reads filings without spent attempts without asking anything. One it cannot get an answer for waits for
    // the next cycle as it is, and does not hold up the others.
    [Fact]
    public async Task Replay_LookupFails_TheReportWaitsAndTheOthersAreRead()
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, Max - 1, 25);
        var behind = await SeedUnread(2022);
        var commands = new LookupCommands { Fails = true };
        await using var sweep = Fixture.CreateDbContext(options =>
            options.AddInterceptors(commands)
        );
        await using var reader = Fixture.CreateDbContext();
        var failures = 0;
        var worker = Worker(reader, FailingFor(json, () => failures++), sweep: sweep);

        await worker.Run();

        commands.Count.Should().Be(1);
        failures.Should().Be(0);
        (await Attempts(json)).Should().Be((24, Max - 1, 25));
        (await ReadVersion(behind)).Should().Be(XbrlFactExtractionService.CurrentVersion);

        commands.Fails = false;
        await worker.Run();

        failures.Should().Be(Max);
    }

    [Fact]
    public async Task Replay_NothingSpent_AsksNothing()
    {
        var reports = new[] { await SeedUnread(2022), await SeedUnread(2021) };
        var commands = new LookupCommands { Fails = true };
        await using var sweep = Fixture.CreateDbContext(options =>
            options.AddInterceptors(commands)
        );
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, StoredFiles(), batchSize: 10, sweep: sweep).Run();

        commands.Count.Should().Be(0);
        foreach (var report in reports)
            (await ReadVersion(report)).Should().Be(XbrlFactExtractionService.CurrentVersion);
    }

    // A stored "Common" makes even a European report due. It can prove no title and gives no attempts, so it does not
    // let the report spend its last one while nobody knows what the currency replay owes it.
    [Fact]
    public async Task Replay_CurrencyScanFails_ATitleDoesNotReleaseAEuropeanReport()
    {
        var json = await PreviousJsonRead();
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = json.EquityIssuerId,
                TradingSymbol = "PLAIN",
                Title = "Common",
                AccessionNumber = json.AccessionNumber,
                FiledDate = json.ReportingDate,
            }
        );
        await SetAttempts(json, 24, Max - 1, 25);
        var scan = new ScanStages { Failing = ScanStage.Currency };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var failures = 0;

        await Worker(reader, FailingFor(json, () => failures++), sweep: sweep).Run();

        failures.Should().Be(0);
        (await Attempts(json)).Should().Be((24, Max - 1, 25));
    }

    // Two processes loaded one filing in the same state. One of them takes the attempt, and only that one may read.
    [Theory]
    [InlineData(0)]
    [InlineData(Max - 1)]
    public async Task TryClaim_TwoProcessesFromTheSameState_OneMayRead(int attempts)
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        var version = XbrlFactExtractionService.CurrentVersion;
        await SetAttempts(filing, 0, attempts, version);
        await using var first = Fixture.CreateDbContext();
        await using var second = Fixture.CreateDbContext();
        var copies = new List<(EquiblesFinancialDbContext Db, Document Document)>
        {
            (first, await Begun(first, filing)),
            (second, await Begun(second, filing)),
        };

        var claims = await Task.WhenAll(
            copies.Select(copy =>
                ExtractionAttempt.TryClaim(copy.Db, copy.Document, CancellationToken.None)
            )
        );

        claims.Count(won => won).Should().Be(1);
        (await Attempts(filing)).Should().Be((0, attempts + 1, version));
        var (db, document) = copies[Array.IndexOf(claims, true)];
        XbrlFactExtractionService.FailAttempt(document, new TimeoutException());
        (await ExtractionAttempt.TrySave(db, document, CancellationToken.None)).Should().BeTrue();
        foreach (var copy in copies)
            await copy.Db.SaveChangesAsync();
        (await Attempts(filing)).Should().Be((0, attempts + 1, version));
    }

    // A process that dies while reading has spent the attempt, as a file that takes it down must run out of them.
    [Fact]
    public async Task TryClaim_NeverEnded_StaysCounted()
    {
        var filing = await SeedQuarterly(shared: true, title: false);
        await SetAttempts(filing, 0, Max, 25);
        await using (var lost = Fixture.CreateDbContext())
        {
            var document = await Begun(lost, filing, AttemptEntitlement.Due);
            (await ExtractionAttempt.TryClaim(lost, document, CancellationToken.None))
                .Should()
                .BeTrue();
        }

        (await Attempts(filing)).Should().Be((0, 1, XbrlFactExtractionService.CurrentVersion));
        // The sweep shares this context here, and would otherwise see the filing as it was before the claim.
        await DbContext.Entry(filing).ReloadAsync();
        await FailUntilNothingIsDue(filing, Max - 1);
    }

    // What a cancelled read took goes back whole: count, version and stamp, and with them what a replay still owes, and
    // the calendar it began on.
    [Theory]
    [InlineData(null)]
    [InlineData("new")]
    public async Task Release_AfterAnyBeginning_RestoresTheStoredState(string calendar)
    {
        var filing = await SeedQuarterly(shared: true, title: false);
        filing.XbrlCalendarEvidenceFingerprint = "known";
        await SetAttempts(filing, 26, Max, 25);
        await using var context = Fixture.CreateDbContext();
        var document = await Begun(context, filing, AttemptEntitlement.Due, calendar);
        (await ExtractionAttempt.TryClaim(context, document, CancellationToken.None))
            .Should()
            .BeTrue();
        (await Attempts(filing)).Attempts.Should().Be(1);

        await ExtractionAttempt.Release(context, document);

        (await Attempts(filing)).Should().Be((26, Max, 25));
        await DbContext.Entry(filing).ReloadAsync();
        filing.XbrlCalendarEvidenceFingerprint.Should().Be("known");
    }

    // While the first process still reads, the filing is replaced or sent back with a full budget, and a second process
    // spends one attempt of that. The row then shows the count and stamp the first claim left, but they are the second
    // one's: neither the first one's late result nor its cancellation may take them back.
    [Theory]
    [InlineData("recapture", false)]
    [InlineData("recapture", true)]
    [InlineData("sent back", false)]
    [InlineData("sent back", true)]
    public async Task TakingBack_AnAttemptSpentAfterAReset_LeavesIt(string reset, bool cancelled)
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        var version = XbrlFactExtractionService.CurrentVersion;
        await SetAttempts(filing, 26, 0, version);
        await using var first = Fixture.CreateDbContext();
        var read = await Begun(first, filing);
        (await ExtractionAttempt.TryClaim(first, read, CancellationToken.None)).Should().BeTrue();
        await using var other = Fixture.CreateDbContext();
        var capture = StoredFile("recaptured", [0x20]);
        if (reset == "recapture")
        {
            other.Add(capture);
            await other.SaveChangesAsync();
        }
        var stored = other.Set<Document>().Where(d => d.Id == filing.Id);
        await (
            reset == "recapture"
                ? stored.ExecuteUpdateAsync(set =>
                    set.SetProperty(d => d.XbrlContentId, capture.Id)
                        .SetProperty(d => d.XbrlFactsVersion, 0)
                        .SetProperty(d => d.XbrlFactsAttempts, 0)
                )
                : stored.ExecuteUpdateAsync(set =>
                    set.SetProperty(d => d.XbrlFactsVersion, 7)
                        .SetProperty(d => d.XbrlFactsAttempts, 0)
                )
        );
        await using var second = Fixture.CreateDbContext();
        var readAgain = await Begun(second, filing);
        (await ExtractionAttempt.TryClaim(second, readAgain, CancellationToken.None))
            .Should()
            .BeTrue();
        XbrlFactExtractionService.FailAttempt(readAgain, new TimeoutException());
        (await ExtractionAttempt.TrySave(second, readAgain, CancellationToken.None))
            .Should()
            .BeTrue();
        var spent = (reset == "recapture" ? 0 : 7, 1, version);
        (await Attempts(filing)).Should().Be(spent);

        if (cancelled)
            await ExtractionAttempt.Release(first, read);
        else
        {
            XbrlFactExtractionService.FailAttempt(read, new TimeoutException());
            (await ExtractionAttempt.TrySave(first, read, CancellationToken.None))
                .Should()
                .BeFalse();
        }

        (await Attempts(filing)).Should().Be(spent);
    }

    // The save is cancelled in the middle, and the statement that gives the attempt back then times out. The caller has
    // to see its own cancellation; the failed clean-up is only logged, with the filing it concerns.
    [Fact]
    public async Task TrySave_CancelledAndTheTakeBackTimesOut_TheCallerGetsTheCancellation()
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        var version = XbrlFactExtractionService.CurrentVersion;
        await SetAttempts(filing, 0, 0, version);
        using var stop = new CancellationTokenSource();
        var store = new FailingUpdates();
        var logs = new CapturedLogs();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(store).UseLoggerFactory(logs)
        );
        var document = await Begun(context, filing);
        (await ExtractionAttempt.TryClaim(context, document, CancellationToken.None))
            .Should()
            .BeTrue();
        XbrlFactExtractionService.FailAttempt(document, new TimeoutException());
        store.Next.Enqueue(() =>
        {
            stop.Cancel();
            return new OperationCanceledException(stop.Token);
        });
        store.Next.Enqueue(() => new TimeoutException("The store no longer answers."));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExtractionAttempt.TrySave(context, document, stop.Token)
        );

        store.Next.Should().BeEmpty();
        logs.Warnings.Should().ContainSingle().Which.Should().Contain(filing.Id.ToString());
        (await Attempts(filing)).Should().Be((0, 1, version));
    }

    // The same after a read was cancelled, and after a save the store refused: neither outcome turns into the timeout.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakingBack_TimesOut_IsLoggedAndChangesNoOutcome(bool released)
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        var version = XbrlFactExtractionService.CurrentVersion;
        await SetAttempts(filing, 0, 0, version);
        var store = new FailingUpdates();
        var logs = new CapturedLogs();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(store).UseLoggerFactory(logs)
        );
        var document = await Begun(context, filing);
        (await ExtractionAttempt.TryClaim(context, document, CancellationToken.None))
            .Should()
            .BeTrue();
        if (!released)
        {
            await using var other = Fixture.CreateDbContext();
            await other
                .Set<Document>()
                .Where(d => d.Id == filing.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(d => d.ReportingDate, filing.ReportingDate.AddDays(1))
                );
            store.Next.Enqueue(() => null);
        }
        store.Next.Enqueue(() => new TimeoutException("The store no longer answers."));

        if (released)
            await ExtractionAttempt.Release(context, document);
        else
            (await ExtractionAttempt.TrySave(context, document, CancellationToken.None))
                .Should()
                .BeFalse();

        store.Next.Should().BeEmpty();
        logs.Warnings.Should().ContainSingle().Which.Should().Contain(filing.Id.ToString());
        (await Attempts(filing)).Should().Be((0, 1, version));
    }

    [Fact]
    public async Task TrySave_WithoutAClaim_IsRefusedOutright()
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        await using var context = Fixture.CreateDbContext();
        var document = await Begun(context, filing);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExtractionAttempt.TrySave(context, document, CancellationToken.None)
        );
    }

    private static async Task<Document> Begun(
        EquiblesFinancialDbContext context,
        Document filing,
        AttemptEntitlement entitlement = AttemptEntitlement.NotDue,
        string calendar = null
    )
    {
        var document = await context.Set<Document>().SingleAsync(d => d.Id == filing.Id);
        XbrlFactExtractionService.BeginAttempt(document, calendar, entitlement).Should().BeTrue();
        return document;
    }

    [Fact]
    public async Task Replay_CancelledDuringASecFiling_LeavesNoStamp()
    {
        var filing = await SeedQuarterly(shared: true, title: true);
        await SetAttempts(filing, 0, Max - 1, 25);
        using var stop = new CancellationTokenSource();
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(_ =>
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            });
        await using var reader = Fixture.CreateDbContext();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Worker(reader, files).Run(stop.Token)
        );

        (await Attempts(filing)).Should().Be((0, Max - 1, 25));
    }

    // While the filing is read, a recapture replaces it, another process counts an attempt, or a correction sends it
    // back. The late result belongs to a filing that is no longer there.
    [Theory]
    [InlineData("capture", true)]
    [InlineData("capture", false)]
    [InlineData("attempt", true)]
    [InlineData("attempt", false)]
    [InlineData("reset", true)]
    [InlineData("reset", false)]
    public async Task Replay_FilingChangedDuringTheRead_KeepsTheNewerState(
        string change,
        bool fails
    )
    {
        var filing = await SeedQuarterly(shared: false, title: false);
        await SetAttempts(filing, 0, 1, XbrlFactExtractionService.CurrentVersion);
        var replaced = false;
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async call =>
            {
                if (!replaced)
                {
                    replaced = true;
                    await using var other = Fixture.CreateDbContext();
                    var row = other.Set<Document>().Where(d => d.Id == filing.Id);
                    await (
                        change switch
                        {
                            "capture" => row.ExecuteUpdateAsync(set =>
                                set.SetProperty(d => d.XbrlContentId, filing.ContentId)
                                    .SetProperty(d => d.XbrlFactsAttempts, Max)
                            ),
                            "attempt" => row.ExecuteUpdateAsync(set =>
                                set.SetProperty(d => d.XbrlFactsAttempts, Max)
                            ),
                            _ => row.ExecuteUpdateAsync(set =>
                                set.SetProperty(d => d.XbrlFactsVersion, 7)
                                    .SetProperty(d => d.XbrlFactsAttempts, Max)
                            ),
                        }
                    );
                }
                return new MemoryStream(
                    fails ? [1, 2, 3] : call.Arg<File>().FileContent.Bytes,
                    writable: false
                );
            });
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();

        (await Attempts(filing))
            .Should()
            .Be((change == "reset" ? 7 : 0, Max, XbrlFactExtractionService.CurrentVersion));
        await files.Received(1).OpenRead(Arg.Any<File>());
    }

    // Company Facts has no checkpoint for the issuer. That is no new calendar: the attempts and the evidence of the
    // last read stay.
    [Fact]
    public async Task Replay_MissingCalendarCheckpoint_LeavesTheReadAndItsFingerprint()
    {
        var json = await PreviousJsonRead();
        await SettleCurrency(json, "EUR");
        json.XbrlCalendarEvidenceFingerprint = "known";
        await SetAttempts(json, 24, Max - 1, 27);

        await FailUntilNothingIsDue(json, 1);

        json.XbrlCalendarEvidenceFingerprint.Should().Be("known");
    }

    // A newer worker beside this one has already stamped the filing.
    [Fact]
    public async Task Replay_AttemptOfANewerVersion_IsNeverStampedLower()
    {
        var filing = await SeedQuarterly(shared: true, title: true);
        await SetAttempts(filing, 0, Max - 1, XbrlFactExtractionService.CurrentVersion + 1);

        await FailUntilNothingIsDue(filing, 1);

        filing.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion + 1);
    }

    // Another report contradicts the JSON one by a thousand, which version 22 reads for. Attempts spent at 22 or 23 stay
    // spent: the hundredfold replay of version 24 and the disputed lines of 25 do not reach it.
    [Theory]
    [InlineData(21, Max - 1, Max)]
    [InlineData(22, Max - 1, 1)]
    [InlineData(23, Max - 1, 1)]
    public async Task Replay_ThousandfoldJson_IsNotRenewedByTheHundredfoldReplay(
        int attemptVersion,
        int attempts,
        int reads
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Stamp(right);
        var json = await Seed(2025, Json(2024, "1470"), XbrlType.JsonXbrl);
        await StoreConcept();
        await Store(right, 2024, 1.47m, FinancialFactSource.FilingXbrl);
        await Store(json, 2024, 1470m, FinancialFactSource.FilingXbrl);
        await SettleCurrency(json, "EUR");
        await SetAttempts(json, 21, attempts, attemptVersion);
        (await Due()).Should().Equal(json.Id);

        await FailUntilNothingIsDue(json, reads);
    }

    // The scan listed both reports. Reading the first settles the second's currency, so the list is out of date when its
    // turn comes: it gives no attempts and spends none.
    [Theory]
    [InlineData(Max)]
    [InlineData(Max - 2)]
    public async Task Replay_ListedReportSettledBeforeItsTurn_IsLeftAlone(int attempts)
    {
        var listed = await Seed(2024, Right().Build(Lei));
        var first = await Seed(2025, Right().Build(Lei));
        await StoreConcept();
        await Store(listed, 2024, 1.47m, FinancialFactSource.FilingXbrl);
        await SetAttempts(listed, 26, attempts, 25);
        (await CurrencyDue()).Should().Contain(listed.Id);
        var reads = 0;
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async call =>
            {
                if (((File)call[0]).Id == listed.XbrlContentId)
                {
                    reads++;
                    return new MemoryStream([1, 2, 3], writable: false);
                }
                await SettleCurrency(listed, "EUR");
                return new MemoryStream([1, 2, 3], writable: false);
            });
        await using var sweep = Fixture.CreateDbContext();
        await using var reader = Fixture.CreateDbContext();
        await SetAttempts(first, 0, Max - 1, XbrlFactExtractionService.CurrentVersion);

        await Worker(reader, files, sweep: sweep).Run();

        reads.Should().Be(0);
        (await Attempts(listed)).Should().Be((26, attempts, 25));
    }

    // The failed currency scan says nothing of SEC filings. One owed the shared-filing replay and one with a title to
    // prove are read, each with the attempts it is due.
    [Fact]
    public async Task Replay_CurrencyScanFails_SecFilingsAreStillRead()
    {
        var shared = await SeedQuarterly(shared: true, title: false);
        await SetAttempts(shared, 0, Max - 1, 25);
        var titled = await SeedQuarterly(shared: false, title: true, year: 2024);
        await SetAttempts(titled, 27, Max - 1, 27);
        var scan = new ScanStages { Failing = ScanStage.Currency };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var reads = new List<Guid?>();
        var broken = new HashSet<Guid?> { shared.XbrlContentId, titled.XbrlContentId };

        await Worker(reader, RecordedFiles(reads, broken), sweep: sweep).Run();

        reads.Count(id => id == shared.XbrlContentId).Should().Be(Max);
        reads.Count(id => id == titled.XbrlContentId).Should().Be(1);
    }

    private async Task<Document> SeedQuarterly(
        bool shared,
        bool title,
        int year = 2025,
        XbrlCaptureStatus copy = XbrlCaptureStatus.Captured
    )
    {
        var filing = await Seed(year, Right().Build(Lei));
        filing.DocumentType = DocumentType.TenQ;
        filing.AccessionNumber = $"0000811156-{year % 100}-000032";
        if (shared)
        {
            var other = new EquityIssuer { Name = "Other registrant" };
            DbContext.Add(
                new Document
                {
                    Issuer = other,
                    Content = StoredFile("copy", [0x20]),
                    DocumentType = DocumentType.TenQ,
                    ReportingForDate = filing.ReportingForDate,
                    ReportingDate = filing.ReportingDate,
                    AccessionNumber = filing.AccessionNumber,
                    XbrlStatus = copy,
                    XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion,
                }
            );
        }
        if (title)
            DbContext.Add(
                new IssuerSecurityRegistration
                {
                    EquityIssuerId = filing.EquityIssuerId,
                    TradingSymbol = $"PLAIN{year}",
                    Title = "Common",
                    AccessionNumber = filing.AccessionNumber,
                    FiledDate = filing.ReportingDate,
                }
            );
        await DbContext.SaveChangesAsync();
        return filing;
    }

    // What the commercial consumer does with one notification of a report whose file cannot be read: whether it opened it.
    private async Task<bool> DeliverFailing(Document report)
    {
        await using var context = Fixture.CreateDbContext();
        var document = await context.Set<Document>().SingleAsync(d => d.Id == report.Id);
        if (
            !XbrlFactExtractionService.BeginAttempt(
                document,
                await context
                    .Set<FinancialFactsSyncStatus>()
                    .Where(status => status.EquityIssuerId == document.EquityIssuerId)
                    .Select(status => status.CalendarEvidenceFingerprint)
                    .SingleOrDefaultAsync(),
                await Entitlements(context).Read(document.Id, CancellationToken.None)
            ) || !await ExtractionAttempt.TryClaim(context, document, CancellationToken.None)
        )
            return false;
        XbrlFactExtractionService.FailAttempt(document, new TimeoutException());
        (await ExtractionAttempt.TrySave(context, document, CancellationToken.None))
            .Should()
            .BeTrue();
        return true;
    }

    private static AttemptEntitlementReader Entitlements(EquiblesFinancialDbContext context) =>
        new(
            ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), context)),
            NullLogger<AttemptEntitlementReader>()
        );

    // Counts the commands of a context that only looks up, or the lookup's first ones on the sweep's, and can fail them.
    private sealed class LookupCommands : DbCommandInterceptor
    {
        public int Count { get; set; }
        public bool Fails { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Fails && !command.CommandText.Contains(AttemptEntitlementReader.QueryTag))
                return ValueTask.FromResult(result);
            Count++;
            return Fails
                ? throw new TimeoutException("The lookup took too long.")
                : ValueTask.FromResult(result);
        }
    }

    // Fails the next updates of a context as told, in order; null lets one through.
    private sealed class FailingUpdates : DbCommandInterceptor
    {
        public Queue<Func<Exception>> Next { get; } = new();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            Next.TryDequeue(out var failure) && failure() is { } exception
                ? throw exception
                : ValueTask.FromResult(result);
    }

    private sealed class CapturedLogs : ILoggerFactory, ILogger
    {
        public List<string> Warnings { get; } = [];

        // EF Core logs the failed commands themselves under categories of its own.
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(ExtractionAttempt).FullName
                ? this
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable BeginScope<TState>(TState state) => null;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
