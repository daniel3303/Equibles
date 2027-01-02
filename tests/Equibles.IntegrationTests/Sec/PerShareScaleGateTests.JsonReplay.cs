using System.Data.Common;
using System.Text.Json;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public partial class PerShareScaleGateTests
{
    // Recreate a read that judged just the contradicted year and left its neighbour in the store.
    private async Task<Document> PreviousJsonRead(bool corrected = false)
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Extract(right);
        await Stamp(right);
        var json = await Seed(
            2025,
            Json(2024, "1470.5", 58_000_000, corrected ? 85_260_000 : null, (2025, "60")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        await DbContext
            .Set<FinancialFactRefusal>()
            .Where(row => row.DocumentId == json.Id && row.PeriodEnd.Year == 2025)
            .ExecuteDeleteAsync();
        await Store(json, 2025, 60m, FinancialFactSource.FilingXbrl);
        json.XbrlFactsVersion = XbrlFactExtractionService.FirstMinorUnitReplayVersion;
        json.XbrlFactsAttemptVersion = XbrlFactExtractionService.MinorUnitReplayVersion;
        json.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        await DbContext.SaveChangesAsync();
        return json;
    }

    [Fact]
    public async Task Replay_JsonWithLedgerEvidence_StopsAtVersion25DespiteRegistrantReplay()
    {
        var json = await PreviousJsonRead();
        var documents = new DocumentRepository(DbContext);
        var lines = PerShareScaleReplay.JsonLines(DbContext, documents.GetLiveDocuments());
        var due = XbrlFactsExtractionWorker
            .SelectDueDocuments(
                documents,
                DbContext.Set<FinancialFactsSyncStatus>(),
                DbContext.Set<IssuerSecurityRegistration>(),
                DbContext.Set<FinancialFact>(),
                jsonPerShareReplay: lines.Select(d => d.Id)
            )
            .Select(d => d.Id);

        json.XbrlFactsVersion = 24;
        await DbContext.SaveChangesAsync();
        (await due.ToListAsync()).Should().Equal(json.Id);

        json.XbrlFactsAttemptVersion = 25;
        await DbContext.SaveChangesAsync();
        (await due.ToListAsync()).Should().BeEmpty();

        json.XbrlFactsVersion = 25;
        json.XbrlFactsAttempts = 0;
        await DbContext.SaveChangesAsync();
        (await due.ToListAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_JsonLedgerWithoutStoredPair_ReadsBothYearsOnce(bool corrected)
    {
        var json = await PreviousJsonRead(corrected);
        var row = await DbContext.Set<FinancialFactRefusal>().SingleAsync();
        if (!corrected)
            row.EvaluatorVersion = 2;
        await DbContext.SaveChangesAsync();
        (await JsonDue()).Should().Equal(json.Id);

        await using var reader = Fixture.CreateDbContext();
        var files = StoredFiles();
        var worker = Worker(reader, files);
        await worker.Run();
        await worker.Run();
        await Worker(reader, files).Run();

        await files.Received(1).OpenRead(Arg.Any<File>());
        (await JsonDue()).Should().BeEmpty();
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Stored(json))
            .Should()
            .BeEquivalentTo(corrected ? [(2024, 1.4705m)] : Array.Empty<(int, decimal)>());
        var sibling = await DbContext
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .SingleAsync(r => r.DocumentId == json.Id && r.PeriodEnd.Year == 2025);
        sibling.Value.Should().Be(60m);
        sibling.Rule.Should().Be(nameof(PerShareScaleRule.UnprovenPerShareScale));
        using var evidence = JsonDocument.Parse(sibling.Evidence);
        evidence.RootElement.GetProperty("against").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_OtherReportSettlesFirst_RestartStillReadsTheJson(bool inline)
    {
        var json = await PreviousJsonRead();
        var other = inline
            ? await Seed(2025, new EsefPerShareReport().PerShare(Eps, 2024, "1,4705", 3).Build(Lei))
            : await Seed(2026, new EsefPerShareReport().PerShare(Eps, 2024, "1.470,5").Build(Lei));
        await Extract(other);
        await Stamp(other);

        (await JsonDue()).Should().Equal(json.Id);
        await using var reader = Fixture.CreateDbContext();
        var files = StoredFiles();
        await Worker(reader, files).Run();
        await files.Received(1).OpenRead(Arg.Any<File>());
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await JsonDue()).Should().BeEmpty();
        (await Stored(json))
            .Should()
            .BeEquivalentTo([(2024, inline ? 1.4705m : 1470.5m), (2025, 60m)]);
        if (inline)
        {
            var following = await DbContext
                .Set<FinancialFactRefusal>()
                .AsNoTracking()
                .SingleAsync(row => row.DocumentId == json.Id);
            following.Evidence.Should().Contain(nameof(PerShareScaleProof.InlineCopy));
        }
    }

    [Fact]
    public async Task Replay_JsonEmptyRead_StopsEvenWithTheOldRefusalAndCachedSelection()
    {
        var json = await PreviousJsonRead();
        var files = Substitute.For<IFileManager>();
        var compressed = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(Json(2030, "60"))
        );
        files
            .OpenRead(Arg.Any<File>())
            .Returns(_ => new MemoryStream(compressed, writable: false));
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        await worker.Run();
        await worker.Run();

        await files.Received(1).OpenRead(Arg.Any<File>());
        (await Ledger()).Should().HaveCount(1);
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await JsonDue()).Should().BeEmpty();
    }

    // New tries come only from a replay that reaches the report: the refusal one takes a report left without any before
    // version 26, the currency one a report whose stored rows leave its currency in doubt.
    [Theory]
    [InlineData(24, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(25, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(26, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(27, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(26, Document.MaxXbrlFactsAttempts, false, 0)]
    [InlineData(25, Document.MaxXbrlFactsAttempts, false, Document.MaxXbrlFactsAttempts)]
    [InlineData(24, Document.MaxXbrlFactsAttempts - 1, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(26, Document.MaxXbrlFactsAttempts, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(27, Document.MaxXbrlFactsAttempts - 1, true, 1)]
    [InlineData(27, Document.MaxXbrlFactsAttempts, true, 0)]
    public async Task Replay_InlineAttemptedAtVersion24_KeepsItsRemainingAttempts(
        int attemptVersion,
        int attempts,
        bool currencyInDoubt,
        int reads
    )
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Stamp(right);
        var larger = await Seed(2025, Scaled().Build(Lei));
        larger.XbrlFactsVersion = 23;
        larger.XbrlFactsAttemptVersion = attemptVersion;
        larger.XbrlFactsAttempts = attempts;
        await StoreConcept();
        await Store(right, 2024, -0.0214m, FinancialFactSource.FilingXbrl, unit: "AUD/shares");
        await Store(larger, 2024, -2.14m, FinancialFactSource.FilingXbrl, unit: "AUD/shares");
        if (!currencyInDoubt)
            await SettleCurrency(larger, "AUD");
        (await CurrencyDue()).Contains(larger.Id).Should().Be(currencyInDoubt && reads > 0);
        if (attempts < Document.MaxXbrlFactsAttempts)
            (await Due()).Should().Equal(larger.Id);

        var files = Substitute.For<IFileManager>();
        files.OpenRead(Arg.Any<File>()).Returns(_ => new MemoryStream([1, 2, 3], writable: false));
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(reads).OpenRead(Arg.Any<File>());
        (await Due()).Should().BeEmpty();
        (await ReadVersion(larger)).Should().Be(23);
    }

    [Theory]
    [InlineData(25, 25, 0, false, 0)]
    [InlineData(24, 25, Document.MaxXbrlFactsAttempts, false, 0)]
    [InlineData(24, 25, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(24, 26, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(24, 27, Document.MaxXbrlFactsAttempts - 1, false, 1)]
    [InlineData(25, 25, Document.MaxXbrlFactsAttempts, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(24, 25, Document.MaxXbrlFactsAttempts - 1, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(24, 26, Document.MaxXbrlFactsAttempts, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(24, 27, Document.MaxXbrlFactsAttempts - 1, true, 1)]
    [InlineData(24, 27, Document.MaxXbrlFactsAttempts, true, 0)]
    public async Task Replay_JsonAttemptedAtVersion25_KeepsItsRemainingAttempts(
        int version,
        int attemptVersion,
        int attempts,
        bool currencyInDoubt,
        int reads
    )
    {
        var json = await PreviousJsonRead();
        json.XbrlFactsVersion = version;
        json.XbrlFactsAttemptVersion = attemptVersion;
        json.XbrlFactsAttempts = attempts;
        await DbContext.SaveChangesAsync();
        if (!currencyInDoubt)
            await SettleCurrency(json, "EUR");
        (await CurrencyDue()).Contains(json.Id).Should().Be(currencyInDoubt && reads > 0);
        var files = Substitute.For<IFileManager>();
        files.OpenRead(Arg.Any<File>()).Returns(_ => new MemoryStream([1, 2, 3], writable: false));
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(reads).OpenRead(Arg.Any<File>());
        (await JsonDue()).Should().BeEmpty();
        (await ReadVersion(json)).Should().Be(version);
    }

    // The disputed line has the report read while nobody knows whether the currency replay owes it new tries. One failure
    // then would leave it none and stamp it past that replay, so it waits for the list; the filing behind it does not.
    [Theory]
    [InlineData(true, Document.MaxXbrlFactsAttempts)]
    [InlineData(false, 1)]
    public async Task Replay_CurrencyScanFails_PartlySpentReportWaitsForTheList(
        bool currencyInDoubt,
        int reads
    )
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, Document.MaxXbrlFactsAttempts - 1, 25);
        if (!currencyInDoubt)
            await SettleCurrency(json, "EUR");
        var behind = await SeedUnread(2022);
        (await JsonDue()).Should().Equal(json.Id);
        (await CurrencyDue()).Contains(json.Id).Should().Be(currencyInDoubt);
        var scan = new ScanStages { Failing = ScanStage.Currency };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var failures = 0;
        var worker = Worker(reader, FailingFor(json, () => failures++), sweep: sweep);

        await worker.Run();

        scan.Take().Should().Equal((ScanStage.Json, false), (ScanStage.Currency, true));
        failures.Should().Be(0);
        (await Attempts(json)).Should().Be((24, Document.MaxXbrlFactsAttempts - 1, 25));
        (await ReadVersion(behind)).Should().Be(XbrlFactExtractionService.CurrentVersion);

        scan.Failing = null;
        await worker.Run();
        await worker.Run();

        failures.Should().Be(reads);
        (await Attempts(json))
            .Should()
            .Be((24, Document.MaxXbrlFactsAttempts, XbrlFactExtractionService.CurrentVersion));
    }

    // Nothing the currency list could say changes the tries of these, so a failed scan does not hold them back: none
    // spent yet, spent before the version that renews them, spent since the currency replay, or renewed by a calendar.
    [Theory]
    [InlineData(0, 25, false, Document.MaxXbrlFactsAttempts)]
    [InlineData(Document.MaxXbrlFactsAttempts - 1, 24, false, Document.MaxXbrlFactsAttempts)]
    [InlineData(Document.MaxXbrlFactsAttempts - 1, 27, false, 1)]
    [InlineData(Document.MaxXbrlFactsAttempts - 1, 25, true, Document.MaxXbrlFactsAttempts)]
    [InlineData(Document.MaxXbrlFactsAttempts, 25, false, 0)]
    public async Task Replay_CurrencyScanFails_ReportWithKnownTriesIsStillRead(
        int attempts,
        int attemptVersion,
        bool newCalendar,
        int reads
    )
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, attempts, attemptVersion);
        if (newCalendar)
        {
            DbContext.Add(
                new FinancialFactsSyncStatus
                {
                    EquityIssuerId = json.EquityIssuerId,
                    CalendarEvidenceFingerprint = "new",
                }
            );
            await DbContext.SaveChangesAsync();
        }
        var scan = new ScanStages { Failing = ScanStage.Currency };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var failures = 0;

        await Worker(reader, FailingFor(json, () => failures++), sweep: sweep).Run();

        scan.Take().Should().Equal((ScanStage.Json, false), (ScanStage.Currency, true));
        failures.Should().Be(reads);
    }

    // The first scan gets past the currency list and fails after it. The report arrives later, so that list, empty or
    // not, says nothing of it, and when the next scan cannot make a new one the report has to wait.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_CurrencyListOfAnEarlierFailedScan_IsNotTakenForThisOne(
        bool earlierListNamesAReport
    )
    {
        var first = await SeedUnread(2022);
        if (earlierListNamesAReport)
        {
            await StoreConcept();
            await Store(first, 2022, 1.1m, FinancialFactSource.FilingXbrl, unit: "AED/shares");
        }
        (await CurrencyDue()).Should().HaveCount(earlierListNamesAReport ? 1 : 0);
        var scan = new ScanStages { Failing = ScanStage.Scale };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var reads = new List<Guid?>();
        var broken = new HashSet<Guid?>();
        var worker = Worker(reader, RecordedFiles(reads, broken), sweep: sweep);

        await worker.Run();

        scan.Take()
            .Should()
            .Equal((ScanStage.Json, false), (ScanStage.Currency, false), (ScanStage.Scale, true));
        (await ReadVersion(first)).Should().Be(XbrlFactExtractionService.CurrentVersion);

        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, Document.MaxXbrlFactsAttempts - 1, 25);
        var second = await SeedUnread(2021);
        (await JsonDue()).Should().Equal(json.Id);
        (await CurrencyDue()).Should().Equal(json.Id);
        broken.Add(json.XbrlContentId);
        reads.Clear();
        scan.Failing = ScanStage.Currency;

        await worker.Run();

        scan.Take().Should().Equal((ScanStage.Json, false), (ScanStage.Currency, true));
        reads.Should().Equal(second.XbrlContentId);
        (await Attempts(json)).Should().Be((24, Document.MaxXbrlFactsAttempts - 1, 25));
        (await ReadVersion(second)).Should().Be(XbrlFactExtractionService.CurrentVersion);

        broken.Clear();
        reads.Clear();
        scan.Failing = null;

        await worker.Run();

        scan.Take()
            .Should()
            .Equal((ScanStage.Json, false), (ScanStage.Currency, false), (ScanStage.Scale, false));
        reads.Should().Equal(json.XbrlContentId);
        var version = XbrlFactExtractionService.CurrentVersion;
        // The tries spent before are gone, which only the currency list grants.
        (await Attempts(json))
            .Should()
            .Be((version, 0, version));

        await worker.Run();

        scan.Take().Should().BeEmpty();
        reads.Should().HaveCount(1);
    }

    // The first cycle lists the report, then loses the database before it can read it. Without a new list the next cycle
    // has no ground to read it on, and the filing behind it needs none.
    [Fact]
    public async Task Replay_JsonListOfAnEarlierFailedScan_IsNotTakenForThisOne()
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, 0, 25);
        await SettleCurrency(json, "EUR");
        var behind = await SeedUnread(2022);
        (await JsonDue()).Should().Equal(json.Id);
        (await CurrencyDue()).Should().BeEmpty();
        var scan = new ScanStages { Failing = ScanStage.Scale, SelectionFails = true };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var reads = new List<Guid?>();
        var worker = Worker(reader, RecordedFiles(reads, []), sweep: sweep);

        await Assert.ThrowsAnyAsync<Exception>(() => worker.Run());

        scan.Take()
            .Should()
            .Equal(
                (ScanStage.Json, false),
                (ScanStage.Currency, false),
                (ScanStage.Scale, true),
                (ScanStage.Selection, true)
            );
        reads.Should().BeEmpty();

        scan.SelectionFails = false;
        scan.Failing = ScanStage.Json;
        await worker.Run();

        scan.Take().Should().Equal((ScanStage.Json, true));
        reads.Should().Equal(behind.XbrlContentId);
        (await Attempts(json)).Should().Be((24, 0, 25));

        reads.Clear();
        scan.Failing = null;
        await worker.Run();
        await worker.Run();

        reads.Should().Equal(json.XbrlContentId);
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
    }

    // What this cycle's scan did list is read in this cycle, whatever stage fails after it.
    [Theory]
    [InlineData(ScanStage.Currency, false)]
    [InlineData(ScanStage.Scale, true)]
    public async Task Replay_LaterScanStageFails_ReadsWhatTheEarlierOnesListed(
        ScanStage failing,
        bool currencyRead
    )
    {
        var json = await PreviousJsonRead();
        await SetAttempts(json, 24, 0, 25);
        await SettleCurrency(json, "EUR");
        var currency = await Seed(
            2022,
            new EsefPerShareReport()
                .Money("Revenue", 2022, "6")
                .PerShare(Eps, 2022, "0,79")
                .Build(Lei, "EUR", "AED")
        );
        await SetAttempts(currency, 26, 0, 26);
        await Store(currency, 2022, 0.79m, FinancialFactSource.FilingXbrl, unit: "AED/shares");
        (await JsonDue()).Should().Equal(json.Id);
        (await CurrencyDue()).Should().Equal(currency.Id);
        var scan = new ScanStages { Failing = failing };
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var reads = new List<Guid?>();

        await Worker(reader, RecordedFiles(reads, []), sweep: sweep).Run();

        scan.Take().Last().Should().Be((failing, true));
        reads
            .Should()
            .Equal(
                currencyRead ? [json.XbrlContentId, currency.XbrlContentId] : [json.XbrlContentId]
            );
        (await ReadVersion(currency))
            .Should()
            .Be(currencyRead ? XbrlFactExtractionService.CurrentVersion : 26);
    }

    // Doubt about a stored currency gives a report new attempts once, in the read that settles currencies. Later cover
    // versions add none, whichever other replay still wants the report.
    [Theory]
    [InlineData(
        XbrlType.JsonXbrl,
        24,
        25,
        Document.MaxXbrlFactsAttempts,
        Document.MaxXbrlFactsAttempts
    )]
    [InlineData(
        XbrlType.JsonXbrl,
        24,
        26,
        Document.MaxXbrlFactsAttempts - 1,
        Document.MaxXbrlFactsAttempts
    )]
    [InlineData(XbrlType.JsonXbrl, 24, 28, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(
        XbrlType.InlineIxbrl,
        26,
        26,
        Document.MaxXbrlFactsAttempts,
        Document.MaxXbrlFactsAttempts
    )]
    [InlineData(XbrlType.InlineIxbrl, 26, 27, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(XbrlType.InlineIxbrl, 26, 28, Document.MaxXbrlFactsAttempts, 0)]
    public async Task Replay_CurrencyInDoubt_GivesNewAttemptsOnce(
        XbrlType type,
        int version,
        int attemptVersion,
        int attempts,
        int reads
    )
    {
        var report = await PreviousJsonRead();
        report.XbrlType = type;
        report.XbrlFactsVersion = version;
        report.XbrlFactsAttemptVersion = attemptVersion;
        report.XbrlFactsAttempts = attempts;
        await DbContext.SaveChangesAsync();

        await FailUntilNothingIsDue(report, reads);
    }

    // A stored "Common" asks for a read but brings no attempts of its own.
    [Theory]
    [InlineData(26, Document.MaxXbrlFactsAttempts, 0)]
    [InlineData(27, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(28, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(28, Document.MaxXbrlFactsAttempts, 0)]
    public async Task Replay_CommonTitleAlone_SpendsOnlyTheAttemptsLeft(
        int attemptVersion,
        int attempts,
        int reads
    )
    {
        var filing = await Seed(2025, Right().Build(Lei));
        filing.DocumentType = DocumentType.TenK;
        filing.XbrlFactsVersion = 26;
        filing.XbrlFactsAttemptVersion = attemptVersion;
        filing.XbrlFactsAttempts = attempts;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = filing.EquityIssuerId,
                TradingSymbol = "PLAIN",
                Title = "Common",
                AccessionNumber = filing.AccessionNumber,
                FiledDate = filing.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();

        await FailUntilNothingIsDue(filing, reads);
    }

    private async Task FailUntilNothingIsDue(Document report, int reads)
    {
        var version = report.XbrlFactsVersion;
        var files = Substitute.For<IFileManager>();
        files.OpenRead(Arg.Any<File>()).Returns(_ => new MemoryStream([1, 2, 3], writable: false));
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(reads).OpenRead(Arg.Any<File>());
        await DbContext.Entry(report).ReloadAsync();
        report.XbrlFactsVersion.Should().Be(version);
        report.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
    }

    [Fact]
    public async Task Replay_JsonAndStoredCommonTitle_ReadsOnceWithoutProvingTheTitle()
    {
        var json = await PreviousJsonRead();
        json.XbrlFactsVersion = 24;
        json.XbrlFactsAttempts = 0;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = json.EquityIssuerId,
                TradingSymbol = "PLAIN",
                Title = "Common",
                FullTitleDocumentId = json.Id,
                FullTitleXbrlContentId = json.XbrlContentId,
                AccessionNumber = json.AccessionNumber,
                FiledDate = json.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        (await JsonDue()).Should().Equal(json.Id);
        var files = StoredFiles();
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(1).OpenRead(Arg.Any<File>());
        (await ReadVersion(json)).Should().Be(29);
        (await JsonDue()).Should().BeEmpty();
        var registrations = new IssuerSecurityRegistrationRepository(DbContext);
        (await registrations.GetCommonTitlesReadInFull().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Replay_JsonKeepsFailing_OnlyGetsOneNewAllowance()
    {
        var json = await PreviousJsonRead();
        var files = Substitute.For<IFileManager>();
        files.OpenRead(Arg.Any<File>()).Returns(_ => new MemoryStream([1, 2, 3], writable: false));
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        await worker.Run();
        await worker.Run();
        await Worker(reader, files).Run();

        await files.Received(Document.MaxXbrlFactsAttempts).OpenRead(Arg.Any<File>());
        await DbContext.Entry(json).ReloadAsync();
        json.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        json.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        json.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.FirstMinorUnitReplayVersion);
        (await JsonDue()).Should().BeEmpty();

        // A new comparison for the other year must not give an exhausted replay another budget.
        await Extract(
            await Seed(2026, new EsefPerShareReport().PerShare(Eps, 2025, "0,06").Build(Lei))
        );
        await DbContext.Entry(json).ReloadAsync();
        json.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        (await JsonDue()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_InterruptedJsonRead_DoesNotStampOrSpendAnAttempt(bool cancel)
    {
        var json = await PreviousJsonRead();
        // Only the disputed line asks for a read.
        await SettleCurrency(json, "EUR");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async call =>
            {
                if (cancel)
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
                // Another process replaces the file and has read the new one by the time this read ends.
                await using var replacement = Fixture.CreateDbContext();
                await replacement
                    .Set<Document>()
                    .Where(d => d.Id == json.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters
                            .SetProperty(d => d.XbrlContentId, json.ContentId)
                            // Not inline: a parked inline report is due again on its own account.
                            .SetProperty(d => d.XbrlType, XbrlType.StandaloneXbrl)
                            .SetProperty(d => d.XbrlFactsVersion, 29)
                            .SetProperty(d => d.XbrlFactsAttempts, 0)
                    );
                return new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false);
            });
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.Run(stop.Token));
        else
            await worker.Run(stop.Token);

        await files.Received(1).OpenRead(Arg.Any<File>());
        await DbContext.Entry(json).ReloadAsync();
        // A cancelled read gives back what it took. A replaced file keeps what its new capture was stored with.
        (json.XbrlFactsVersion, json.XbrlFactsAttempts)
            .Should()
            .Be(
                cancel
                    ? (
                        XbrlFactExtractionService.FirstMinorUnitReplayVersion,
                        Document.MaxXbrlFactsAttempts
                    )
                    : (29, 0)
            );
        if (cancel)
            json.XbrlFactsAttemptVersion.Should()
                .Be(XbrlFactExtractionService.MinorUnitReplayVersion);
        (await Stored(json)).Should().Equal((2025, 60m));
        (await JsonDue()).Should().Equal(cancel ? [json.Id] : []);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("form")]
    [InlineData("capture")]
    [InlineData("accession")]
    [InlineData("document")]
    [InlineData("rule")]
    [InlineData("fault")]
    [InlineData("follow")]
    public async Task Replay_JsonRequiresMatchingLiveDocumentAndRefusal(string changed)
    {
        var json = await PreviousJsonRead();
        var row = await DbContext.Set<FinancialFactRefusal>().SingleAsync();
        switch (changed)
        {
            case "archive":
                DbContext.Add(
                    new SecArchiveDocument
                    {
                        DocumentId = json.Id,
                        AccessionNumber = "0000000001-26-000001",
                        FilerCik = "1",
                        Form = "20-F",
                    }
                );
                break;
            case "form":
                json.DocumentType = DocumentType.TenK;
                break;
            case "capture":
                json.XbrlStatus = XbrlCaptureStatus.NotPresent;
                break;
            case "accession":
                row.AccessionNumber = "different";
                break;
            case "document":
                row.DocumentId = Guid.NewGuid();
                break;
            case "rule":
                row.Rule = "Other";
                break;
            case "fault":
                row.Evidence = """{"fault":"MinorUnit"}""";
                break;
            case "follow":
                row.Evidence = """{"fault":"UnscaledCopy","proof":"InlineCopy"}""";
                break;
        }
        await DbContext.SaveChangesAsync();

        (await JsonDue()).Should().BeEmpty();
    }

    // Other lanes compare the copies of one report, filed weeks apart in different registers, so one pass has to
    // settle them all, whatever other reports stand between them.
    [Fact]
    public async Task Replay_CopiesOfOneReportInAnotherCurrency_AreAllCleanedInOnePass()
    {
        string Envelope(int year) =>
            new EsefPerShareReport()
                .Money("Revenue", year, "6")
                .PerShare(Eps, year, "0,79")
                .Build(Lei, "EUR", "AED");
        var reports = new List<Document>
        {
            await Seed(2025, Envelope(2025)),
            await Seed(2024, Envelope(2024)),
            await Seed(2025, Envelope(2025), edition: 1),
        };
        // The other year's report was filed between the two copies.
        reports[1].ReportingDate = new DateOnly(2026, 6, 30);
        reports[2].ReportingDate = new DateOnly(2026, 8, 31);
        await DbContext.SaveChangesAsync();
        foreach (var report in reports)
        {
            await Extract(report);
            await Store(
                report,
                report.ReportingForDate.Year,
                0.79m,
                FinancialFactSource.CompanyFacts,
                unit: "AED/shares"
            );
            report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion - 1;
        }
        await DbContext.SaveChangesAsync();
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, StoredFiles()).Run();

        foreach (var report in reports)
        {
            (await Facts(report)).Should().ContainSingle().Which.Unit.Should().Be("EUR/shares");
            (await ReadVersion(report)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        }
    }

    // Both files fit in one batch and the copy comes first, so it is sent back once the queue is already drained.
    [Fact]
    public async Task Replay_JsonCopyReadBeforeItsInlineFileInOneBatch_EndsThePassInTheSameState()
    {
        const string dividend = EsefPerShareReport.Dividend;
        var inline = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .Text("Dividend per share, EUR")
                .PerShare(dividend, 2025, "0,29")
                .Build(Lei, "EUR", "AED")
        );
        var json = await Seed(
            2025,
            Json(2025, "0.29", profit: 6)
                .Replace($"ifrs-full:{Eps}", $"ifrs-full:{dividend}")
                .Replace("iso4217:EUR/xbrli:shares", "iso4217:AED/xbrli:shares"),
            XbrlType.JsonXbrl
        );
        json.ReportingDate = inline.ReportingDate.AddDays(1);
        await StoreConcept(dividend);
        foreach (var report in new[] { inline, json })
        {
            await Store(
                report,
                2025,
                0.29m,
                FinancialFactSource.CompanyFacts,
                dividend,
                "AED/shares"
            );
            report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion - 1;
        }
        await DbContext.SaveChangesAsync();
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, StoredFiles(), batchSize: 10).Run();

        foreach (var report in new[] { inline, json })
        {
            (await Facts(report, dividend))
                .Should()
                .ContainSingle()
                .Which.Unit.Should()
                .Be("EUR/shares");
            (await ReadVersion(report)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        }
    }

    // Rows a test has just stored are recent and have no money beside them, which is what the currency replay looks for.
    // Money in the figure's own currency and rows from before any restatement leave it nothing to ask.
    private async Task SettleCurrency(Document report, string currency)
    {
        await StoreIfMissing("Revenue");
        await Store(report, 2025, 1m, FinancialFactSource.FilingXbrl, "Revenue", currency);
        await DbContext
            .Set<FinancialFact>()
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(
                    f => f.CreationTime,
                    new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
                )
            );
    }

    private Task<List<Guid>> CurrencyDue() =>
        PerShareCurrencyReplay.Due(
            DbContext,
            new DocumentRepository(DbContext).GetLiveDocuments(),
            CancellationToken.None
        );

    private Task<List<Guid>> JsonDue() =>
        PerShareScaleReplay
            .JsonLines(DbContext, new DocumentRepository(DbContext).GetLiveDocuments())
            .Select(d => d.Id)
            .ToListAsync();

    private async Task SetAttempts(Document report, int version, int attempts, int attemptVersion)
    {
        report.XbrlFactsVersion = version;
        report.XbrlFactsAttempts = attempts;
        report.XbrlFactsAttemptVersion = attemptVersion;
        await DbContext.SaveChangesAsync();
    }

    private async Task<(int Version, int Attempts, int AttemptVersion)> Attempts(Document report)
    {
        var row = await DbContext
            .Set<Document>()
            .AsNoTracking()
            .SingleAsync(d => d.Id == report.Id);
        return (row.XbrlFactsVersion, row.XbrlFactsAttempts, row.XbrlFactsAttemptVersion);
    }

    // A filing nothing has read yet, filed before every other one here, so it comes last.
    private async Task<Document> SeedUnread(int year)
    {
        var report = await Seed(
            year,
            new EsefPerShareReport().PerShare(Eps, year, "1,10").Build(Lei)
        );
        report.XbrlFactsVersion = 0;
        await DbContext.SaveChangesAsync();
        return report;
    }

    private static IFileManager FailingFor(Document report, Action onRead)
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call =>
            {
                var file = (File)call[0];
                if (file.Id != report.XbrlContentId)
                    return new MemoryStream(file.FileContent.Bytes, writable: false);
                onRead();
                return new MemoryStream([1, 2, 3], writable: false);
            });
        return files;
    }

    private static IFileManager RecordedFiles(List<Guid?> reads, HashSet<Guid?> broken)
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call =>
            {
                var file = (File)call[0];
                reads.Add(file.Id);
                return new MemoryStream(
                    broken.Contains(file.Id) ? [1, 2, 3] : file.FileContent.Bytes,
                    writable: false
                );
            });
        return files;
    }

    public enum ScanStage
    {
        Json,
        Currency,
        Scale,

        // Not part of the scan: the query that picks the documents to read after it.
        Selection,
    }

    // Records the stages the worker's scan reaches, in order, and throws at the chosen one. Each is told by what only its
    // query reads, so a failure never stands for another stage.
    private sealed class ScanStages : DbCommandInterceptor
    {
        private readonly List<(ScanStage Stage, bool Threw)> _reached = [];

        public ScanStage? Failing { get; set; }
        public bool SelectionFails { get; set; }

        /// <summary>The stages reached since the last call.</summary>
        public List<(ScanStage Stage, bool Threw)> Take()
        {
            var reached = _reached.ToList();
            _reached.Clear();
            return reached;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            var stage = StageOf(command);
            var fails = stage == ScanStage.Selection ? SelectionFails : stage == Failing;
            // The selection runs once a batch, so only its failure is worth a place in the record.
            if (stage != null && (fails || stage != ScanStage.Selection))
                _reached.Add((stage.Value, fails));
            if (stage != null && fails)
                throw new TimeoutException($"The {stage} query took too long.");
            return ValueTask.FromResult(result);
        }

        private static ScanStage? StageOf(DbCommand command)
        {
            var sql = command.CommandText;
            // The lookup for a batch asks the same tables, after the scan.
            if (sql.Contains(AttemptEntitlementReader.QueryTag))
                return null;
            if (sql.Contains("\"ReportingDate\" DESC"))
                return ScanStage.Selection;
            if (sql.Contains("\"FinancialFactRefusal\""))
                return ScanStage.Json;
            // The scale scan starts by selecting older JSON copies before reading its fact batches.
            if (
                sql.Contains("\"Document\"")
                && sql.Contains("\"XbrlFactsVersion\"")
                && command
                    .Parameters.Cast<DbParameter>()
                    .Any(parameter =>
                        parameter.Value is int version
                        && version == XbrlFactExtractionService.PerShareScaleReplayVersion
                    )
            )
                return ScanStage.Scale;
            return sql.Contains("___/shares") && sql.Contains("\"CreationTime\"")
                ? ScanStage.Currency
                : null;
        }
    }

    private static IFileManager StoredFiles()
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return files;
    }

    private ReplayWorker Worker(
        EquiblesFinancialDbContext reader,
        IFileManager files,
        int batchSize = 1,
        EquiblesFinancialDbContext sweep = null
    )
    {
        sweep ??= DbContext;
        var scope = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), reader),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(reader)),
            (typeof(EquityListingRepository), new EquityListingRepository(reader))
        );
        var gate = new BalanceSheetRefusalGate(scope, NullLogger<BalanceSheetRefusalGate>());
        var service = new XbrlFactExtractionService(
            scope,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>(),
            trackingContext: sweep
        );
        return new ReplayWorker(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), sweep),
                (typeof(DocumentRepository), new DocumentRepository(sweep)),
                (typeof(XbrlFactExtractionService), service),
                (typeof(BalanceSheetRefusalGate), gate)
            ),
            batchSize
        );
    }

    private sealed class ReplayWorker(IServiceScopeFactory scope, int batchSize)
        : XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            scope,
            new ErrorReporter(scope, NullLogger<ErrorReporter>()),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = batchSize })
        )
    {
        public Task Run(CancellationToken token = default) => DoWork(token);
    }
}
