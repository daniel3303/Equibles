using System.Net;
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
public class BeneficialOwnershipDetailSyncServiceTests : ParadeDbMcpTestBase
{
    private const string MorganStanley13G = "0000895421-26-000285";
    private const string AyurMaya13D = "0000902664-25-002531";

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();

    public BeneficialOwnershipDetailSyncServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task SyncMissing_StoresEveryStoredFilingsDetailsAndSkipsForm13F()
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        await SeedFiling(
            "0000895421-26-000001",
            "895421",
            FilingType.Form13F,
            new DateOnly(2026, 8, 14)
        );
        Serve(MorganStanley13G, "sc13ga-morgan-stanley-x0202.xml");
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");

        var more = await Sut().SyncMissing(10, CancellationToken.None);

        more.Should().BeFalse();
        await using var verify = Fixture.CreateDbContext();
        var details = await verify
            .Set<BeneficialOwnershipFiling>()
            .Include(f => f.ReportingPersons)
            .OrderBy(f => f.FilingDate)
            .ToListAsync();
        details.Select(f => f.AccessionNumber).Should().Equal(AyurMaya13D, MorganStanley13G);
        var thirteenG = details[1];
        thirteenG.Rules.Should().Be(Schedule13GRules.QualifiedInstitution);
        thirteenG.IsAmendment.Should().BeTrue();
        thirteenG
            .ReportingPersons.OrderBy(p => p.Ordinal)
            .Select(p => p.Types)
            .Should()
            .Equal(
                ReportingPersonTypes.ParentHoldingCompany | ReportingPersonTypes.Corporation,
                ReportingPersonTypes.BrokerDealer
                    | ReportingPersonTypes.InvestmentAdviser
                    | ReportingPersonTypes.Corporation
            );
        details[0]
            .ReportingPersons.Should()
            .ContainSingle(p => p.IsLead)
            .Which.Cik.Should()
            .Be("1975990");
        await _edgar
            .DidNotReceive()
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                "0000895421-26-000001",
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task SyncMissing_ReadsNewestFirstAndReportsWhatRemains()
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        Serve(MorganStanley13G, "sc13ga-morgan-stanley-x0202.xml");
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");

        (await Sut().SyncMissing(1, CancellationToken.None)).Should().BeTrue();
        (await Accessions()).Should().Equal(MorganStanley13G);

        (await Sut().SyncMissing(1, CancellationToken.None)).Should().BeFalse();
        (await Accessions()).Should().BeEquivalentTo([MorganStanley13G, AyurMaya13D]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SyncMissing_OneDocumentAnsweringLikeAnOutage_IsSkippedAndTheNextIsRead(
        HttpStatusCode? status
    )
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");
        Throw(MorganStanley13G, new HttpRequestException("EDGAR unavailable", null, status));

        await Sut().SyncMissing(10, CancellationToken.None);

        (await Accessions()).Should().Equal(AyurMaya13D);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SyncMissing_TwoOutageAnswersInARow_StopTheWholePassWithoutContinuing(
        HttpStatusCode? status
    )
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(
            "0000895421-26-000001",
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 6, 1)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        await SeedFiling(
            "0000902664-25-000001",
            "1975990",
            FilingType.Schedule13D,
            new DateOnly(2025, 1, 2)
        );
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");
        Throw(MorganStanley13G, new HttpRequestException("EDGAR unavailable", null, status));
        Throw("0000895421-26-000001", new HttpRequestException("EDGAR unavailable", null, status));

        // The batch reaches the 13D and more remain, so only the stop keeps it unread and the pass idle.
        (await Sut().SyncMissing(3, CancellationToken.None))
            .Should()
            .BeFalse();

        (await Accessions()).Should().BeEmpty();
        await _edgar
            .DidNotReceive()
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                AyurMaya13D,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task SyncMissing_EdgarRefusesTheDocument_MarksItUnreadableAndMovesOn(
        HttpStatusCode status
    )
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");
        Throw(MorganStanley13G, new HttpRequestException("Refused", null, status));

        await Sut().SyncMissing(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var details = await verify
            .Set<BeneficialOwnershipFiling>()
            .ToDictionaryAsync(f => f.AccessionNumber);
        details[MorganStanley13G].IsUnreadable.Should().BeTrue();
        details[AyurMaya13D].IsUnreadable.Should().BeFalse();
    }

    [Fact]
    public async Task SyncMissing_TimeoutOrUnexpectedFailure_SkipsTheDocumentWithoutMarkingIt()
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        await SeedFiling(
            "0000902664-25-000001",
            "1975990",
            FilingType.Schedule13D,
            new DateOnly(2025, 1, 2)
        );
        Serve("0000902664-25-000001", "sc13d-multiple-type-codes.xml");
        Throw(MorganStanley13G, new TaskCanceledException("The request timed out"));
        Throw(AyurMaya13D, new InvalidOperationException("Unexpected"));

        await Sut().SyncMissing(10, CancellationToken.None);

        (await Accessions()).Should().Equal("0000902664-25-000001");
    }

    [Fact]
    public async Task SyncMissing_PassThatStoresNothing_DoesNotContinueAtOnce()
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        Serve(AyurMaya13D, "sc13d-multiple-type-codes.xml");
        Throw(MorganStanley13G, new TaskCanceledException("The request timed out"));

        // More remain, but the only document read this pass failed.
        (await Sut().SyncMissing(1, CancellationToken.None))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task SyncMissing_MissingOrUnparseableDocument_IsMarkedOnceAndNotRefetched()
    {
        await SeedFiling(
            MorganStanley13G,
            "895421",
            FilingType.Schedule13G,
            new DateOnly(2026, 10, 9)
        );
        await SeedFiling(AyurMaya13D, "1975990", FilingType.Schedule13D, new DateOnly(2025, 5, 23));
        // EDGAR answers a 404 with no bytes; the other document is not XML.
        _edgar
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                MorganStanley13G,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns([]);
        _edgar
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                AyurMaya13D,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns("<html>not a schedule</html"u8.ToArray());

        await Sut().SyncMissing(10, CancellationToken.None);
        await Sut().SyncMissing(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var details = await verify
            .Set<BeneficialOwnershipFiling>()
            .Include(f => f.ReportingPersons)
            .ToListAsync();
        details
            .Should()
            .HaveCount(2)
            .And.OnlyContain(f => f.IsUnreadable && f.ReportingPersons.Count == 0);
        await _edgar
            .Received(2)
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Write_SameAccessionTwice_KeepsOnlyTheLatestPersons()
    {
        var writer = Writer();
        var parser = new Filing13DGXmlParser();
        var filing = parser.ParseFiling(
            Asset("sc13ga-morgan-stanley-x0202.xml"),
            MorganStanley13G,
            "0000895421",
            new DateOnly(2026, 10, 9)
        );

        await writer.Write(filing, CancellationToken.None);
        filing.ReportingPersons.RemoveAt(1);
        await writer.Write(filing, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<BeneficialOwnershipFiling>().CountAsync()).Should().Be(1);
        (await verify.Set<BeneficialOwnershipReportingPerson>().Select(p => p.Name).ToListAsync())
            .Should()
            .Equal("Morgan Stanley");
    }

    [Fact]
    public async Task Write_ConcurrentWriterStoresTheAccessionFirst_KeepsItsRowWithoutFailing()
    {
        var filing = new Filing13DGXmlParser().ParseFiling(
            Asset("sc13ga-morgan-stanley-x0202.xml"),
            MorganStanley13G,
            "0000895421",
            new DateOnly(2026, 10, 9)
        );
        await using var other = Fixture.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        other.Add(
            new BeneficialOwnershipFiling
            {
                AccessionNumber = MorganStanley13G,
                FilingType = FilingType.Schedule13G,
                FilingDate = new DateOnly(2026, 10, 9),
                IsUnreadable = true,
            }
        );
        await other.SaveChangesAsync();

        // The write's delete cannot see the uncommitted row, so its insert waits on the unique
        // index until the other transaction commits and then fails with a unique violation.
        var write = Writer().Write(filing, CancellationToken.None);
        await WaitForALockWait();
        await transaction.CommitAsync();
        await write;

        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<BeneficialOwnershipFiling>().SingleAsync())
            .IsUnreadable.Should()
            .BeTrue();
        (await verify.Set<BeneficialOwnershipReportingPerson>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SyncMissing_BoundedXmlReplay_ReReadsRecentXmlForClosing8KIssuerOnceAndSkipsOthers()
    {
        const string twoSeasAccession = "0000902664-26-004833";
        const string unrelatedAccession = "0000895421-26-000999";

        var closingIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AOMC",
            Name: "American Ocean Minerals Corporation",
            Cik: "0000798528"
        );
        DbContext.AddRange(
            closingIssuer,
            new Equibles.Sec.Data.Models.Document
            {
                EquityIssuerId = closingIssuer.Id,
                DocumentType = Equibles.Sec.Data.Models.DocumentType.EightK,
                ReportingDate = new DateOnly(2026, 12, 11),
                ReportingForDate = new DateOnly(2026, 12, 9),
                AccessionNumber = "0001193125-26-493784",
                Items = "1.01,2.01,3.02,5.03",
                Content = new Equibles.Media.Data.Models.File
                {
                    Name = "primary-doc",
                    Extension = "txt",
                    ContentType = "text/plain",
                    Size = 1,
                    FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
                },
            },
            // Stored before XmlParserVersion existed: eligible for bounded replay because issuer filed a closing 8-K.
            new BeneficialOwnershipFiling
            {
                AccessionNumber = twoSeasAccession,
                FilingType = FilingType.Schedule13D,
                IsAmendment = true,
                FilingDate = new DateOnly(2026, 12, 11),
                DateOfEvent = new DateOnly(2026, 12, 9),
                FilerCik = "1823138",
                IssuerCik = "798528",
                IssuerCusip = "028710101",
                XmlParserVersion = null,
            },
            // Stored before XmlParserVersion existed for an issuer with NO closing 8-K: must NOT be refetched.
            new BeneficialOwnershipFiling
            {
                AccessionNumber = unrelatedAccession,
                FilingType = FilingType.Schedule13G,
                IsAmendment = true,
                FilingDate = new DateOnly(2026, 12, 11),
                FilerCik = "895421",
                IssuerCik = "9999999",
                XmlParserVersion = null,
            }
        );
        await DbContext.SaveChangesAsync();
        Serve(twoSeasAccession, "sc13da-twoseas-aomc.xml");

        await Sut().SyncMissing(10, CancellationToken.None);
        // Second pass must NOT re-fetch once XmlParserVersion is stamped.
        await Sut().SyncMissing(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var replayed = await verify
            .Set<BeneficialOwnershipFiling>()
            .SingleAsync(f => f.AccessionNumber == twoSeasAccession);
        replayed.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        replayed.IssuerSuppliedSharesOutstanding.Should().Be(32_162_338);
        replayed.IssuerSuppliedSharesOutstandingAsOf.Should().Be(new DateOnly(2026, 12, 9));
        replayed.SecuritiesClassTitle.Should().Be("Common Stock, par value $0.0001 per share");

        await _edgar
            .Received(1)
            .GetDocumentFileBytes(
                "1823138",
                twoSeasAccession,
                "primary_doc.xml",
                Arg.Any<CancellationToken>()
            );
        await _edgar
            .DidNotReceive()
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                unrelatedAccession,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData("404")]
    [InlineData("empty")]
    [InlineData("malformed")]
    public async Task SyncMissing_ReplayFailure_PreservesGoodFilingAndPersonsAndAdvancesQueue(
        string failureMode
    )
    {
        const string failingAccession = "0000902664-26-004901";
        const string nextAccession = "0000902664-26-004833";

        var closingIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AOMC",
            Name: "American Ocean Minerals Corporation",
            Cik: "0000798528"
        );
        DbContext.AddRange(
            closingIssuer,
            new Equibles.Sec.Data.Models.Document
            {
                EquityIssuerId = closingIssuer.Id,
                DocumentType = Equibles.Sec.Data.Models.DocumentType.EightK,
                ReportingDate = new DateOnly(2026, 12, 11),
                ReportingForDate = new DateOnly(2026, 12, 9),
                AccessionNumber = "0001193125-26-493784",
                Items = "2.01,3.02",
                Content = new Equibles.Media.Data.Models.File
                {
                    Name = "primary-doc",
                    Extension = "txt",
                    ContentType = "text/plain",
                    Size = 1,
                    FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
                },
            },
            new BeneficialOwnershipFiling
            {
                AccessionNumber = failingAccession,
                FilingType = FilingType.Schedule13D,
                IsAmendment = true,
                FilingDate = new DateOnly(2026, 12, 12),
                DateOfEvent = new DateOnly(2026, 12, 9),
                FilerCik = "1823138",
                IssuerCik = "798528",
                IssuerCusip = "028710101",
                XmlParserVersion = null,
                ReportingPersons =
                [
                    new BeneficialOwnershipReportingPerson
                    {
                        Ordinal = 0,
                        Cik = "1823138",
                        Name = "Existing Good Holder LP",
                        AggregateAmountOwned = 633_711,
                        PercentOfClass = 2.0m,
                        IsLead = true,
                    },
                ],
            },
            new BeneficialOwnershipFiling
            {
                AccessionNumber = nextAccession,
                FilingType = FilingType.Schedule13D,
                IsAmendment = true,
                FilingDate = new DateOnly(2026, 12, 11),
                DateOfEvent = new DateOnly(2026, 12, 9),
                FilerCik = "1823138",
                IssuerCik = "798528",
                IssuerCusip = "028710101",
                XmlParserVersion = null,
                ReportingPersons =
                [
                    new BeneficialOwnershipReportingPerson
                    {
                        Ordinal = 0,
                        Cik = "1823138",
                        Name = "Preserved Lead Person",
                        AggregateAmountOwned = 633_711,
                        PercentOfClass = 2.0m,
                        IsLead = true,
                    },
                ],
            }
        );
        await DbContext.SaveChangesAsync();

        if (failureMode == "404")
            Throw(
                failingAccession,
                new HttpRequestException("Not Found", null, HttpStatusCode.NotFound)
            );
        else if (failureMode == "empty")
            _edgar
                .GetDocumentFileBytes(
                    Arg.Any<string>(),
                    failingAccession,
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns([]);
        else
            _edgar
                .GetDocumentFileBytes(
                    Arg.Any<string>(),
                    failingAccession,
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns("<broken-xml"u8.ToArray());

        Serve(nextAccession, "sc13da-twoseas-aomc.xml");

        await Sut().SyncMissing(10, CancellationToken.None);
        // Second pass must NOT re-fetch either accession (no queue starvation).
        await Sut().SyncMissing(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var failed = await verify
            .Set<BeneficialOwnershipFiling>()
            .Include(f => f.ReportingPersons)
            .SingleAsync(f => f.AccessionNumber == failingAccession);
        failed
            .IsUnreadable.Should()
            .BeFalse("replay failure must never wipe an existing good filing");
        failed.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        failed
            .ReportingPersons.Should()
            .ContainSingle()
            .Which.Name.Should()
            .Be("Existing Good Holder LP");

        var succeeded = await verify
            .Set<BeneficialOwnershipFiling>()
            .Include(f => f.ReportingPersons)
            .SingleAsync(f => f.AccessionNumber == nextAccession);
        succeeded.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        succeeded.IssuerSuppliedSharesOutstanding.Should().Be(32_162_338);
        succeeded
            .ReportingPersons.Should()
            .ContainSingle(
                "replay must update only the new fields without touching existing persons"
            )
            .Which.Name.Should()
            .Be("Preserved Lead Person");

        await _edgar
            .Received(1)
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                failingAccession,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task SyncMissing_SettledNonClosingHistoricalXmlRows_AreRetiredInDbWithoutEdgarFetch()
    {
        const string oldUnrelatedAccession = "0000895421-26-000111";
        DbContext.Add(
            new BeneficialOwnershipFiling
            {
                AccessionNumber = oldUnrelatedAccession,
                FilingType = FilingType.Schedule13G,
                IsAmendment = true,
                FilingDate = new DateOnly(2026, 10, 1),
                FilerCik = "895421",
                IssuerCik = "9999999",
                XmlParserVersion = null,
            }
        );
        await DbContext.SaveChangesAsync();

        await Sut().SyncMissing(10, CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var row = await verify
            .Set<BeneficialOwnershipFiling>()
            .SingleAsync(f => f.AccessionNumber == oldUnrelatedAccession);
        row.XmlParserVersion.Should().Be(Filing13DGXmlParser.CurrentVersion);
        await _edgar
            .DidNotReceive()
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    private async Task WaitForALockWait()
    {
        await using var probe = Fixture.CreateDbContext();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (
            await probe
                .Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE wait_event_type = 'Lock'"
                )
                .SingleAsync() == 0
        )
        {
            DateTime
                .UtcNow.Should()
                .BeBefore(deadline, "the write should block on the unique index");
            await Task.Delay(50);
        }
    }

    private void Serve(string accession, string asset) =>
        _edgar
            .GetDocumentFileBytes(
                Arg.Any<string>(),
                accession,
                "primary_doc.xml",
                Arg.Any<CancellationToken>()
            )
            .Returns(System.Text.Encoding.UTF8.GetBytes(Asset(asset)));

    private void Throw(string accession, Exception exception) =>
        _edgar
            .GetDocumentFileBytes(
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

    private async Task<List<string>> Accessions()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify
            .Set<BeneficialOwnershipFiling>()
            .Select(f => f.AccessionNumber)
            .ToListAsync();
    }

    private async Task SeedFiling(
        string accession,
        string cik,
        FilingType type,
        DateOnly filingDate
    )
    {
        var holder =
            await DbContext.Set<InstitutionalHolder>().FirstOrDefaultAsync(h => h.Cik == cik)
            ?? new InstitutionalHolder { Cik = cik, Name = "Holder " + cik };
        DbContext.Add(
            new InstitutionalFiling
            {
                AccessionNumber = accession,
                InstitutionalHolder = holder,
                FilingDate = filingDate,
                ReportDate = filingDate,
                FilingType = type,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private BeneficialOwnershipDetailWriter Writer() =>
        new(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), Fixture.CreateDbContext())
            ),
            NullLogger<BeneficialOwnershipDetailWriter>()
        );

    private BeneficialOwnershipDetailSyncService Sut()
    {
        var context = Fixture.CreateDbContext();
        return new BeneficialOwnershipDetailSyncService(
            context,
            _edgar,
            new Filing13DGXmlParser(),
            Writer(),
            NullLogger<BeneficialOwnershipDetailSyncService>()
        );
    }
}
