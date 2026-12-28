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

        await files.Received(1).GetContent(Arg.Any<File>());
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
        await files.Received(1).GetContent(Arg.Any<File>());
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
        files
            .GetContent(Arg.Any<File>())
            .Returns(GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(Json(2030, "60"))));
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        await worker.Run();
        await worker.Run();

        await files.Received(1).GetContent(Arg.Any<File>());
        (await Ledger()).Should().HaveCount(1);
        (await ReadVersion(json)).Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await JsonDue()).Should().BeEmpty();
    }

    // A later SEC cover reader cannot reopen a completed JSON read or replenish its failures.
    [Theory]
    [InlineData(25, 0, 0)]
    [InlineData(24, Document.MaxXbrlFactsAttempts, 0)]
    [InlineData(24, Document.MaxXbrlFactsAttempts - 1, 1)]
    public async Task Replay_JsonAttemptedAtVersion25_KeepsItsRemainingAttempts(
        int version,
        int attempts,
        int remaining
    )
    {
        var json = await PreviousJsonRead();
        await SettleCurrency(json, "EUR");
        json.XbrlFactsVersion = version;
        json.XbrlFactsAttemptVersion = 25;
        json.XbrlFactsAttempts = attempts;
        await DbContext.SaveChangesAsync();
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(new byte[] { 1, 2, 3 });
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(remaining).GetContent(Arg.Any<File>());
        (await JsonDue()).Should().BeEmpty();
        (await ReadVersion(json)).Should().Be(version);
    }

    // Doubt about a stored currency gives a report new attempts once, in the read that settles currencies. Later cover
    // versions add none, whichever other replay still wants the report.
    [Theory]
    [InlineData(
        XbrlType.JsonXbrl,
        24,
        25,
        Document.MaxXbrlFactsAttempts - 1,
        Document.MaxXbrlFactsAttempts
    )]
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
    [InlineData(XbrlType.JsonXbrl, 24, 27, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(XbrlType.JsonXbrl, 24, 28, Document.MaxXbrlFactsAttempts - 1, 1)]
    [InlineData(XbrlType.JsonXbrl, 24, 27, Document.MaxXbrlFactsAttempts, 0)]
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

    // The first scan lists no doubtful currency and then fails. The report comes later, and the second scan fails before
    // it can look at it, so that empty list must not cost the report the attempts the currency replay owes it.
    [Fact]
    public async Task Replay_CurrencyListOfAFailedScan_DoesNotSettleALaterReport()
    {
        var scan = new FailingPerShareScan();
        await using var sweep = Fixture.CreateDbContext(options => options.AddInterceptors(scan));
        await using var reader = Fixture.CreateDbContext();
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(new byte[] { 1, 2, 3 });
        var worker = Worker(reader, files, workerContext: sweep);
        await worker.Run();
        scan.Failures.Should().Be(1);
        var json = await PreviousJsonRead();
        json.XbrlFactsVersion = 24;
        json.XbrlFactsAttemptVersion = 25;
        json.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts - 1;
        await DbContext.SaveChangesAsync();

        await worker.Run();
        scan.Failures.Should().Be(2);
        scan.Stopped = true;
        await worker.Run();

        await files.Received(Document.MaxXbrlFactsAttempts).GetContent(Arg.Any<File>());
    }

    private sealed class FailingPerShareScan : DbCommandInterceptor
    {
        public bool Stopped { get; set; }
        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Stopped || !command.CommandText.Contains("___/shares"))
                return ValueTask.FromResult(result);
            Failures++;
            throw new TimeoutException("The scan took too long.");
        }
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
        files.GetContent(Arg.Any<File>()).Returns(new byte[] { 1, 2, 3 });
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(reads).GetContent(Arg.Any<File>());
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

        await files.Received(1).GetContent(Arg.Any<File>());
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
        files.GetContent(Arg.Any<File>()).Returns(new byte[] { 1, 2, 3 });
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        await worker.Run();
        await worker.Run();
        await Worker(reader, files).Run();

        await files.Received(Document.MaxXbrlFactsAttempts).GetContent(Arg.Any<File>());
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
        await SettleCurrency(json, "EUR");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(async call =>
            {
                if (cancel)
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
                await using var replacement = Fixture.CreateDbContext();
                await replacement
                    .Set<Document>()
                    .Where(d => d.Id == json.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters
                            .SetProperty(d => d.XbrlContentId, json.ContentId)
                            // Not inline: a parked inline report is due again on its own account.
                            .SetProperty(d => d.XbrlType, XbrlType.StandaloneXbrl)
                    );
                return ((File)call[0]).FileContent.Bytes;
            });
        await using var reader = Fixture.CreateDbContext();
        var worker = Worker(reader, files);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.Run(stop.Token));
        else
            await worker.Run(stop.Token);

        await files.Received(1).GetContent(Arg.Any<File>());
        await DbContext.Entry(json).ReloadAsync();
        json.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.FirstMinorUnitReplayVersion);
        json.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.MinorUnitReplayVersion);
        json.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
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

    // Money in the figures' own currency and rows older than any restatement leave the currency replay nothing to ask.
    private async Task SettleCurrency(Document report, string currency)
    {
        await StoreConcept("Revenue");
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

    private Task<List<Guid>> JsonDue() =>
        PerShareScaleReplay
            .JsonLines(DbContext, new DocumentRepository(DbContext).GetLiveDocuments())
            .Select(d => d.Id)
            .ToListAsync();

    private static IFileManager StoredFiles()
    {
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => ((File)call[0]).FileContent.Bytes);
        return files;
    }

    private ReplayWorker Worker(
        EquiblesFinancialDbContext reader,
        IFileManager files,
        int batchSize = 1,
        EquiblesFinancialDbContext workerContext = null
    )
    {
        workerContext ??= DbContext;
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
            trackingContext: workerContext
        );
        return new ReplayWorker(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), workerContext),
                (typeof(DocumentRepository), new DocumentRepository(workerContext)),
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
