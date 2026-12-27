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

    [Fact]
    public async Task Replay_InlineAttemptedAtVersion24_KeepsItsRemainingAttempts()
    {
        var right = await Seed(2024, Right().Build(Lei));
        await Stamp(right);
        var larger = await Seed(2025, Scaled().Build(Lei));
        larger.XbrlFactsVersion = 23;
        larger.XbrlFactsAttemptVersion = 24;
        larger.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts - 1;
        await StoreConcept();
        await Store(right, 2024, -0.0214m, FinancialFactSource.FilingXbrl, unit: "AUD/shares");
        await Store(larger, 2024, -2.14m, FinancialFactSource.FilingXbrl, unit: "AUD/shares");
        (await Due()).Should().Equal(larger.Id);

        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(new byte[] { 1, 2, 3 });
        await using var reader = Fixture.CreateDbContext();

        await Worker(reader, files).Run();
        await Worker(reader, files).Run();

        await files.Received(1).GetContent(Arg.Any<File>());
        (await Due()).Should().BeEmpty();
        (await ReadVersion(larger)).Should().Be(23);
    }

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
                            .SetProperty(d => d.XbrlType, XbrlType.InlineIxbrl)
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

    private ReplayWorker Worker(EquiblesFinancialDbContext reader, IFileManager files)
    {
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
            trackingContext: DbContext
        );
        return new ReplayWorker(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), DbContext),
                (typeof(DocumentRepository), new DocumentRepository(DbContext)),
                (typeof(XbrlFactExtractionService), service),
                (typeof(BalanceSheetRefusalGate), gate)
            )
        );
    }

    private sealed class ReplayWorker(IServiceScopeFactory scope)
        : XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            scope,
            new ErrorReporter(scope, NullLogger<ErrorReporter>()),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 1 })
        )
    {
        public Task Run(CancellationToken token = default) => DoWork(token);
    }
}
