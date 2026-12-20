using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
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
        _now += Schedule13DGClassTitleReplayService.RetryBackoff;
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
                    CancellationToken.None
                );
        }

        _edgar.ReceivedCalls().Should().BeEmpty();
        var rows = await Rows();
        rows["0000000004-26-000001"].SecuritiesClassTitle.Should().Be("Ordinary Shares");
        rows["0000000004-26-000002"].SecuritiesClassTitle.Should().BeNull();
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
        _edgar
            .GetDocumentFileBytesBehindOthers(
                Arg.Any<string>(),
                accession,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new HttpRequestException("refused", null, status));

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

    // Every mapped column of the filings and their persons, except the three the replay writes.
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
            Fixture.CreateDbContext(),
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
