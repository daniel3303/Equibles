using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class Schedule13DGClassTitleReplayServiceTests : ParadeDbMcpTestBase
{
    private const string Structured = "0000895421-26-000285";
    private const string Text = "0000909012-24-000001";

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public Schedule13DGClassTitleReplayServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task ReplayTitles_StructuredAndTextFilings_WritesTheTitleAndItsStampAndNothingElse()
    {
        Seed(Structured, new DateOnly(2026, 10, 9), row => row.XmlParserVersion = 1);
        Seed(Text, new DateOnly(2024, 12, 16), row => row.ParserVersion = 1);
        await DbContext.SaveChangesAsync();
        var before = await StoredExceptTitle();
        Serve(Structured, "primary_doc.xml", Asset("sc13ga-morgan-stanley-x0202.xml"));
        Serve(Text, $"{Text}.txt", TextSubmission());

        var more = await Sut().ReplayTitles(10, CancellationToken.None);

        more.Should().BeFalse();
        var rows = await Rows();
        rows[Structured].SecuritiesClassTitle.Should().NotBeNullOrWhiteSpace();
        rows[Text]
            .SecuritiesClassTitle.Should()
            .Be("Class A common stock, par value of $0.00001 per share");
        rows.Values.Should()
            .OnlyContain(row =>
                row.ClassTitleReadStatus == ClassTitleReadStatus.Stated
                && row.ClassTitleRetryAt == null
            );
        (await StoredExceptTitle()).Should().Be(before);
    }

    [Fact]
    public async Task ReplayTitles_BoundedPass_ReadsTheNewestFirstAndContinues()
    {
        Seed("0000000001-24-000001", new DateOnly(2024, 1, 2));
        Seed("0000000001-26-000001", new DateOnly(2026, 1, 2));
        Seed("0000000001-25-000001", new DateOnly(2025, 1, 2));
        await DbContext.SaveChangesAsync();

        (await Sut().ReplayTitles(2, CancellationToken.None)).Should().BeTrue();

        var rows = await Rows();
        rows["0000000001-26-000001"].ClassTitleReadStatus.Should().NotBeNull();
        rows["0000000001-25-000001"].ClassTitleReadStatus.Should().NotBeNull();
        rows["0000000001-24-000001"].ClassTitleReadStatus.Should().BeNull();
        (await Sut().ReplayTitles(2, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ReplayTitles_TransientFailure_StaysEligibleWhileTerminalOutcomesDrain()
    {
        const string transient = "0000000002-26-000009";
        const string notServed = "0000000002-26-000008";
        const string gone = "0000000002-26-000007";
        const string malformed = "0000000002-26-000006";
        const string refusedText = "0000000002-24-000005";
        const string untitled = "0000000002-26-000004";
        const string unaddressable = "0000000002-26-000003";
        foreach (var accession in new[] { transient, notServed, gone, malformed, untitled })
            Seed(accession, new DateOnly(2026, 11, 2));
        Seed(refusedText, new DateOnly(2024, 2, 13), row => row.ParserVersion = 1);
        Seed(
            unaddressable,
            new DateOnly(2026, 11, 2),
            row =>
            {
                row.FilerCik = null;
                row.IssuerCik = null;
            }
        );
        await DbContext.SaveChangesAsync();
        Throw(transient, HttpStatusCode.ServiceUnavailable);
        Serve(notServed, "primary_doc.xml", "");
        Throw(gone, HttpStatusCode.Gone);
        Serve(malformed, "primary_doc.xml", "<edgarSubmission><broken");
        Serve(refusedText, $"{refusedText}.txt", "no header here");
        var structured = Asset("sc13ga-morgan-stanley-x0202.xml");
        Serve(
            untitled,
            "primary_doc.xml",
            Regex.Replace(
                structured,
                "<(\\w+:)?securitiesClassTitle>.*?</(\\w+:)?securitiesClassTitle>",
                ""
            )
        );

        await Sut().ReplayTitles(10, CancellationToken.None);

        var rows = await Rows();
        rows[untitled].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.NotStated);
        foreach (var accession in new[] { notServed, gone, malformed, refusedText, unaddressable })
            rows[accession].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Refused);
        rows[transient].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.RetryPending);
        rows[transient].ClassTitleRetryAt.Should().BeAfter(_now.UtcDateTime);
        rows.Values.Should().OnlyContain(row => row.SecuritiesClassTitle == null);

        // Inside the backoff nothing is read again.
        _edgar.ClearReceivedCalls();
        await Sut().ReplayTitles(10, CancellationToken.None);
        _edgar.ReceivedCalls().Should().BeEmpty();

        // Past it, only the transient failure is.
        _now += Schedule13DGClassTitleReplayService.RetryWait(1);
        Serve(transient, "primary_doc.xml", structured);
        await Sut().ReplayTitles(10, CancellationToken.None);

        _edgar.ReceivedCalls().Should().ContainSingle();
        var retried = (await Rows())[transient];
        retried.ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Stated);
        retried.ClassTitleRetryAt.Should().BeNull();
    }

    [Fact]
    public async Task ReplayTitles_TwoFailuresInARow_EndThePassAndLeaveTheRestUnread()
    {
        Seed("0000000003-26-000003", new DateOnly(2026, 3, 3));
        Seed("0000000003-26-000002", new DateOnly(2026, 2, 2));
        Seed("0000000003-26-000001", new DateOnly(2026, 1, 1));
        await DbContext.SaveChangesAsync();
        Throw("0000000003-26-000003", HttpStatusCode.Forbidden);
        // EDGAR's own notice, served with a 200, says nothing about the filing.
        Serve("0000000003-26-000002", "primary_doc.xml", "<!DOCTYPE html><html>maintenance</html>");

        (await Sut().ReplayTitles(2, CancellationToken.None)).Should().BeFalse();

        var rows = await Rows();
        rows["0000000003-26-000003"]
            .ClassTitleReadStatus.Should()
            .Be(ClassTitleReadStatus.RetryPending);
        rows["0000000003-26-000002"]
            .ClassTitleReadStatus.Should()
            .Be(ClassTitleReadStatus.RetryPending);
        rows["0000000003-26-000001"].ClassTitleReadStatus.Should().BeNull();
    }

    // Review finding 1: newer filings that keep failing must not hold back an unread older one.
    [Fact]
    public async Task ReplayTitles_NewerFilingsKeepFailing_StillReadsTheOlderUnreadOnes()
    {
        string[] failing =
        [
            "0000000005-26-000009",
            "0000000005-26-000008",
            "0000000005-26-000007",
            "0000000005-26-000006",
            "0000000005-26-000005",
        ];
        const string older = "0000000005-24-000001";
        const string oldest = "0000000005-23-000001";
        foreach (var accession in failing)
        {
            Seed(accession, new DateOnly(2026, 11, 2));
            Throw(accession, HttpStatusCode.Forbidden);
        }
        Seed(older, new DateOnly(2024, 1, 2));
        Seed(oldest, new DateOnly(2023, 11, 2));
        await DbContext.SaveChangesAsync();
        var structured = Asset("sc13ga-morgan-stanley-x0202.xml");
        Serve(older, "primary_doc.xml", structured);
        Serve(oldest, "primary_doc.xml", structured);

        // Half an hour apart, the first two failures are due again by the third pass.
        for (var pass = 0; pass < 3; pass++)
        {
            await Sut().ReplayTitles(10, CancellationToken.None);
            _now += TimeSpan.FromMinutes(30);
        }

        var rows = await Rows();
        rows[older].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Stated);
        rows[oldest].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Stated);
        failing
            .Select(accession => rows[accession].ClassTitleReadStatus)
            .Should()
            .OnlyContain(status => status == ClassTitleReadStatus.RetryPending);
    }

    [Fact]
    public async Task ReplayTitles_FailuresThatNeverPass_WaitLongerEachTimeAndEndAbandoned()
    {
        const string accession = "0000000006-26-000001";
        Seed(accession, new DateOnly(2026, 11, 2));
        await DbContext.SaveChangesAsync();
        Throw(accession, HttpStatusCode.Forbidden);

        var waits = new List<double>();
        for (var read = 1; read < Schedule13DGClassTitleReplayService.MaxFailedReads; read++)
        {
            await Sut().ReplayTitles(10, CancellationToken.None);
            var row = (await Rows())[accession];
            row.ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.RetryPending);
            waits.Add((row.ClassTitleRetryAt.Value - _now.UtcDateTime).TotalHours);
            _now = new DateTimeOffset(row.ClassTitleRetryAt.Value, TimeSpan.Zero);
        }
        await Sut().ReplayTitles(10, CancellationToken.None);

        waits.Should().Equal(1, 2, 4, 8, 16);
        var final = (await Rows())[accession];
        final.ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Abandoned);
        final.ClassTitleRetryAt.Should().BeNull();
        _edgar.ClearReceivedCalls();
        _now += TimeSpan.FromDays(30);
        await Sut().ReplayTitles(10, CancellationToken.None);
        _edgar.ReceivedCalls().Should().BeEmpty();
    }

    // Review finding 2: such a row does not say whether its filing is XML or text.
    [Fact]
    public async Task ReplayTitles_UnreadableFilingOfUnknownFormat_TriesBothDocumentsBeforeRefusing()
    {
        const string neither = "0000000007-24-000001";
        foreach (var accession in new[] { Text, neither })
        {
            await Writer()
                .WriteUnreadable(
                    accession,
                    FilingType.Schedule13G,
                    new DateOnly(2024, 12, 16),
                    "19617",
                    CancellationToken.None
                );
        }
        Serve(Text, "primary_doc.xml", "");
        Serve(Text, $"{Text}.txt", TextSubmission());
        Serve(neither, "primary_doc.xml", "");
        Serve(neither, $"{neither}.txt", "");

        await Sut().ReplayTitles(10, CancellationToken.None);

        var rows = await Rows();
        rows[Text].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Stated);
        rows[Text].SecuritiesClassTitle.Should().StartWith("Class A common stock");
        rows[Text].IsUnreadable.Should().BeTrue();
        rows[neither].ClassTitleReadStatus.Should().Be(ClassTitleReadStatus.Refused);
        _edgar.ReceivedCalls().Should().HaveCount(4);
    }

    // Review finding 4: the client cancels on the host's stop, before the worker's own token.
    [Fact]
    public async Task ReplayTitles_HostStopCancelsTheRequest_LeavesTheFilingUnread()
    {
        const string accession = "0000000008-26-000001";
        Seed(accession, new DateOnly(2026, 11, 2));
        await DbContext.SaveChangesAsync();
        Throw(accession, new TaskCanceledException());

        var act = () => Sut().ReplayTitles(10, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var row = (await Rows())[accession];
        row.ClassTitleReadStatus.Should().BeNull();
        row.ClassTitleFailedReads.Should().Be(0);
    }

    [Fact]
    public async Task ReplayTitles_RequestTimeout_IsAFailedRead()
    {
        const string accession = "0000000008-26-000002";
        Seed(accession, new DateOnly(2026, 11, 2));
        await DbContext.SaveChangesAsync();
        // The shape HttpClient gives its own timeout.
        Throw(accession, new TaskCanceledException("timed out", new TimeoutException()));

        await Sut().ReplayTitles(10, CancellationToken.None);

        (await Rows())[accession]
            .ClassTitleReadStatus.Should()
            .Be(ClassTitleReadStatus.RetryPending);
    }

    [Fact]
    public async Task ReplayTitles_FilingWithATitleOrAShareCount_IsNeverReadOrWritten()
    {
        Seed(
            "0000000004-26-000001",
            new DateOnly(2026, 1, 1),
            row => row.SecuritiesClassTitle = "Ordinary Shares"
        );
        Seed(
            "0000000004-26-000002",
            new DateOnly(2026, 1, 1),
            row => row.IssuerSuppliedSharesOutstanding = 1_000_000
        );
        await DbContext.SaveChangesAsync();

        (await Sut().ReplayTitles(10, CancellationToken.None)).Should().BeFalse();
        // Nor by a read that raced the write which stored them.
        foreach (var accession in new[] { "0000000004-26-000001", "0000000004-26-000002" })
        {
            await Writer()
                .WriteClassTitle(
                    accession,
                    ClassTitleReadStatus.Stated,
                    "Common Stock",
                    null,
                    0,
                    CancellationToken.None
                );
        }

        _edgar.ReceivedCalls().Should().BeEmpty();
        var rows = await Rows();
        rows["0000000004-26-000001"].SecuritiesClassTitle.Should().Be("Ordinary Shares");
        rows["0000000004-26-000002"].SecuritiesClassTitle.Should().BeNull();
    }

    // What the replay takes is pending, and so is what it must leave alone but nobody has settled.
    [Fact]
    public async Task PendingClassTitles_HoldEveryUntitledFilingWithoutAFinalOutcome()
    {
        const string unread = "0000000009-26-000001";
        const string due = "0000000009-26-000002";
        const string waiting = "0000000009-26-000003";
        const string countOnly = "0000000009-26-000004";
        const string countRefused = "0000000009-26-000005";
        var filed = new DateOnly(2026, 11, 2);
        void SeedEnded(
            string accession,
            ClassTitleReadStatus status,
            double? retryInHours = null
        ) =>
            Seed(
                accession,
                filed,
                row =>
                {
                    row.ClassTitleReadStatus = status;
                    row.ClassTitleRetryAt = retryInHours is { } hours
                        ? _now.UtcDateTime.AddHours(hours)
                        : null;
                }
            );
        Seed(unread, filed);
        SeedEnded(due, ClassTitleReadStatus.RetryPending, -1);
        SeedEnded(waiting, ClassTitleReadStatus.RetryPending, 1);
        Seed(countOnly, filed, row => row.IssuerSuppliedSharesOutstanding = 1_000_000);
        Seed(
            countRefused,
            filed,
            row =>
            {
                row.IssuerSuppliedSharesOutstanding = 1_000_000;
                row.ClassTitleReadStatus = ClassTitleReadStatus.Refused;
            }
        );
        SeedEnded("0000000009-26-000006", ClassTitleReadStatus.Refused);
        SeedEnded("0000000009-26-000007", ClassTitleReadStatus.Abandoned);
        SeedEnded("0000000009-26-000008", ClassTitleReadStatus.NotStated);
        Seed(
            "0000000009-26-000009",
            filed,
            row =>
            {
                row.SecuritiesClassTitle = "Common Stock";
                row.ClassTitleReadStatus = ClassTitleReadStatus.Stated;
            }
        );
        Seed("0000000009-26-000010", filed, row => row.SecuritiesClassTitle = "Common Stock");
        await DbContext.SaveChangesAsync();
        Throw(unread, HttpStatusCode.Gone);
        Throw(due, HttpStatusCode.Gone);
        var filings = new BeneficialOwnershipFilingDetailRepository(Fixture.CreateDbContext());
        Task<List<string>> Pending() =>
            filings.GetPendingClassTitles().Select(filing => filing.AccessionNumber).ToListAsync();

        (await Pending()).Should().BeEquivalentTo([unread, due, waiting, countOnly, countRefused]);
        (await filings.CountFinalWithoutTitle(CancellationToken.None))
            .Should()
            .BeEquivalentTo(
                new Dictionary<ClassTitleReadStatus, int>
                {
                    [ClassTitleReadStatus.NotStated] = 1,
                    [ClassTitleReadStatus.Refused] = 1,
                    [ClassTitleReadStatus.Abandoned] = 1,
                }
            );

        await Sut().ReplayTitles(10, CancellationToken.None);

        // The replay took exactly the two it could, and a final outcome settled them.
        _edgar.ReceivedCalls().Should().HaveCount(2);
        (await Pending()).Should().BeEquivalentTo([waiting, countOnly, countRefused]);
        (await filings.CountFinalWithoutTitle(CancellationToken.None))[ClassTitleReadStatus.Refused]
            .Should()
            .Be(3);
    }

    private void Seed(
        string accession,
        DateOnly filed,
        Action<BeneficialOwnershipFiling> configure = null
    )
    {
        var row = new BeneficialOwnershipFiling
        {
            AccessionNumber = accession,
            FilingType = FilingType.Schedule13G,
            IsAmendment = true,
            FilingDate = filed,
            DateOfEvent = filed,
            FilerCik = "895421",
            IssuerCik = "1045810",
            IssuerCusip = "67066G104",
            Rules = Schedule13GRules.QualifiedInstitution,
            ReadAt = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc),
            ReportingPersons =
            [
                new BeneficialOwnershipReportingPerson
                {
                    Name = "Stored Person",
                    AggregateAmountOwned = 7,
                    PercentOfClass = 1.5m,
                    IsLead = true,
                },
            ],
        };
        configure?.Invoke(row);
        DbContext.Add(row);
    }

    private void Serve(string accession, string filename, string content) =>
        _edgar
            .GetDocumentFileBytesBehindOthers(
                Arg.Any<string>(),
                accession,
                filename,
                Arg.Any<CancellationToken>()
            )
            .Returns(Encoding.UTF8.GetBytes(content));

    private void Throw(string accession, HttpStatusCode status) =>
        Throw(accession, new HttpRequestException("refused", null, status));

    private void Throw(string accession, Exception exception) =>
        _edgar
            .GetDocumentFileBytesBehindOthers(
                Arg.Any<string>(),
                accession,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(exception);

    private static string Asset(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Holdings13DG", name)
        );

    // The recorded submission under this test's accession, which the reader checks.
    private static string TextSubmission() =>
        Regex.Replace(
            Asset("sc13g-html-jpmorgan-lyft.txt"),
            @"(?<=ACCESSION NUMBER:\s*)[\d-]+",
            Text
        );

    private async Task<Dictionary<string, BeneficialOwnershipFiling>> Rows()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify
            .Set<BeneficialOwnershipFiling>()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.AccessionNumber);
    }

    // Every mapped column of the filings and their persons, except the four the replay writes.
    private async Task<string> StoredExceptTitle()
    {
        await using var verify = Fixture.CreateDbContext();
        var filings = await verify
            .Set<BeneficialOwnershipFiling>()
            .OrderBy(row => row.AccessionNumber)
            .ToListAsync();
        var persons = await verify
            .Set<BeneficialOwnershipReportingPerson>()
            .OrderBy(person => person.Id)
            .ToListAsync();
        string[] written =
        [
            nameof(BeneficialOwnershipFiling.SecuritiesClassTitle),
            nameof(BeneficialOwnershipFiling.ClassTitleReadStatus),
            nameof(BeneficialOwnershipFiling.ClassTitleRetryAt),
            nameof(BeneficialOwnershipFiling.ClassTitleFailedReads),
        ];
        return JsonSerializer.Serialize(
            filings
                .Cast<object>()
                .Concat(persons)
                .Select(entity =>
                    verify
                        .Entry(entity)
                        .Properties.Where(property => !written.Contains(property.Metadata.Name))
                        .ToDictionary(
                            property => property.Metadata.Name,
                            property => property.CurrentValue
                        )
                )
        );
    }

    private BeneficialOwnershipDetailWriter Writer() =>
        new(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), Fixture.CreateDbContext())
            ),
            NullLogger<BeneficialOwnershipDetailWriter>()
        );

    private Schedule13DGClassTitleReplayService Sut() =>
        new(
            new BeneficialOwnershipFilingDetailRepository(Fixture.CreateDbContext()),
            _edgar,
            new Filing13DGXmlParser(),
            new Filing13DGTextParser(),
            Writer(),
            NullLogger<Schedule13DGClassTitleReplayService>(),
            new Clock(_now)
        );

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
