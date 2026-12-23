using System.Net;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.UnitTests.Sec;

// A departed filer (its presentation listing no longer trades) gets a history pass through the
// scraper's own per-company path, bounded by its delisting date, without writing its company record,
// and stays due until a pass that began once its last bounded day was final has read it.
[Collection(CompanySyncThrottleCollection.Name)]
public class DocumentScraperDepartedFilerTests
{
    private const string DepartedCik = "0000111111";
    private static readonly DateOnly DelistedOn = new(2024, 6, 28);
    private static readonly DateOnly FiledThrough = DelistedOn.AddDays(90);
    private static readonly DateOnly SyncFloor = new(2020, 1, 1);
    private static readonly DateOnly LongAfter = new(2026, 1, 14);
    private static readonly Dictionary<Guid, DateTime> NoFailures = [];

    [Fact]
    public void SelectDepartedFilers_MostRecentlyDelistedFirst_CappedAndBoundedByGraceDays()
    {
        var older = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2022, 3, 1), null);
        var newest = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2025, 9, 30), null);
        var middle = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2023, 11, 15), null);

        var selection = Select([older, newest, middle], maxFilers: 2);

        selection
            .Selected.Should()
            .Equal(
                new DepartedFilerTarget(newest.IssuerId, new DateOnly(2025, 12, 29)),
                new DepartedFilerTarget(middle.IssuerId, new DateOnly(2024, 2, 13))
            );
        selection.NeverEnumerated.Should().Be(3);
    }

    // No delisting date means no bound for the read, so the filer is skipped and counted, never
    // given an invented date; a bound before the sync floor leaves nothing to read.
    [Fact]
    public void SelectDepartedFilers_UndatedOrDelistedBeforeTheFloor_SkippedAndCounted()
    {
        var undated = new DepartedFilerCandidate(Guid.NewGuid(), null, null);
        var beforeFloor = new DepartedFilerCandidate(
            Guid.NewGuid(),
            new DateOnly(2019, 9, 1),
            null
        );
        var withinGrace = new DepartedFilerCandidate(
            Guid.NewGuid(),
            new DateOnly(2019, 11, 1),
            null
        );

        var selection = Select([undated, beforeFloor, withinGrace], maxFilers: 10);

        selection.Selected.Select(target => target.IssuerId).Should().Equal(withinGrace.IssuerId);
        selection.Undated.Should().Be(1);
        selection.BeforeFloor.Should().Be(1);
    }

    // Refreshes come back every day, so without the share they would hold every pass for good.
    [Theory]
    [InlineData(50, "FRFRFRFR")]
    [InlineData(75, "FRFFFRFF")]
    [InlineData(100, "FFFFFFFF")]
    [InlineData(0, "RRRRRRRR")]
    public void SelectDepartedFilers_BothKindsWaiting_NeverEnumeratedKeepTheirShare(
        int sharePercent,
        string expected
    )
    {
        var neverEnumerated = Candidates(20, lastSyncedAt: null);
        var refreshes = Candidates(20, lastSyncedAt: AtEastern(DelistedOn.AddDays(10), 12, 0));

        var selection = Select([.. refreshes, .. neverEnumerated], 8, sharePercent);

        var kinds = selection.Selected.Select(target =>
            neverEnumerated.Any(candidate => candidate.IssuerId == target.IssuerId) ? 'F' : 'R'
        );
        string.Concat(kinds).Should().Be(expected);
        selection.NeverEnumerated.Should().Be(20);
        selection.Refreshes.Should().Be(20);
    }

    [Fact]
    public void SelectDepartedFilers_OnlyOneKindWaiting_TakesEveryPass()
    {
        var refreshes = Candidates(5, lastSyncedAt: AtEastern(DelistedOn.AddDays(10), 12, 0));

        Select(refreshes, maxFilers: 4, sharePercent: 100).Selected.Should().HaveCount(4);
        Select(Candidates(5, lastSyncedAt: null), maxFilers: 4, sharePercent: 0)
            .Selected.Should()
            .HaveCount(4);
    }

    private static DepartedFilerSelection Select(
        IReadOnlyCollection<DepartedFilerCandidate> candidates,
        int maxFilers,
        int sharePercent = 50
    ) =>
        DocumentScraper.SelectDepartedFilers(
            candidates,
            LongAfter,
            SyncFloor,
            new DocumentScraperOptions
            {
                MaxDepartedFilerPassesPerCycle = maxFilers,
                DepartedFilerFirstPassSharePercent = sharePercent,
            },
            turn: 0,
            NoFailures
        );

    private static List<DepartedFilerCandidate> Candidates(int count, DateTime? lastSyncedAt) =>
        Enumerable
            .Range(0, count)
            .Select(_ => new DepartedFilerCandidate(Guid.NewGuid(), DelistedOn, lastSyncedAt))
            .ToList();

    // The in-memory provider runs any LINQ shape; this pins the selection on PostgreSQL's.
    [Fact]
    public void DepartedFilerCandidates_TranslatesToOneQueryReadingEachStamp()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );

        var sql = DocumentScraper
            .DepartedFilerCandidates(
                new EquityIssuerRepository(db),
                new CompanyFilingSyncStateRepository(db)
            )
            .ToQueryString();

        sql.Should().Contain("\"CompanyFilingSyncState\"");
        sql.Should().Contain("\"LastSyncedAt\"");
        sql.Should().Contain("\"DelistedOn\"");
    }

    [Fact]
    public async Task ScrapeDocuments_DepartedFiler_StoresItsFilingsThroughTheBoundAndStampsIt()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000111111-24-000001"));

        await harness.Scrape();

        await harness
            .SecEdgarClient.Received(1)
            .GetCompanyFilings(DepartedCik, "10-K", new DateOnly(2020, 1, 1), FiledThrough);
        harness.SavedAccessions().Should().Equal("0000111111-24-000001");
        harness.IsStamped(departed.Id).Should().BeTrue();
    }

    // After a merger EDGAR's record for the CIK can describe the acquirer, so nothing it states
    // reaches the departed filer's company record.
    [Fact]
    public async Task ScrapeDocuments_DepartedFiler_LeavesItsCompanyRecordUntouched()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000111111-24-000001"),
            new CompanyMetadata
            {
                Cik = DepartedCik,
                FilerCik = DepartedCik,
                Name = "Acquirer Holdings LLC",
                Sic = "9999",
                EntityType = "other",
                FiscalYearEnd = "0630",
                StateOfIncorporation = "NV",
            }
        );

        await harness.Scrape();

        var stored = harness.Issuer(departed.Id);
        stored.Name.Should().Be("OLD Inc");
        stored.Sic.Should().Be("2834");
        stored.EntityType.Should().Be("operating");
        stored.FiscalYearEndMonth.Should().Be(12);
        stored.FiscalYearEndDay.Should().Be(31);
        stored.StateOfIncorporation.Should().BeNull();
        stored.Presentation.Listing.Ticker.Should().Be("OLD");
        stored.Presentation.Listing.Active.Should().BeFalse();
        harness.SavedAccessions().Should().ContainSingle();
    }

    // A filer enumerated since its last bounded day was final is done, and a followed filer is the
    // live lane's.
    [Fact]
    public async Task ScrapeDocuments_FullyReadDepartedFilerAndFollowedFiler_GetNoPass()
    {
        using var harness = new Harness();
        var stamped = harness.SeedDeparted("DONE", "0000222222", DelistedOn);
        harness.Stamp(stamped.Id, AtEastern(FiledThrough.AddDays(1), 6, 0));
        var followed = harness.Seed(
            EquityIssuerSeed.Create(Ticker: "LIVE", Name: "LIVE Inc", Cik: "0000333333")
        );
        harness.Stamp(followed.Id, harness.Now);

        await harness.Scrape();

        await harness.SecEdgarClient.DidNotReceiveWithAnyArgs().GetCompanyMetadata(default);
        await harness
            .SecEdgarClient.DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
    }

    [Fact]
    public async Task ScrapeDocuments_DepartedFilersBeyondTheCap_WaitForTheNextDueCycle()
    {
        using var harness = new Harness();
        var older = harness.SeedDeparted("OLDA", "0000444444", new DateOnly(2022, 5, 2));
        var newer = harness.SeedDeparted("OLDB", "0000555555", new DateOnly(2025, 2, 3));
        harness.EdgarAnswers("0000444444", Filing("0000444444", "0000444444-22-000001"));
        harness.EdgarAnswers("0000555555", Filing("0000555555", "0000555555-25-000001"));

        await harness.Scrape();
        // The next cycle inside the interval runs no departed pass.
        await harness.Scrape(resetDepartedThrottle: false);

        harness.IsStamped(newer.Id).Should().BeTrue();
        harness.IsStamped(older.Id).Should().BeFalse();
        await harness.SecEdgarClient.DidNotReceive().GetCompanyMetadata("0000444444");

        await harness.Scrape();

        harness.IsStamped(older.Id).Should().BeTrue();
        harness.SavedAccessions().Should().Equal("0000555555-25-000001", "0000444444-22-000001");
    }

    // An EDGAR reply naming another CIK lists another registrant's filings.
    [Fact]
    public async Task ScrapeDocuments_EdgarAnswersForAnotherCik_StoresNothingAndStampsOnce()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000111111-24-000001"),
            new CompanyMetadata { Cik = "0000999999", FilerCik = "0000999999" }
        );

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
        harness.IsStamped(departed.Id).Should().BeTrue();
        await harness
            .SecEdgarClient.DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
    }

    // EDGAR lists a target's CIK on its acquirer's tender offer as the subject company; that
    // filing is the acquirer's, never the departed filer's.
    [Fact]
    public async Task ScrapeDocuments_SubmissionNamesTheCikOnlyAsSubject_IsNotStored()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000999999-24-000007"),
            header: SubmissionHeader(filerCik: "0000999999", subjectCik: DepartedCik)
        );

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
    }

    [Fact]
    public async Task ScrapeDocuments_FilingStoredUnderAnotherIssuer_IsNeitherFetchedNorStoredAgain()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        var acquirer = harness.Seed(
            EquityIssuerSeed.Create(Ticker: "BUY", Name: "BUY Inc", Cik: "0000777777")
        );
        harness.Stamp(acquirer.Id, harness.Now);
        harness.SeedDocument(acquirer.Id, "0000777777-24-000003");
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000777777-24-000003"));

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
        await harness
            .SecEdgarClient.DidNotReceive()
            .GetDocumentContent(
                Arg.Is<FilingData>(f => f.AccessionNumber == "0000777777-24-000003")
            );
    }

    // A pass EDGAR could not serve read nothing, so the filer stays due rather than stamped as read.
    [Fact]
    public async Task ScrapeDocuments_EdgarUnavailable_LeavesTheFilerDue()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness
            .SecEdgarClient.GetCompanyMetadata(DepartedCik)
            .ThrowsAsync(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        await harness.Scrape();

        harness.IsStamped(departed.Id).Should().BeFalse();
    }

    [Fact]
    public async Task ScrapeDocuments_FilingArrivesInsideTheOpenWindow_IsRead()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarLists(
            DepartedCik,
            (Filing(DepartedCik, "0000111111-24-000001"), AtEastern(new(2024, 3, 1), 9, 0)),
            FiledOn(DelistedOn.AddDays(40), "0000111111-24-000040")
        );

        await harness.ScrapeAt(DelistedOn.AddDays(10), 9, 0);
        harness.SavedAccessions().Should().Equal("0000111111-24-000001");

        await harness.ScrapeAt(DelistedOn.AddDays(41), 9, 0);

        harness.SavedAccessions().Should().Equal("0000111111-24-000001", "0000111111-24-000040");
    }

    // The bound names a day, and that day's filings keep arriving after a morning pass.
    [Fact]
    public async Task ScrapeDocuments_FilingArrivesLateOnTheLastDay_IsReadOnceTheDayIsFinal()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarLists(DepartedCik, FiledOn(FiledThrough, "0000111111-24-000090", hour: 17));

        await harness.ScrapeAt(FiledThrough, 8, 0);
        await harness.ScrapeAt(FiledThrough, 23, 0);
        harness.SavedAccessions().Should().BeEmpty();

        await harness.ScrapeAt(FiledThrough.AddDays(1), 6, 30);
        harness.SavedAccessions().Should().Equal("0000111111-24-000090");

        var passes = harness.PassesOf(DepartedCik);
        await harness.ScrapeAt(FiledThrough.AddDays(2), 6, 30);
        harness.PassesOf(DepartedCik).Should().Be(passes);
    }

    // Every scrape here runs on a new scraper, as after a restart. A pass counts for the day its
    // start could see, so one that runs across 06:00 Eastern leaves the newly final day due.
    [Fact]
    public async Task ScrapeDocuments_RestartAcrossADaysFinalisation_NeitherSkipsNorRepeatsTheDay()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarLists(DepartedCik);
        var day = DelistedOn.AddDays(20);
        harness.PassTakes(DepartedCik, TimeSpan.FromMinutes(15));

        await harness.ScrapeAt(day, 5, 55);
        harness.LastSyncedAt(departed.Id).Should().Be(AtEastern(day, 5, 55));
        harness.PassTakes(DepartedCik, TimeSpan.Zero);

        await harness.ScrapeAt(day, 6, 20);
        harness.PassesOf(DepartedCik).Should().Be(2);

        await harness.ScrapeAt(day, 7, 0);
        await harness.ScrapeAt(day.AddDays(1), 5, 59);
        harness.PassesOf(DepartedCik).Should().Be(2);

        await harness.ScrapeAt(day.AddDays(1), 6, 0);
        harness.PassesOf(DepartedCik).Should().Be(3);
    }

    [Fact]
    public async Task ScrapeDocuments_WindowClosedLongAgoWithAnEarlyStamp_IsReadOnceToItsEnd()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.Stamp(departed.Id, AtEastern(DelistedOn.AddDays(10), 12, 0));
        harness.EdgarLists(
            DepartedCik,
            FiledOn(FiledThrough, "0000111111-24-000090"),
            FiledOn(FiledThrough.AddDays(1), "0000111111-24-000091")
        );

        await harness.ScrapeAt(LongAfter, 12, 0);
        await harness.ScrapeAt(LongAfter.AddDays(1), 12, 0);
        await harness.ScrapeAt(LongAfter.AddDays(60), 12, 0);

        harness.SavedAccessions().Should().Equal("0000111111-24-000090");
        harness.PassesOf(DepartedCik).Should().Be(1);
    }

    public enum Failure
    {
        CompanyRecord,
        EmptyCompanyRecord,
        FilingList,
        FilingListTimeout,
        FilingContent,
        HostStop,
    }

    // The lists are cached, so an outage can also show on the filings alone.
    [Theory]
    [InlineData(Failure.CompanyRecord)]
    [InlineData(Failure.EmptyCompanyRecord)]
    [InlineData(Failure.FilingList)]
    [InlineData(Failure.FilingListTimeout)]
    [InlineData(Failure.FilingContent)]
    [InlineData(Failure.HostStop)]
    public async Task ScrapeDocuments_PassFailsOrIsInterrupted_LeavesTheWatermarkAndReadsAgain(
        Failure failure
    )
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        var watermark = AtEastern(DelistedOn.AddDays(10), 12, 0);
        harness.Stamp(departed.Id, watermark);
        harness.EdgarLists(DepartedCik, FiledOn(DelistedOn.AddDays(40), "0000111111-24-000040"));
        var day = DelistedOn.AddDays(41);

        harness.Fail(DepartedCik, failure);
        var scrape = () => harness.ScrapeAt(day, 9, 0);
        if (failure == Failure.HostStop)
            await scrape.Should().ThrowAsync<OperationCanceledException>();
        else
            await scrape();

        harness.LastSyncedAt(departed.Id).Should().Be(watermark);
        harness.SavedAccessions().Should().BeEmpty();

        harness.Fail(DepartedCik, null);
        await harness.ScrapeAt(day, 10, 0);

        harness.LastSyncedAt(departed.Id).Should().Be(AtEastern(day, 10, 0));
        harness.SavedAccessions().Should().Equal("0000111111-24-000040");
    }

    [Fact]
    public async Task ScrapeDocuments_FilerThatKeepsFailing_WaitsBehindTheOthers()
    {
        using var harness = new Harness();
        var failing = harness.SeedDeparted("OLDA", "0000444444", new DateOnly(2025, 5, 2));
        var other = harness.SeedDeparted("OLDB", "0000555555", new DateOnly(2022, 2, 3));
        harness.EdgarLists("0000444444");
        harness.EdgarLists("0000555555");
        harness.Fail("0000444444", Failure.FilingList);

        await harness.ScrapeAt(LongAfter, 9, 0);
        await harness.ScrapeAt(LongAfter, 10, 0);

        harness.IsStamped(failing.Id).Should().BeFalse();
        harness.IsStamped(other.Id).Should().BeTrue();
    }

    // The company sync drops a relisted filer's stamp, so the live lane reads it in full, and a second
    // departure opens a window of its own.
    [Fact]
    public async Task ScrapeDocuments_FilerRelistsAndDepartsAgain_IsReadThroughTheNewWindow()
    {
        using var harness = new Harness();
        var issuer = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.Stamp(issuer.Id, AtEastern(DelistedOn.AddDays(10), 12, 0));
        harness.EdgarLists(DepartedCik);
        var relistedOn = DelistedOn.AddDays(30);

        harness.Relist(issuer.Id);
        await harness.ScrapeAt(relistedOn, 9, 0);

        await harness
            .SecEdgarClient.Received(1)
            .GetCompanyFilings(DepartedCik, "10-K", SyncFloor, null);
        harness.LastSyncedAt(issuer.Id).Should().Be(AtEastern(relistedOn, 9, 0));

        var departedAgainOn = new DateOnly(2025, 3, 3);
        harness.Depart(issuer.Id, departedAgainOn);
        await harness.ScrapeAt(departedAgainOn.AddDays(5), 9, 0);

        await harness
            .SecEdgarClient.Received(1)
            .GetCompanyFilings(DepartedCik, "10-K", SyncFloor, departedAgainOn.AddDays(90));
    }

    // One pass per cycle, and every cycle a new scraper: the share holds across cycles.
    [Fact]
    public async Task ScrapeDocuments_RefreshesWaiting_NeverEnumeratedFilersKeepEveryOtherPass()
    {
        using var harness = new Harness();
        foreach (var number in Enumerable.Range(1, 4))
        {
            var first = harness.SeedDeparted($"NEW{number}", $"000000010{number}", DelistedOn);
            harness.EdgarLists(first.Cik);
            var refresh = harness.SeedDeparted($"OLD{number}", $"000000020{number}", DelistedOn);
            harness.EdgarLists(refresh.Cik);
            harness.Stamp(refresh.Id, AtEastern(DelistedOn.AddDays(number), 12, 0));
        }

        foreach (var hour in Enumerable.Range(8, 6))
            await harness.ScrapeAt(DelistedOn.AddDays(30), hour, 0);

        var kinds = harness.Passes().Select(cik => cik.StartsWith("00000001") ? 'F' : 'R');
        string.Concat(kinds).Should().Be("FRFRFR");
        // Refreshes go longest unread first.
        harness
            .Passes()
            .Where(cik => cik.StartsWith("00000002"))
            .Should()
            .Equal("0000000201", "0000000202", "0000000203");
    }

    [Fact]
    public async Task ScrapeDocuments_LiveFilingArrivesDuringARefresh_IsReadFirst()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.Stamp(departed.Id, AtEastern(DelistedOn.AddDays(10), 12, 0));
        harness.EdgarLists(DepartedCik, FiledOn(DelistedOn.AddDays(40), "0000111111-24-000040"));
        var live = harness.Seed(
            EquityIssuerSeed.Create(Ticker: "LIVE", Name: "LIVE Inc", Cik: "0000333333")
        );
        var day = DelistedOn.AddDays(41);
        harness.Stamp(live.Id, AtEastern(day, 8, 0));
        harness.EdgarLists(live.Cik, FiledOn(day, "0000333333-24-000001", hour: 9, live.Cik));
        harness.FlagOnceListed(DepartedCik, live);

        await harness.ScrapeAt(day, 10, 0);

        harness.SavedAccessions().Should().Equal("0000333333-24-000001", "0000111111-24-000040");
    }

    private static DateTime AtEastern(DateOnly day, int hour, int minute) =>
        TimeZoneInfo.ConvertTimeToUtc(
            day.ToDateTime(new TimeOnly(hour, minute)),
            TimeZoneInfo.FindSystemTimeZoneById("America/New_York")
        );

    private static (FilingData Filing, DateTime AcceptedAt) FiledOn(
        DateOnly day,
        string accession,
        int hour = 12,
        string cik = DepartedCik
    )
    {
        var filing = Filing(cik, accession);
        filing.FilingDate = day;
        return (filing, AtEastern(day, hour, 20));
    }

    private static FilingData Filing(string cik, string accession) =>
        new()
        {
            Cik = cik,
            AccessionNumber = accession,
            Form = "10-K",
            FilingDate = new DateOnly(2024, 3, 1),
            ReportDate = new DateOnly(2023, 12, 31),
            DocumentUrl = $"https://www.sec.gov/Archives/edgar/data/{cik}/{accession}.txt",
        };

    private static string SubmissionHeader(string filerCik, string subjectCik = null) =>
        "<SEC-HEADER>\nFILED AS OF DATE:\t\t20240301\n"
        + (
            subjectCik == null
                ? ""
                : $"SUBJECT COMPANY:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t{subjectCik}\n"
        )
        + $"FILER:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t{filerCik}\n</SEC-HEADER>\n<DOCUMENT>body</DOCUMENT>";

    [Fact]
    public async Task ScrapeDocuments_DepartedPass_KeepsArchiveSlicesOffItsIssuerOnly()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000111111-24-000001"));
        (bool Own, bool Other, bool Open) during = default;
        harness
            .SecEdgarClient.When(client => client.GetCompanyMetadata(DepartedCik))
            .Do(_ =>
                during = (
                    MayEnter(harness.ArchiveSignal, DepartedCik),
                    MayEnter(harness.ArchiveSignal, "0000222222"),
                    IsOpen(harness.ArchiveSignal)
                )
            );

        await harness.Scrape();

        during.Should().Be((false, true, true));
        MayEnter(harness.ArchiveSignal, DepartedCik).Should().BeTrue();
        IsOpen(harness.ArchiveSignal).Should().BeTrue();

        // A cycle that fails while discovering leaves archive work closed until one succeeds.
        harness.FailDiscovery();
        await harness.Scrape();
        IsOpen(harness.ArchiveSignal).Should().BeFalse();
    }

    private static bool MayEnter(SecArchiveWorkSignal signal, string cik)
    {
        using var permit = signal.TryEnterArchive(cik, TimeSpan.Zero);
        return permit != null;
    }

    private static bool IsOpen(SecArchiveWorkSignal signal) =>
        signal.WaitUntilAvailableAsync(CancellationToken.None).IsCompleted;

    private sealed class Harness : IDisposable
    {
        private readonly EquiblesFinancialDbContext _dbContext;
        private readonly List<string> _saved = [];
        private readonly List<string> _passes = [];
        private readonly Dictionary<string, TimeSpan> _passDurations = [];
        private readonly Dictionary<string, Failure> _failures = [];
        private readonly FakeTimeProvider _clock = new(
            new DateTimeOffset(AtEastern(LongAfter, 12, 0), TimeSpan.Zero)
        );
        private CancellationTokenSource _hostStop = new();

        public ISecEdgarClient SecEdgarClient { get; } = Substitute.For<ISecEdgarClient>();
        private readonly IDocumentPersistenceService _persistence =
            Substitute.For<IDocumentPersistenceService>();
        private readonly IFilingDiscoveryService _discovery =
            Substitute.For<IFilingDiscoveryService>();

        public SecArchiveWorkSignal ArchiveSignal { get; } = new();

        public Harness()
        {
            DocumentScraper.ResetDepartedFilerTurnsForTests();
            var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            _dbContext = new EquiblesFinancialDbContext(
                options,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new DocumentOnlyModuleConfiguration(),
                    new MediaModuleConfiguration(),
                }
            );
            _dbContext.Database.EnsureCreated();
            _discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            _discovery
                .DiscoverCompaniesFromRecentFeed(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            _persistence
                .GetKnownFilingKeys(default, default, default, default)
                .ReturnsForAnyArgs(_ => ([.. _saved], []));
            _persistence
                .WhenForAnyArgs(p =>
                    p.Save(
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default
                    )
                )
                .Do(call => _saved.Add(call.ArgAt<string>(7)));
        }

        public EquityIssuer Seed(EquityIssuer issuer)
        {
            _dbContext.Set<EquityIssuer>().Add(issuer);
            _dbContext.SaveChanges();
            return issuer;
        }

        public EquityIssuer SeedDeparted(string ticker, string cik, DateOnly delistedOn) =>
            Seed(
                EquityIssuerSeed.Create(
                    Ticker: ticker,
                    Name: $"{ticker} Inc",
                    Cik: cik,
                    Active: false,
                    DelistedOn: delistedOn,
                    Sic: "2834",
                    EntityType: "operating",
                    FiscalYearEndMonth: 12,
                    FiscalYearEndDay: 31
                )
            );

        public void Stamp(Guid issuerId, DateTime at)
        {
            _dbContext
                .Set<CompanyFilingSyncState>()
                .Add(new CompanyFilingSyncState { EquityIssuerId = issuerId, LastSyncedAt = at });
            _dbContext.SaveChanges();
        }

        public DateTime Now => _clock.GetUtcNow().UtcDateTime;

        public Task ScrapeAt(DateOnly day, int hour, int minute)
        {
            _clock.AdjustTime(new DateTimeOffset(AtEastern(day, hour, minute), TimeSpan.Zero));
            return Scrape();
        }

        // EDGAR's answers for one filer: each filing is listed from its acceptance on, inside the
        // bounds the scraper asks for.
        public void EdgarLists(
            string cik,
            params (FilingData Filing, DateTime AcceptedAt)[] filings
        )
        {
            SecEdgarClient
                .GetCompanyMetadata(cik)
                .Returns(_ =>
                {
                    _passes.Add(cik);
                    _clock.Advance(_passDurations.GetValueOrDefault(cik));
                    ThrowIfFailing(cik, Failure.CompanyRecord);
                    return IsFailing(cik, Failure.EmptyCompanyRecord)
                        ? null
                        : new CompanyMetadata { Cik = cik, FilerCik = cik };
                });
            SecEdgarClient
                .GetCompanyFilings(cik, "10-K", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
                .Returns(call =>
                {
                    ThrowIfFailing(cik, Failure.FilingList);
                    ThrowIfFailing(cik, Failure.FilingListTimeout);
                    ThrowIfFailing(cik, Failure.HostStop);
                    var filedThrough = call.ArgAt<DateOnly?>(3) ?? DateOnly.MaxValue;
                    return filings
                        .Where(f => f.AcceptedAt <= Now && f.Filing.FilingDate <= filedThrough)
                        .Select(f => f.Filing)
                        .ToList();
                });
            SecEdgarClient
                .GetDocumentContent(Arg.Is<FilingData>(f => f.Cik == cik))
                .Returns(_ => SubmissionHeader(cik));
        }

        public void PassTakes(string cik, TimeSpan duration) => _passDurations[cik] = duration;

        public void Fail(string cik, Failure? failure)
        {
            _hostStop = new CancellationTokenSource();
            if (failure is { } kind)
                _failures[cik] = kind;
            else
                _failures.Remove(cik);
        }

        private bool IsFailing(string cik, Failure failure) =>
            _failures.TryGetValue(cik, out var current) && current == failure;

        private void ThrowIfFailing(string cik, Failure failure)
        {
            if (!IsFailing(cik, failure))
                return;
            if (failure == Failure.HostStop)
            {
                _hostStop.Cancel();
                throw new OperationCanceledException(_hostStop.Token);
            }
            if (failure == Failure.FilingListTimeout)
                throw new TaskCanceledException("timeout");
            throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable);
        }

        // The feed flags the company once, right after the other filer's list was read.
        public void FlagOnceListed(string listedCik, EquityIssuer flagged)
        {
            var pending = false;
            SecEdgarClient
                .When(client =>
                    client.GetCompanyFilings(
                        listedCik,
                        "10-K",
                        Arg.Any<DateOnly?>(),
                        Arg.Any<DateOnly?>()
                    )
                )
                .Do(_ => pending = true);
            _discovery
                .DiscoverCompaniesFromRecentFeed(default, default)
                .ReturnsForAnyArgs(_ =>
                {
                    List<EquityIssuer> fresh = pending ? [flagged] : [];
                    pending = false;
                    return fresh;
                });
        }

        // As the company sync leaves a relisted filer: listed again, its stamp dropped.
        public void Relist(Guid issuerId)
        {
            SetListing(issuerId, active: true, delistedOn: null);
            _dbContext.RemoveRange(
                _dbContext.Set<CompanyFilingSyncState>().Where(s => s.EquityIssuerId == issuerId)
            );
            _dbContext.SaveChanges();
        }

        public void Depart(Guid issuerId, DateOnly delistedOn) =>
            SetListing(issuerId, active: false, delistedOn);

        private void SetListing(Guid issuerId, bool active, DateOnly? delistedOn)
        {
            _dbContext.ChangeTracker.Clear();
            var listing = Issuer(issuerId).Presentation.Listing;
            listing.Active = active;
            listing.DelistedOn = delistedOn;
            _dbContext.SaveChanges();
        }

        public void SeedDocument(Guid issuerId, string accession)
        {
            _dbContext
                .Set<Document>()
                .Add(
                    new Document
                    {
                        EquityIssuerId = issuerId,
                        DocumentType = DocumentType.TenK,
                        AccessionNumber = accession,
                        ReportingDate = new DateOnly(2024, 3, 1),
                        ReportingForDate = new DateOnly(2023, 12, 31),
                        ContentId = Guid.NewGuid(),
                    }
                );
            _dbContext.SaveChanges();
        }

        public void EdgarAnswers(
            string cik,
            FilingData filing,
            CompanyMetadata metadata = null,
            string header = null
        )
        {
            SecEdgarClient
                .GetCompanyMetadata(cik)
                .Returns(metadata ?? new CompanyMetadata { Cik = cik, FilerCik = cik });
            SecEdgarClient
                .GetCompanyFilings(cik, "10-K", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
                .Returns([filing]);
            SecEdgarClient
                .GetDocumentContent(
                    Arg.Is<FilingData>(f => f.AccessionNumber == filing.AccessionNumber)
                )
                .Returns(header ?? SubmissionHeader(cik));
        }

        public async Task Scrape(bool resetDepartedThrottle = true)
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
            if (resetDepartedThrottle)
                DocumentScraper.ResetDepartedFilerThrottleForTests();
            _dbContext.ChangeTracker.Clear();
            await BuildScraper().ScrapeDocuments();
            _dbContext.ChangeTracker.Clear();
        }

        public void FailDiscovery() =>
            _discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ThrowsAsyncForAnyArgs(new InvalidOperationException("Simulated failure"));

        public List<string> SavedAccessions() => _saved;

        public List<string> Passes() => _passes;

        public int PassesOf(string cik) => _passes.Count(pass => pass == cik);

        public DateTime LastSyncedAt(Guid issuerId) =>
            _dbContext
                .Set<CompanyFilingSyncState>()
                .Single(s => s.EquityIssuerId == issuerId)
                .LastSyncedAt;

        public bool IsStamped(Guid issuerId) =>
            _dbContext.Set<CompanyFilingSyncState>().Any(s => s.EquityIssuerId == issuerId);

        public EquityIssuer Issuer(Guid id) =>
            _dbContext
                .Set<EquityIssuer>()
                .Include(i => i.Presentation)
                    .ThenInclude(p => p.Listing)
                .Single(i => i.Id == id);

        private DocumentScraper BuildScraper()
        {
            var services = new ServiceCollection();
            services.AddSingleton(_dbContext);
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<DocumentRepository>();
            services.AddScoped<CompanyFilingSyncStateRepository>();
            services.AddSingleton(Substitute.For<IBus>());
            services.AddScoped<EquityIdentityManager>();
            services.AddScoped<SecRegistrantProfileReader>();
            services.AddSingleton(SecEdgarClient);
            var normalizer = Substitute.For<ISecDocumentHtmlNormalizer>();
            normalizer.Normalize(default).ReturnsForAnyArgs("<p>report</p>");
            services.AddSingleton(normalizer);
            var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
            converter.Convert(default).ReturnsForAnyArgs("# Annual report");
            services.AddSingleton(converter);
            services.AddSingleton(Substitute.For<IPdfTextExtractor>());
            services.AddSingleton(_persistence);
            services.AddLogging();
            services.AddSingleton<IOptions<XbrlCaptureOptions>>(
                Options.Create(new XbrlCaptureOptions())
            );
            services.AddScoped<XbrlEnvelopeCaptureService>();
            services.AddSingleton<IOptions<AsFiledHtmlCaptureOptions>>(
                Options.Create(new AsFiledHtmlCaptureOptions())
            );
            services.AddScoped<AsFiledHtmlCaptureService>();
            var scopeFactory = services
                .BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();

            var lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Returns(_hostStop.Token);

            return new DocumentScraper(
                scopeFactory,
                Substitute.For<ICompanySyncService>(),
                _discovery,
                FailingContentProcessors(),
                Options.Create(
                    new DocumentScraperOptions
                    {
                        UseEventDrivenDiscovery = true,
                        DocumentTypesToSync = [DocumentType.TenK],
                        MaxDepartedFilerPassesPerCycle = 1,
                    }
                ),
                Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2020, 1, 1) }),
                Substitute.For<ILogger<DocumentScraper>>(),
                new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
                lifetime,
                ArchiveSignal,
                _clock
            );
        }

        // A processor reads its filing outside the document path's retry, whose backoff is real time.
        private List<IFilingProcessor> FailingContentProcessors()
        {
            if (!_failures.ContainsValue(Failure.FilingContent))
                return [];
            var processor = Substitute.For<IFilingProcessor>();
            processor.CanProcess(default).ReturnsForAnyArgs(true);
            processor.FilterKnownAccessions(default).ReturnsForAnyArgs([]);
            processor
                .Process(default, default)
                .ThrowsAsyncForAnyArgs(
                    new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable)
                );
            return [processor];
        }

        public void Dispose()
        {
            DocumentScraper.ResetDepartedFilerThrottleForTests();
            DocumentScraper.ResetDepartedFilerTurnsForTests();
            _hostStop.Dispose();
            _dbContext.Dispose();
        }
    }
}
