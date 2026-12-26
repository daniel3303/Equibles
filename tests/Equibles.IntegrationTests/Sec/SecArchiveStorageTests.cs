using System.Data.Common;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.Repositories;
using Equibles.Messaging.Contracts.Sec;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Pgvector;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public partial class SecArchiveStorageTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string ArchiveCik = "0001234567";
    private const string OtherCik = "0007654321";
    private const string First = "0001234567-24-000001";
    private const string Second = "0001234567-24-000002";
    private const string Third = "0001234567-24-000003";
    private const string Fourth = "0001234567-24-000004";
    private const string Fifth = "0001234567-24-000005";

    private static readonly DateOnly Filed = new(2024, 1, 10);
    private static readonly DateOnly Period = new(2023, 12, 31);
    private static readonly DateTime PriorSync = new(2024, 1, 12, 0, 0, 0, DateTimeKind.Utc);
    private static readonly SecArchiveSelection Selection = new(["1234567"], ["8-K"], Filed, Filed);

    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly ISendEndpoint _endpoint = Substitute.For<ISendEndpoint>();

    [Fact]
    public async Task Run_CommitsNormalContentAndSendsOnlyArchiveMessage()
    {
        var issuer = await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        var sends = CaptureSends(async message =>
        {
            await using var verify = Fixture.CreateDbContext();
            var persisted = await verify
                .Set<SecArchiveDocument>()
                .AnyAsync(a => a.DocumentId == message.DocumentId);
            persisted.Should().BeTrue();
        });
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var result = await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(Selection, Budget(), new());

        result.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.Complete);
        result.Storage.StoredAccessions.Should().Equal(First);
        result.Storage.MissingAccessions.Should().BeEmpty();

        await using var fresh = Fixture.CreateDbContext();
        var document = await fresh
            .Set<Document>()
            .Include(d => d.Content.FileContent)
            .SingleAsync();
        var archive = await fresh.Set<SecArchiveDocument>().SingleAsync();
        document.EquityIssuerId.Should().Be(issuer.Id);
        document.DocumentType.Should().Be(DocumentType.EightK);
        document.ReportingDate.Should().Be(Filed);
        document.ReportingForDate.Should().Be(Period);
        document.Items.Should().Be("2.02,9.01");
        document.AcceptedAt.Should().Be(new DateTime(2024, 1, 10, 19, 30, 0, DateTimeKind.Utc));
        Encoding.UTF8.GetString(document.Content.FileContent.Bytes).Should().Contain("Filing text");
        document.AsFiledHtmlContentId.Should().NotBeNull();
        document.AsFiledPdfContentId.Should().BeNull();
        document.XbrlContentId.Should().NotBeNull();
        var sync = await fresh.Set<CompanyFilingSyncState>().SingleAsync();
        sync.LastSyncedAt.Should().Be(PriorSync);
        (await fresh.Set<FailedFilingIngest>().SingleAsync()).AttemptCount.Should().Be(4);
        var savedIssuer = await fresh.Set<EquityIssuer>().SingleAsync();
        savedIssuer.SecRegistrantProfileReadOn.Should().Be(Filed);

        archive.SentAt.Should().NotBeNull();
        sends
            .Should()
            .Equal(
                (
                    new SecArchiveDocumentSaved(
                        document.Id,
                        issuer.Id,
                        "1234567",
                        First,
                        "8-K",
                        Filed
                    ),
                    (Guid?)document.Id
                )
            );
        handler.Documents.Should().Equal(First);
        handler.OtherRequests.Should().BeEmpty();
        await AssertOnlyArchiveRoute();
    }

    [Fact]
    public async Task Run_SendLossAndMissingDocument_ResumeAndReplayUseDurableIdentity()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First), new(Second), new(Third, Body: null)]);
        var sends = CaptureSends(_ =>
            throw new InvalidOperationException("Simulated lost send ack")
        );
        var state = new SecArchiveResumeState();

        await using (var provider = Services(handler))
        await using (var scope = provider.CreateAsyncScope())
        {
            var result = await scope
                .ServiceProvider.GetRequiredService<SecArchiveStorage>()
                .Run(Selection, Budget(), state);
            result.Storage.StoredAccessions.Should().Equal(First, Second);
            result.Storage.MissingAccessions.Should().Equal(Third);
        }

        await using (var committed = Fixture.CreateDbContext())
        {
            (await committed.Set<SecArchiveDocument>().CountAsync(a => a.SentAt == null))
                .Should()
                .Be(2);
            (await committed.Set<Document>().CountAsync()).Should().Be(2);
        }

        var recoveredSends = CaptureSends();
        await using var restarted = Services(handler);
        await using var restartScope = restarted.CreateAsyncScope();
        var services = restartScope.ServiceProvider;
        var storage = services.GetRequiredService<SecArchiveStorage>();
        var resumed = await storage.Run(Selection, Budget(), new(state.GetCheckpoint()));
        resumed.Storage.MissingAccessions.Should().Equal(Third);
        handler.Documents.Should().Equal(First, Second, Third);

        var sender = services.GetRequiredService<SecArchiveMessageSender>();
        var wrongForm = await sender.ReplayPending(Selection with { Forms = ["8-K/A"] }, 1);
        wrongForm.Examined.Should().Be(0);
        var onlySecond = await sender.ReplayPending(Selection, 1, [Second.Replace("-", "")]);
        onlySecond.Examined.Should().Be(1);
        onlySecond.Sent.Should().Be(1);
        onlySecond.LastExaminedAccession.Should().Be(Second);
        var remaining = await sender.ReplayPending(Selection, 1);
        remaining.Examined.Should().Be(1);
        remaining.Sent.Should().Be(1);
        remaining.LastExaminedAccession.Should().Be(First);
        (await sender.ReplayPending(Selection, 1)).Examined.Should().Be(0);
        recoveredSends.Should().Equal(sends[1], sends[0]);

        await using var fresh = Fixture.CreateDbContext();
        (await fresh.Set<SecArchiveDocument>().CountAsync(a => a.SentAt != null)).Should().Be(2);
        (await fresh.Set<Document>().CountAsync()).Should().Be(2);
        await AssertOnlyArchiveRoute();
    }

    [Fact]
    public async Task Store_MissingListedFilingDate_LeavesDocumentUnacknowledged()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([]);
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var entry = Entry(First);
        entry = entry with { Filing = entry.Filing with { FilingDate = null } };
        var body = Encoding.UTF8.GetBytes(Submission().Replace("<FILING-DATE>20240110", ""));

        var outcome = await scope
            .ServiceProvider.GetRequiredService<SecArchiveDocumentStore>()
            .Store(entry, body, new HashSet<string> { "1234567" }, default);

        outcome.Stored.Should().BeFalse();
        outcome.NewDocumentId.Should().BeNull();
        (await DbContext.Set<Document>().AnyAsync()).Should().BeFalse();
        (await DbContext.Set<SecArchiveDocument>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_ConcurrentArchiveWrites_CommitOnlyOneDocumentAndProvenanceRow(
        bool differentLocators
    )
    {
        await SeedIssuer();
        if (differentLocators)
            await SeedOtherIssuer();
        using var handler = new ArchiveHttp([]);
        await using var provider = Services(handler);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var entry = new SecArchiveListingEntry(
            "0001234567",
            new(First, Filed, Period, "8-K", "filing.htm", null, "2.02,9.01", null, null)
        );
        var secondCik = differentLocators ? OtherCik : ArchiveCik;
        var selected = new HashSet<string> { "1234567", "7654321" };
        var body = Encoding.UTF8.GetBytes(Submission());
        var secondBody = Encoding.UTF8.GetBytes(Submission(cik: secondCik));

        var outcomes = await Task.WhenAll(
            first
                .ServiceProvider.GetRequiredService<SecArchiveDocumentStore>()
                .Store(entry, body, selected, default),
            second
                .ServiceProvider.GetRequiredService<SecArchiveDocumentStore>()
                .Store(entry with { Cik = secondCik }, secondBody, selected, default)
        );

        outcomes.Should().OnlyContain(outcome => outcome.Stored);
        outcomes.Where(outcome => outcome.NewDocumentId.HasValue).Should().ContainSingle();
        var committed = await DbContext.Set<SecArchiveDocument>().SingleAsync();
        if (differentLocators)
        {
            var (losingLocator, ownerBody) =
                committed.FilerCik == "1234567" ? (OtherCik, body) : (ArchiveCik, secondBody);
            var lateCallback = await second
                .ServiceProvider.GetRequiredService<SecArchiveDocumentStore>()
                .Store(entry with { Cik = losingLocator }, ownerBody, selected, default);
            lateCallback.Stored.Should().BeTrue();
            lateCallback.NewDocumentId.Should().BeNull();
        }
        (await DbContext.Set<Document>().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_LiveAndArchiveOverlap_OnlyFirstCommittedOwnerWrites(bool archiveFirst)
    {
        var issuer = await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        var sends = CaptureSends();
        var barrier = new CommitBarrier();
        var contender = new LockObserved();
        await using var winnerProvider = Services(handler, barrier);
        await using var contenderProvider = Services(handler, contender);
        await using var winnerScope = winnerProvider.CreateAsyncScope();
        await using var contenderScope = contenderProvider.CreateAsyncScope();
        var liveServices = (archiveFirst ? contenderScope : winnerScope).ServiceProvider;
        var archiveServices = (archiveFirst ? winnerScope : contenderScope).ServiceProvider;
        var live = liveServices.GetRequiredService<DocumentPersistenceService>();
        var archive = archiveServices.GetRequiredService<SecArchiveStorage>();
        var compact = First.Replace("-", "");
        (await live.Exists(issuer, DocumentType.EightK, Filed, Period, compact)).Should().BeFalse();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        Task SaveLive() =>
            live.Save(
                issuer,
                "Live text"u8.ToArray(),
                "live.txt",
                DocumentType.EightK,
                Filed,
                Period,
                "https://example.test/live",
                compact,
                cancellationToken: timeout.Token
            );

        Task<SecArchiveStorageResult> SaveArchive() =>
            archive.Run(Selection, Budget(), new(), timeout.Token);

        Task first = archiveFirst ? SaveArchive() : SaveLive();
        Task second = null;
        try
        {
            await barrier.BeforeCommit.Task.WaitAsync(timeout.Token);
            second = archiveFirst ? SaveLive() : SaveArchive();
            var contenderPid = await contender.BeforeLock.Task.WaitAsync(timeout.Token);
            await using var observer = Fixture.CreateDbContext();
            while (
                !await observer
                    .Database.SqlQuery<bool>(
                        $"""
                        SELECT EXISTS (
                            SELECT 1 FROM pg_locks
                            WHERE pid = {contenderPid} AND locktype = 'advisory' AND NOT granted
                        ) AS "Value"
                        """
                    )
                    .SingleAsync(timeout.Token)
            )
                await Task.Delay(10, timeout.Token);

            second.IsCompleted.Should().BeFalse();
        }
        finally
        {
            barrier.AllowCommit.TrySetResult();
            await Task.WhenAll(first, second ?? Task.CompletedTask);
        }

        await using var verify = Fixture.CreateDbContext();
        var document = await verify.Set<Document>().SingleAsync();
        var provenance = await verify.Set<SecArchiveDocument>().ToListAsync();
        var liveEvents = _bus.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<DocumentSaved>());
        (await verify.Set<File>().CountAsync()).Should().Be(archiveFirst ? 3 : 1);
        if (archiveFirst)
        {
            provenance.Should().ContainSingle().Which.DocumentId.Should().Be(document.Id);
            document.AccessionNumber.Should().Be(First);
            liveEvents.Should().BeEmpty();
            sends.Should().ContainSingle().Which.MessageId.Should().Be(document.Id);
        }
        else
        {
            provenance.Should().BeEmpty();
            document.AccessionNumber.Should().Be(compact);
            liveEvents.Should().ContainSingle().Which.DocumentId.Should().Be(document.Id);
            sends.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("departed", false, false)]
    [InlineData("departed", true, false)]
    [InlineData("deferred", false, false)]
    [InlineData("deferred", true, true)]
    [InlineData("ordinary", false, false)]
    [InlineData("ordinary-bus-loss", false, false)]
    public async Task Scraper_ArchiveCommitsAfterLivePreflight_ReportsActualSaveOutcome(
        string pass,
        bool sameIssuer,
        bool archiveBeforeRetry
    )
    {
        var archiveIssuer = await SeedIssuer(withListing: sameIssuer);
        var liveIssuer = sameIssuer ? archiveIssuer : await SeedOtherIssuer(withListing: true);
        var sends = CaptureSends();
        if (pass == "ordinary-bus-loss")
        {
            _bus.Publish(Arg.Any<DocumentSaved>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("Lost live publish")));
        }
        using var handler = new ArchiveHttp([new(First)]);
        await using var archiveProvider = Services(handler);
        await using var archiveScope = archiveProvider.CreateAsyncScope();
        var storage = archiveScope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var filing = new FilingData
        {
            Cik = liveIssuer.Cik,
            AccessionNumber = First,
            FilingDate = Filed,
            ReportDate = Period,
            Form = "8-K",
            PrimaryDocument = "filing.htm",
            DocumentUrl = "https://example.test/live",
        };
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyMetadata(liveIssuer.Cik)
            .Returns(new CompanyMetadata { FilerCik = liveIssuer.Cik });
        edgar.GetCompanyFilings(liveIssuer.Cik, "8-K", null, Filed).Returns([filing]);
        edgar.GetCompanyFilings(liveIssuer.Cik, "8-K").Returns([filing]);
        edgar
            .GetDocumentContent(filing)
            .Returns(async _ =>
            {
                var stored = await storage.Run(Selection, Budget(), new());
                stored.Storage.StoredAccessions.Should().Equal(First);
                return Submission("<p>Live filing text</p>", cik: liveIssuer.Cik);
            });
        await using var liveProvider = Services(
            handler,
            configure: services => AddScraperServices(services, edgar)
        );
        var scraper = CreateScraper(liveProvider, [DocumentType.EightK]);
        var result = new ScrapingResult();
        if (pass == "deferred")
        {
            result.DeferredFilings.Add(
                new(liveIssuer, filing, DocumentType.EightK, liveIssuer.Cik)
            );
        }
        if (archiveBeforeRetry)
            await storage.Run(Selection, Budget(), new());

        var (method, arguments) = pass switch
        {
            "deferred" => ("RetryDeferredFilings", new object[] { result, CancellationToken.None }),
            "departed" => ("ProcessDepartedFilerTarget", [liveIssuer, Filed, result]),
            _ => ("ProcessCompanyDocumentsWithScope", [liveIssuer, result]),
        };
        await (Task)
            typeof(DocumentScraper)
                .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(scraper, arguments)!;

        var savedLive = pass is "ordinary" or "ordinary-bus-loss";
        result.ErrorMessages.Should().BeEmpty();
        result.DocumentsAdded.Should().Be(savedLive ? 1 : 0);
        result.DocumentsSkipped.Should().Be(savedLive ? 0 : 1);
        await edgar.Received(archiveBeforeRetry ? 0 : 1).GetDocumentContent(filing);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<Document>().CountAsync()).Should().Be(savedLive ? 2 : 1);
        (await verify.Set<SecArchiveDocument>().CountAsync()).Should().Be(1);
        (await verify.Set<FailedFilingIngest>().CountAsync()).Should().Be(savedLive ? 0 : 1);
        _bus.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<DocumentSaved>())
            .Select(message => message.CommonStockId)
            .Should()
            .Equal(savedLive ? [liveIssuer.Id] : []);
        sends.Should().ContainSingle();
    }

    [Fact]
    public async Task Scraper_MetadataFallback_UsesLatestLiveAnnualPeriod()
    {
        var issuer = await SeedIssuer(withListing: true);
        var live = new Document
        {
            EquityIssuerId = issuer.Id,
            DocumentType = DocumentType.TenK,
            Content = new File
            {
                Name = "live",
                Extension = "txt",
                ContentType = "text/plain",
            },
            ReportingDate = new(2023, 10, 4),
            ReportingForDate = new(2023, 9, 30),
            AccessionNumber = "0001234567-23-000001",
        };
        var archived = new Document
        {
            EquityIssuerId = issuer.Id,
            DocumentType = DocumentType.TenK,
            Content = new File
            {
                Name = "archive",
                Extension = "txt",
                ContentType = "text/plain",
            },
            ReportingDate = Filed,
            ReportingForDate = Period,
            AccessionNumber = First,
        };
        DbContext.AddRange(
            live,
            archived,
            new SecArchiveDocument
            {
                Document = archived,
                AccessionNumber = archived.AccessionNumber,
                FilingDate = archived.ReportingDate,
                Form = "10-K",
                FilerCik = "1234567",
            }
        );
        await DbContext.SaveChangesAsync();

        using var handler = new ArchiveHttp([]);
        var edgar = Substitute.For<ISecEdgarClient>();
        await using var provider = Services(
            handler,
            configure: services => AddScraperServices(services, edgar)
        );
        var scraper = CreateScraper(provider, []);
        var result = new ScrapingResult();

        await (Task)
            typeof(DocumentScraper)
                .GetMethod(
                    "ProcessCompanyDocumentsWithScope",
                    BindingFlags.Instance | BindingFlags.NonPublic
                )!
                .Invoke(scraper, [issuer, result])!;

        await using var verify = Fixture.CreateDbContext();
        var persisted = await verify.Set<EquityIssuer>().SingleAsync(i => i.Id == issuer.Id);
        persisted.FiscalYearEndMonth.Should().Be(9);
        persisted.FiscalYearEndDay.Should().Be(30);
        (await new DocumentRepository(verify).GetByIssuerId(issuer.Id).CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Run_ListingMovesToAnotherFiler_RequiresSelectedArchiveProvenance(
        bool originalFilerSelected,
        bool originalIsArchive
    )
    {
        var original = await SeedIssuer();
        await SeedOtherIssuer();
        var sends = CaptureSends();
        var selected = Selection with { Ciks = ["1234567", "7654321"] };
        var state = new SecArchiveResumeState();
        if (!originalIsArchive)
            await SeedExisting(original.Id, First, "https://example.test/live");
        using var originalListing = new ArchiveHttp([new(First)], [ArchiveCik, OtherCik]);
        await using var first = Services(originalListing);
        await using (var scope = first.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<SecArchiveStorage>()
                .Run(selected, Budget(), state);
        }

        var selection = originalFilerSelected ? selected : selected with { Ciks = ["7654321"] };
        using var movedListing = new ArchiveHttp(
            [
                new(First, Cik: OtherCik, Body: Submission(cik: OtherCik)),
                new(Second, Cik: OtherCik, Body: Submission(cik: OtherCik)),
            ],
            [ArchiveCik, OtherCik]
        );
        await using var second = Services(movedListing);
        await using var movedScope = second.CreateAsyncScope();
        var storage = movedScope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        if (originalFilerSelected)
        {
            var changed = await storage.Run(selection, Budget(), state);
            changed.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.ListingChanged);
            state.GetCheckpoint().Listing.Should().OnlyContain(entry => entry.Cik == OtherCik);
        }
        else
        {
            state = new SecArchiveResumeState();
        }
        var moved = await storage.Run(selection, Budget(), state);

        if (originalFilerSelected && originalIsArchive)
        {
            moved.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.Complete);
            moved.Storage.StoredAccessions.Should().Equal(First, Second);
            movedListing.Documents.Should().Equal(Second);
            sends.Select(send => send.Message.AccessionNumber).Should().Equal(First, Second);
        }
        else
        {
            moved.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.StorageUnacknowledged);
            moved.Storage.MissingAccessions.Should().Equal(First, Second);
            movedListing.Documents.Should().Equal(First);
            sends
                .Select(send => send.Message.AccessionNumber)
                .Should()
                .Equal(originalIsArchive ? [First] : []);
        }

        var verified = await storage.VerifyStorage(selection, state.GetCheckpoint());
        verified.StoredAccessions.Should().Equal(moved.Storage.StoredAccessions);
        var provenance = await DbContext
            .Set<SecArchiveDocument>()
            .Include(a => a.Document)
            .SingleOrDefaultAsync(a => a.AccessionNumber == First);
        if (originalIsArchive)
        {
            provenance.Should().NotBeNull();
            provenance.Document.EquityIssuerId.Should().Be(original.Id);
            provenance.FilerCik.Should().Be("1234567");
        }
        else
        {
            provenance.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(" 1234567")]
    [InlineData("1234567 ")]
    [InlineData("00001234567")]
    [InlineData("0000000000")]
    [InlineData("１２３")]
    public async Task ReplayPending_InvalidRawCik_RejectsBeforeSending(string cik)
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        var sends = CaptureSends(_ => throw new InvalidOperationException("Keep pending"));
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var state = new SecArchiveResumeState();
        await storage.Run(Selection, Budget(), state);
        sends.Clear();
        var invalid = Selection with { Ciks = [cik] };
        var sender = scope.ServiceProvider.GetRequiredService<SecArchiveMessageSender>();

        Func<Task> replay = () => sender.ReplayPending(invalid, 1);
        Func<Task> verify = () => storage.VerifyStorage(invalid, state.GetCheckpoint());
        await replay.Should().ThrowAsync<ArgumentException>();
        await verify.Should().ThrowAsync<ArgumentException>();
        sends.Should().BeEmpty();

        var replayed = await sender.ReplayPending(Selection with { Ciks = [ArchiveCik] }, 1);
        replayed.Examined.Should().Be(1);
        sends.Should().ContainSingle();
    }

    [Fact]
    public async Task ReplayPending_AfterFailedFirstAccession_ReachesLaterPendingRecord()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First), new(Second)]);
        var sends = CaptureSends(_ => throw new InvalidOperationException("Transport unavailable"));
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(Selection, Budget(), new());
        var initial = sends.ToArray();
        sends = CaptureSends(message =>
            message.AccessionNumber == First
                ? throw new InvalidOperationException("First record still fails")
                : Task.CompletedTask
        );
        var sender = scope.ServiceProvider.GetRequiredService<SecArchiveMessageSender>();

        var first = await sender.ReplayPending(Selection, 1);
        var second = await sender.ReplayPending(
            Selection,
            1,
            afterAccession: first.LastExaminedAccession
        );

        first.Should().Be(new SecArchiveReplayResult(1, 0, 1, First));
        second.Should().Be(new SecArchiveReplayResult(1, 1, 0, Second));
        sends.Should().Equal(initial);
        await using var verify = Fixture.CreateDbContext();
        (
            await verify
                .Set<SecArchiveDocument>()
                .Where(a => a.SentAt == null)
                .Select(a => a.AccessionNumber)
                .ToListAsync()
        )
            .Should()
            .Equal(First);
    }

    [Fact]
    public async Task ReplayPending_ConcurrentCalls_OnlySendFromTheClaimedRow()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        CaptureSends(_ => throw new InvalidOperationException("Simulated unavailable transport"));
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        await storage.Run(Selection, Budget(), new());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = CaptureSends(_ =>
        {
            entered.SetResult();
            return release.Task;
        });
        var sender = scope.ServiceProvider.GetRequiredService<SecArchiveMessageSender>();
        var firstReplay = sender.ReplayPending(Selection, 1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var concurrent = await sender.ReplayPending(Selection, 1);
            concurrent.Examined.Should().Be(1);
            concurrent.Sent.Should().Be(0);
        }
        finally
        {
            release.SetResult();
        }
        (await firstReplay).Sent.Should().Be(1);
        sends.Should().ContainSingle();
    }

    [Fact]
    public async Task Run_ReconcilesExistingAndUnprovenCheckpointWithoutRelabeling()
    {
        var issuer = await SeedIssuer();
        await SeedExisting(issuer.Id, First.Replace("-", ""), "https://example.test/filing");
        await SeedExisting(
            issuer.Id,
            null,
            $"https://www.sec.gov/Archives/edgar/data/0001234567/{Second}.txt"
        );
        var excluded = "0001234567-24-000004";
        var outOfWindow = "0001234567-24-000005";
        using var handler = new ArchiveHttp([
            new(First),
            new(Second),
            new(Third),
            new(excluded, Form: "8-K/A"),
            new(outOfWindow, Date: "2024-01-11"),
        ]);
        CaptureSends();
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var claimedStored = new SecArchiveCheckpoint
        {
            Resolutions = [new(Third, SecArchiveCheckpoint.ResolutionReason.Stored)],
        };

        var result = await storage.Run(Selection, Budget(), new(claimedStored));

        handler.Documents.Should().Equal(Third);
        result.Storage.StoredAccessions.Should().Equal(First, Second, Third);
        await using var fresh = Fixture.CreateDbContext();
        (await fresh.Set<SecArchiveDocument>().SingleAsync()).AccessionNumber.Should().Be(Third);
        (await fresh.Set<Document>().CountAsync()).Should().Be(3);
        (await fresh.Set<Document>().CountAsync(d => d.AccessionNumber == null)).Should().Be(1);
        await AssertOnlyArchiveRoute();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyStorage_FileBackedRows_ChecksRetainedContentWithoutRewriting(bool gzip)
    {
        var issuer = await SeedIssuer();
        var root = Directory.CreateTempSubdirectory("equibles-sec-archive-");
        try
        {
            var options = Options.Create(
                new FileStorageOptions
                {
                    Enabled = true,
                    RootPath = root.FullName,
                    CompressTextFiles = gzip,
                }
            );
            using var disk = new FileSystemFileStorageProvider(options);
            var media = new FileStorageRouter(new DatabaseFileStorageProvider(), disk, options);
            // Give each row independent bytes in the content-addressed store.
            var accessions = new[] { First, Second, Third, Fourth };
            foreach (var accession in accessions)
                await SeedExisting(issuer.Id, accession, "https://example.test/live", media);

            var files = await DbContext
                .Set<Document>()
                .Select(d => new { d.AccessionNumber, d.Content.RelativePath })
                .ToDictionaryAsync(d => d.AccessionNumber, d => d.RelativePath);

            string PathFor(string accession) => Path.Combine(root.FullName, files[accession]);

            System.IO.File.Delete(PathFor(Second));
            await System.IO.File.WriteAllBytesAsync(PathFor(Third), []);
            await using (var stream = System.IO.File.OpenWrite(PathFor(Fourth)))
                stream.SetLength(stream.Length - 1);

            using var handler = new ArchiveHttp(accessions.Select(a => new Filing(a)).ToArray());
            await using var provider = Services(
                handler,
                configure: services => services.AddSingleton(media)
            );
            await using var scope = provider.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
            var checkpoint = new SecArchiveCheckpoint
            {
                Listing = accessions.Select(Entry).ToArray(),
                HasFreshListing = true,
            };

            var status = await storage.VerifyStorage(Selection, checkpoint);
            status.StoredAccessions.Should().Equal(First);
            status.MissingAccessions.Should().Equal(Second, Third, Fourth);
            handler.Documents.Should().BeEmpty();
            handler.ListingRequests.Should().Be(0);

            var result = await storage.Run(Selection, Budget(), new(checkpoint));
            result
                .Enumeration.Status.Should()
                .Be(SecArchiveRunResult.Outcome.StorageUnacknowledged);
            result.Storage.Should().BeEquivalentTo(status);
            handler.Documents.Should().Equal(Second);
            await using var verify = Fixture.CreateDbContext();
            (
                await verify
                    .Set<Document>()
                    .Select(d => new { d.AccessionNumber, d.Content.RelativePath })
                    .ToDictionaryAsync(d => d.AccessionNumber, d => d.RelativePath)
            )
                .Should()
                .BeEquivalentTo(files);
            (await verify.Set<SecArchiveDocument>().CountAsync()).Should().Be(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Run_ListingWithHeldRows_UsesBatchedCommittedLookups()
    {
        var issuer = await SeedIssuer();
        var entries = Enumerable
            .Range(1, 12)
            .Select(index => FormattableString.Invariant($"0001234567-24-{index:D6}"))
            .ToArray();
        foreach (var accession in entries)
            await SeedExisting(issuer.Id, accession, "https://example.test/live");
        using var handler = new ArchiveHttp(entries.Select(a => new Filing(a)).ToArray());
        var reads = new VerificationReads();
        await using var provider = Services(handler, reads);
        await using var scope = provider.CreateAsyncScope();

        var result = await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(
                Selection,
                Budget(),
                new(new() { Listing = entries.Select(Entry).ToArray(), HasFreshListing = true })
            );

        result.Storage.StoredAccessions.Should().Equal(entries);
        reads.IssuerQueries.Should().Be(2);
        reads.DocumentQueries.Should().Be(2);
        handler.Documents.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_RestoredUnselectedAlternate_CannotAcknowledgeOrWrite(bool alreadyHeld)
    {
        await SeedIssuer();
        var outside = new EquityIssuer { Cik = "7654321", Name = "Unselected filer" };
        DbContext.Set<EquityIssuer>().Add(outside);
        await DbContext.SaveChangesAsync();
        if (alreadyHeld)
            await SeedExisting(outside.Id, First, "https://example.test/unselected");

        using var handler = new ArchiveHttp([
            new(First, Body: Submission().Replace("<CIK>0001234567", "<CIK>0007654321")),
        ]);
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var checkpoint = new SecArchiveCheckpoint
        {
            HasFreshListing = true,
            Listing = [Entry(First) with { AlternateCiks = ["0007654321"] }],
        };

        var result = await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(Selection, Budget(), new(checkpoint));

        result.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.StorageUnacknowledged);
        result.Storage.MissingAccessions.Should().Equal(First);
        handler.Documents.Should().Equal(First);
        (await DbContext.Set<SecArchiveDocument>().CountAsync()).Should().Be(0);
        (await DbContext.Set<Document>().CountAsync()).Should().Be(alreadyHeld ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_SubjectOrEmptyText_LeavesGenuineStorageGap(bool namesOnlySubject)
    {
        await SeedIssuer();
        var body = namesOnlySubject
            ? Submission()
                .Replace("<CIK>0001234567", "<CIK>0007654321\n<SUBJECT-COMPANY>\n<CIK>0001234567")
            : Submission("<p> </p>");
        using var handler = new ArchiveHttp([new(First, Body: body)]);
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();

        var result = await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(Selection, Budget(), new());

        result.Enumeration.Status.Should().Be(SecArchiveRunResult.Outcome.StorageUnacknowledged);
        result.Storage.MissingAccessions.Should().Equal(First);
        (await DbContext.Set<Document>().CountAsync()).Should().Be(0);
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Run_FailedCommit_RollsBackDocumentFilesAndArchiveRecord()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        await using var provider = Services(handler, new FailedCommit());
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var state = new SecArchiveResumeState();

        var run = () => storage.Run(Selection, Budget(), state);
        await run.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("Simulated rollback");

        (await DbContext.Set<Document>().CountAsync()).Should().Be(0);
        (await DbContext.Set<File>().CountAsync()).Should().Be(0);
        (await DbContext.Set<SecArchiveDocument>().CountAsync()).Should().Be(0);
        state.GetCheckpoint().Resolutions.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Run_CanceledPostCommitSend_RetainsPendingAndDoesNotDownloadAgain()
    {
        await SeedIssuer();
        using var handler = new ArchiveHttp([new(First)]);
        using var cancellation = new CancellationTokenSource();
        var sends = CaptureSends(_ =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(cancellation.Token);
        });
        var state = new SecArchiveResumeState();
        await using var provider = Services(handler);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<SecArchiveStorage>();
        var run = () => storage.Run(Selection, Budget(), state, cancellation.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();

        var pending = await DbContext.Set<SecArchiveDocument>().AsNoTracking().SingleAsync();
        pending.SentAt.Should().BeNull();
        var resumed = await storage.Run(Selection, Budget(), new(state.GetCheckpoint()));
        resumed.Storage.StoredAccessions.Should().Equal(First);
        handler.Documents.Should().Equal(First);
        sends.Should().ContainSingle();
        await AssertOnlyArchiveRoute();
    }

    [Fact]
    public async Task DocumentProcessing_ArchiveBacklogYieldsToLiveFifoAndEmbeddings()
    {
        var issuer = await SeedIssuer();
        using var handler = new ArchiveHttp([new(First), new(Second)]);
        CaptureSends();
        var work = new List<string>();
        await using var provider = Services(
            handler,
            configure: services =>
            {
                services.AddScoped<BackfillStateRepository>();
                services.AddScoped<DocumentManager>();
                services.AddSingleton(
                    Options.Create(
                        new EmbeddingConfig
                        {
                            Enabled = true,
                            BaseUrl = "http://example.test",
                            ModelName = "fixture",
                        }
                    )
                );
                services.AddScoped<IDocumentProcessor>(scope =>
                {
                    var db = scope.GetRequiredService<EquiblesFinancialDbContext>();
                    var processor = Substitute.For<IDocumentProcessor>();
                    processor
                        .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
                        .Returns(async call =>
                        {
                            var document = call.Arg<Document>();
                            work.Add("chunk " + document.AccessionNumber);
                            document.ChunkedAt = DateTime.UtcNow;
                            db.Set<Chunk>()
                                .Add(
                                    new()
                                    {
                                        DocumentId = document.Id,
                                        DocumentType = document.DocumentType,
                                        ReportingDate = Filed.ToDateTime(
                                            TimeOnly.MinValue,
                                            DateTimeKind.Utc
                                        ),
                                        Content = "Chunked filing text",
                                    }
                                );
                            await db.SaveChangesAsync();
                            if (document.AccessionNumber == First)
                                await SeedExisting(
                                    issuer.Id,
                                    Fifth,
                                    "https://example.test/new-live"
                                );
                        });
                    processor
                        .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
                        .Returns(async call =>
                        {
                            foreach (var chunk in call.Arg<List<Chunk>>())
                            {
                                var accession = await db.Set<Document>()
                                    .Where(d => d.Id == chunk.DocumentId)
                                    .Select(d => d.AccessionNumber)
                                    .SingleAsync();
                                work.Add("embed " + accession);
                                db.Set<Embedding>()
                                    .Add(
                                        new()
                                        {
                                            ChunkId = chunk.Id,
                                            Model = "fixture",
                                            Vector = new Vector(
                                                new ReadOnlyMemory<float>([1f, 0f, 0f])
                                            ),
                                            VectorDimension = 3,
                                        }
                                    );
                            }
                            await db.SaveChangesAsync();
                        });
                    return processor;
                });
            }
        );
        await using var scope = provider.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<SecArchiveStorage>()
            .Run(Selection, Budget(), new());
        await SeedExisting(issuer.Id, Third, "https://example.test/first-live");
        await SeedExisting(issuer.Id, Fourth, "https://example.test/second-live");

        var now = DateTime.UtcNow;
        (
            await new DocumentRepository(DbContext)
                .GetAwaitingChunksStoredSince(now.AddHours(-1))
                .CountAsync()
        )
            .Should()
            .Be(2);

        // Start both queues at an established frontier so live batches use creation order.
        DbContext.AddRange(
            new BackfillState { Name = "chunk-embedding", Floor = now.AddHours(-1) },
            new BackfillState { Name = "archive-chunk-embedding", Floor = now.AddHours(-1) }
        );
        await DbContext.SaveChangesAsync();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        using var chunks = new TestDocumentChunkWorker(scopes);
        using var worker = new TestDocumentProcessorWorker(scopes, chunks);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await chunks.RunOnce(timeout.Token);
        await worker.RunOnce(timeout.Token);

        work.Should()
            .Equal(
                "chunk " + Third,
                "chunk " + Fourth,
                "embed " + Third,
                "embed " + Fourth,
                "chunk " + First,
                "chunk " + Fifth,
                "embed " + Fifth,
                "chunk " + Second,
                "embed " + First,
                "embed " + Second
            );
    }

    private sealed class TestDocumentChunkWorker(IServiceScopeFactory scopes)
        : DocumentChunkWorker(
            NullLogger<DocumentChunkWorker>(),
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>())
        )
    {
        public Task RunOnce(CancellationToken token) => DoWork(token);
    }

    private sealed class TestDocumentProcessorWorker(
        IServiceScopeFactory scopes,
        TestDocumentChunkWorker chunks
    )
        : DocumentProcessorWorker(
            NullLogger<DocumentProcessorWorker>(),
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>())
        )
    {
        public Task RunOnce(CancellationToken token) => DoWork(token);

        protected override async Task<bool> ProcessArchiveBatch(CancellationToken token)
        {
            var progressed = await base.ProcessArchiveBatch(token);
            // Schedule a live poll just after an archive commit, before the next embedding turn.
            await chunks.RunOnce(token);
            return progressed;
        }
    }

    private static void AddScraperServices(IServiceCollection services, ISecEdgarClient edgar)
    {
        services.AddSingleton(edgar);
        services.AddScoped<IDocumentPersistenceService, DocumentPersistenceService>();
        services.AddScoped<IPdfTextExtractor>(_ => Substitute.For<IPdfTextExtractor>());
        services.AddScoped<AsFiledHtmlCaptureService>();
        services.AddScoped<FailedFilingIngestRepository>();
        services.AddScoped<CompanyFilingSyncStateRepository>();
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<SecRegistrantProfileReader>();
    }

    private static DocumentScraper CreateScraper(
        IServiceProvider provider,
        List<DocumentType> forms
    )
    {
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        return new DocumentScraper(
            scopes,
            Substitute.For<ICompanySyncService>(),
            Substitute.For<IFilingDiscoveryService>(),
            [],
            Options.Create(new DocumentScraperOptions { DocumentTypesToSync = forms }),
            Options.Create(new WorkerOptions()),
            NullLogger<DocumentScraper>(),
            new ErrorReporter(scopes, NullLogger<ErrorReporter>())
        );
    }

    private async Task<EquityIssuer> SeedIssuer(bool withListing = false)
    {
        var issuer = withListing
            ? Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "FIX",
                Name: "Fixture Filer",
                Cik: ArchiveCik
            )
            : new EquityIssuer { Name = "Fixture Filer", Cik = ArchiveCik };
        issuer.SecRegistrantProfileReadOn = Filed;
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext
            .Set<CompanyFilingSyncState>()
            .Add(new() { EquityIssuerId = issuer.Id, LastSyncedAt = PriorSync });
        DbContext
            .Set<FailedFilingIngest>()
            .Add(
                new()
                {
                    Cik = issuer.Cik,
                    FilingDate = Filed,
                    AccessionNumber = First,
                    LastAttemptAt = PriorSync,
                    NextRetryAt = PriorSync.AddDays(1),
                    AttemptCount = 4,
                }
            );
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private async Task<EquityIssuer> SeedOtherIssuer(bool withListing = false)
    {
        var issuer = withListing
            ? Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "COF",
                Name: "Co-filer",
                Cik: OtherCik
            )
            : new EquityIssuer { Name = "Co-filer", Cik = OtherCik };
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private async Task SeedExisting(
        Guid issuerId,
        string accession,
        string source,
        FileStorageRouter media = null
    )
    {
        var files = new FileManager(
            new FileRepository(DbContext),
            new PendingBlobDeletionRepository(DbContext),
            media ?? MediaRouter()
        );
        DbContext
            .Set<Document>()
            .Add(
                new()
                {
                    EquityIssuerId = issuerId,
                    DocumentType = DocumentType.EightK,
                    Content = await files.SaveInternalFile(
                        Encoding.UTF8.GetBytes(media == null ? "Existing filing" : accession),
                        "old",
                        "txt",
                        "text/plain"
                    ),
                    ReportingDate = Filed,
                    ReportingForDate = Period,
                    SourceUrl = source,
                    AccessionNumber = accession,
                }
            );
        await DbContext.SaveChangesAsync();
    }

    private List<(SecArchiveDocumentSaved Message, Guid? MessageId)> CaptureSends(
        Func<SecArchiveDocumentSaved, Task> send = null
    )
    {
        var sent = new List<(SecArchiveDocumentSaved, Guid?)>();
        _bus.GetSendEndpoint(new Uri("queue:sec-archive-document-saved")).Returns(_endpoint);
        _endpoint
            .Send(
                Arg.Any<SecArchiveDocumentSaved>(),
                Arg.Any<IPipe<SendContext<SecArchiveDocumentSaved>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async call =>
            {
                var message = call.Arg<SecArchiveDocumentSaved>();
                var context = Substitute.For<SendContext<SecArchiveDocumentSaved>>();
                await call.Arg<IPipe<SendContext<SecArchiveDocumentSaved>>>().Send(context);
                sent.Add((message, context.MessageId));
                if (send != null)
                    await send(message);
            });
        return sent;
    }

    private async Task AssertOnlyArchiveRoute()
    {
        await _bus.Received().GetSendEndpoint(new Uri("queue:sec-archive-document-saved"));
        _bus.ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .OnlyContain(name => name == nameof(IBus.GetSendEndpoint));
    }

    private ServiceProvider Services(
        ArchiveHttp handler,
        IInterceptor interceptor = null,
        Action<IServiceCollection> configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_bus);
        services.AddScoped<EquiblesFinancialDbContext>(_ =>
            interceptor == null
                ? Fixture.CreateDbContext()
                : Fixture.CreateDbContext(options => options.AddInterceptors(interceptor))
        );
        services.AddScoped(_ => new HttpClient(handler, disposeHandler: false));
        services.AddScoped<ISecEdgarClient>(provider => new SecEdgarClient(
            provider.GetRequiredService<HttpClient>(),
            NullLogger<SecEdgarClient>(),
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:ArchiveRequestsPerSecond"] = "1000" }
                )
                .Build(),
            hostLifetime: provider.GetService<IHostApplicationLifetime>()
        ));
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<ChunkRepository>();
        services.AddScoped<SecArchiveDocumentRepository>();
        services.AddScoped<DocumentImageRepository>();
        services.AddScoped<FileRepository>();
        services.AddScoped<PendingBlobDeletionRepository>();
        services.AddScoped<IFileManager, FileManager>();
        services.AddScoped(_ => MediaRouter());
        services.AddScoped(_ => Substitute.For<IBufferedFileWriter>());
        services.AddScoped<DocumentImageService>();
        services.AddScoped<ISecDocumentHtmlNormalizer, SecDocumentHtmlNormalizer>();
        services.AddScoped<
            ISecDocumentHtmlToMarkdownConverter,
            SecDocumentHtmlToMarkdownConverter
        >();
        services.AddScoped<XbrlEnvelopeCaptureService>();
        services.AddSingleton(Options.Create(new XbrlCaptureOptions { Enabled = true }));
        services.AddSingleton(Options.Create(new AsFiledHtmlCaptureOptions { Enabled = true }));
        services.AddSecArchiveStorage();
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static FileStorageRouter MediaRouter() =>
        new(new DatabaseFileStorageProvider(), null, Options.Create(new FileStorageOptions()));

    private static SecArchiveListingEntry Entry(string accession) =>
        new(
            "0001234567",
            new(accession, Filed, Period, "8-K", "filing.htm", null, null, null, null)
        );

    private static SecArchiveBudget Budget() => new(10, 100_000, 10_000);

    private static string Submission(
        string body =
            """
                <p>Filing text <ix:nonfraction name="test:Amount">5</ix:nonfraction></p>
                <img src="local-figure.png" alt="Figure">
                """,
        bool includeExhibit = false,
        string cik = ArchiveCik
    ) =>
        $"""
            <SEC-DOCUMENT>
            <SEC-HEADER>
            <ACCEPTANCE-DATETIME>20240110143000
            <FILING-DATE>20240110
            <FILER>
            <CIK>{cik}
            </FILER>
            </SEC-HEADER>
            <DOCUMENT>
            <TYPE>8-K
            <SEQUENCE>1
            <FILENAME>filing.htm
            <TEXT><html><body>{body}</body></html></TEXT>
            </DOCUMENT>
            {(includeExhibit ? Exhibit : "")}
            </SEC-DOCUMENT>
            """;

    private const string Exhibit = """
        <DOCUMENT>
        <TYPE>EX-99.1
        <SEQUENCE>2
        <FILENAME>exhibit.htm
        <TEXT><html><body><p>Filing exhibit</p></body></html></TEXT>
        </DOCUMENT>
        """;

    private sealed class CommitBarrier : DbTransactionInterceptor
    {
        public TaskCompletionSource BeforeCommit { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCommit { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (BeforeCommit.TrySetResult())
                await AllowCommit.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class LockObserved : DbCommandInterceptor
    {
        public TaskCompletionSource<int> BeforeLock { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.StartsWith("SELECT pg_advisory_xact_lock("))
                BeforeLock.TrySetResult(((NpgsqlConnection)command.Connection).ProcessID);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class VerificationReads : DbCommandInterceptor
    {
        public int IssuerQueries { get; private set; }
        public int DocumentQueries { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("FROM \"EquityIssuer\""))
                IssuerQueries++;
            if (command.CommandText.Contains("FROM \"Document\""))
                DocumentQueries++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailedCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Simulated rollback");
    }

    private sealed record Filing(
        string Accession,
        string Form = "8-K",
        string Date = "2024-01-10",
        string Body = "default",
        string Cik = ArchiveCik
    );

    private sealed class ArchiveHttp(Filing[] rows, string[] ciks = null) : HttpMessageHandler
    {
        public List<string> Documents { get; } = [];
        public int ListingRequests { get; private set; }
        public List<string> OtherRequests { get; } = [];
        public Action OnListing { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var filename = Path.GetFileName(request.RequestUri!.AbsolutePath);
            var listingCik = (ciks ?? [ArchiveCik]).FirstOrDefault(cik =>
                filename == $"CIK{cik}.json"
            );
            if (listingCik != null)
            {
                ListingRequests++;
                OnListing?.Invoke();
                var listed = rows.Where(row => row.Cik == listingCik).ToArray();
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(
                                new
                                {
                                    cik = listingCik,
                                    filings = new
                                    {
                                        recent = new
                                        {
                                            accessionNumber = listed.Select(r => r.Accession),
                                            filingDate = listed.Select(r => r.Date),
                                            reportDate = listed.Select(_ => "2023-12-31"),
                                            form = listed.Select(r => r.Form),
                                            primaryDocument = listed.Select(_ => "filing.htm"),
                                            items = listed.Select(_ => "2.02,9.01"),
                                        },
                                        files = Array.Empty<object>(),
                                    },
                                }
                            )
                        ),
                    }
                );
            }

            var row = rows.SingleOrDefault(r => r.Accession + ".txt" == filename);
            if (row == null)
            {
                OtherRequests.Add(filename);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            Documents.Add(row.Accession);
            return Task.FromResult(
                row.Body == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(
                            Encoding.UTF8.GetBytes(
                                row.Body == "default" ? Submission(includeExhibit: true) : row.Body
                            )
                        ),
                    }
            );
        }
    }
}
