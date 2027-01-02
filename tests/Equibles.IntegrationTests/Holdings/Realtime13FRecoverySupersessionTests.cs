using System.Globalization;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class Realtime13FRecoverySupersessionTests : IAsyncLifetime
{
    private const string Cik = "1067984";
    private const string Original = "0004000000-26-000001";
    private const string Placeholder = "0004000000-26-000002";
    private const string SameDayAddition = "0004000000-26-000003";
    private const string Restatement = "0004000000-26-000004";
    private const string LaterAddition = "0004000000-26-000005";
    private static readonly DateOnly Report = new(2024, 9, 30);
    private static readonly DateOnly OriginalFiled = new(2024, 11, 14);
    private static readonly DateOnly PlaceholderFiled = new(2024, 11, 20);
    private static readonly DateOnly RestatementFiled = new(2024, 12, 1);
    private static readonly DateOnly LaterFiled = new(2024, 12, 2);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly CultureInfo _previousCulture;

    public Realtime13FRecoverySupersessionTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
        _previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            ctx.Dispose();
        CultureInfo.CurrentCulture = _previousCulture;
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ProvidaShapedTail_SettlesThePlaceholderAndKeepsTheFinalBook()
    {
        await SeedPendingOriginalAndPlaceholder();
        var edgar = TailEdgar();
        await Recover(edgar);

        using var verify = FreshContext();
        var rows = await verify
            .Set<HoldingsImportFailure>()
            .ToDictionaryAsync(row => row.AccessionNumber);
        rows[Original].ResolvedAt.Should().NotBeNull();
        rows[Placeholder].ResolvedAt.Should().NotBeNull();
        rows[Placeholder].Reason.Should().Be(HoldingsImportFailureReason.SupersededByRestatement);
        var holdings = await verify.Set<InstitutionalHolding>().ToListAsync();
        holdings.Should().ContainSingle();
        holdings[0].AccessionNumber.Should().Be(LaterAddition);
        holdings[0].Cusip.Should().Be("594918104");
        holdings[0].Shares.Should().Be(25);
        (await verify.Set<ProcessedFiling>().Select(row => row.AccessionNumber).ToListAsync())
            .Should()
            .Contain([Original, Placeholder, SameDayAddition, Restatement, LaterAddition]);
    }

    [Theory]
    [InlineData("restatement-failed")]
    [InlineData("no-restatement")]
    [InlineData("later-addition-failed")]
    [InlineData("unknown-period-failed")]
    [InlineData("same-day-addition-failed")]
    public async Task UnsupersededPlaceholder_LeavesTheOriginalAndIntermediateUnresolved(
        string shape
    )
    {
        await SeedPendingOriginalAndPlaceholder();
        var edgar = TailEdgar(
            includeRestatement: shape != "no-restatement",
            unreadable: shape switch
            {
                "restatement-failed" => Restatement,
                "same-day-addition-failed" => SameDayAddition,
                "later-addition-failed" or "unknown-period-failed" => LaterAddition,
                _ => null,
            },
            unknownLaterPeriod: shape == "unknown-period-failed"
        );
        await Recover(edgar);

        using var verify = FreshContext();
        var rows = await verify
            .Set<HoldingsImportFailure>()
            .ToDictionaryAsync(row => row.AccessionNumber);
        if (shape == "unknown-period-failed")
        {
            rows[LaterAddition].ReportDate.Should().BeNull();
            rows[LaterAddition].Reason.Should().Be(HoldingsImportFailureReason.UnreadableSource);
        }
        if (shape is "unknown-period-failed" or "same-day-addition-failed")
            (
                await verify
                    .Set<ProcessedFiling>()
                    .AnyAsync(row => row.AccessionNumber == Restatement)
            )
                .Should()
                .BeTrue();
        rows[Original].ResolvedAt.Should().BeNull();
        rows[Original].Reason.Should().Be(HoldingsImportFailureReason.PendingRecovery);
        rows[Placeholder].ResolvedAt.Should().BeNull();
        rows[Placeholder].Reason.Should().Be(HoldingsImportFailureReason.Incomplete);
        (await verify.Set<ProcessedFiling>().AnyAsync(row => row.AccessionNumber == Placeholder))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task EarlierOriginalOutsideTheWalk_WithMisdatedHoldings_BlocksSettlement()
    {
        await SeedPendingOriginalAndPlaceholder();
        const string earlier = "0004000000-26-000000";
        using (var db = FreshContext())
        {
            var submission = new Form13FSubmission
            {
                AccessionNumber = earlier,
                FilerCik = Cik,
                ReportDate = Report,
                FilingDate = OriginalFiled.AddDays(-1),
            };
            db.Add(submission);
            db.Add(
                new InstitutionalHolding
                {
                    AccessionNumber = earlier,
                    InstitutionalHolder = new InstitutionalHolder
                    {
                        Cik = Cik,
                        Name = "UNTRACKED FUND",
                    },
                    Issuer = EquityIssuerSeed.Create(
                        Id: Guid.NewGuid(),
                        Ticker: "OLD",
                        Name: "Earlier",
                        Cusip: "123456789"
                    ),
                    FilingDate = submission.FilingDate,
                    ReportDate = new DateOnly(2024, 6, 30),
                    FilingType = FilingType.Form13F,
                    Shares = 10,
                    Value = 100,
                }
            );
            await db.SaveChangesAsync();
        }

        await Recover(TailEdgar());

        using var verify = FreshContext();
        (await verify.Set<InstitutionalHolding>().Select(h => h.AccessionNumber).ToListAsync())
            .Should()
            .BeEquivalentTo([earlier, LaterAddition]);
        var rows = await verify
            .Set<HoldingsImportFailure>()
            .ToDictionaryAsync(row => row.AccessionNumber);
        rows[Original].ResolvedAt.Should().BeNull();
        rows[Placeholder].ResolvedAt.Should().BeNull();
        rows[Placeholder].Reason.Should().Be(HoldingsImportFailureReason.Incomplete);
    }

    [Fact]
    public async Task NewFailureAfterProvisionalAttempt_RemainsPendingAfterRestatement()
    {
        await SeedPendingOriginalAndPlaceholder();
        var edgar = TailEdgar();
        var source = await edgar.GetDocumentContent(Restatement, Cik, CancellationToken.None);
        edgar
            .GetDocumentContent(Restatement, Cik, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                using var concurrent = FreshContext();
                await new HoldingsImportFailureRepository(concurrent).Record(
                    Placeholder,
                    Cik,
                    PlaceholderFiled,
                    Report,
                    HoldingsImportFailureReason.ImportFailed,
                    CancellationToken.None
                );
                return source;
            });

        await Recover(edgar);

        using var verify = FreshContext();
        var rows = await verify
            .Set<HoldingsImportFailure>()
            .ToDictionaryAsync(row => row.AccessionNumber);
        rows[Original].ResolvedAt.Should().NotBeNull();
        rows[Placeholder].Attempts.Should().Be(3);
        rows[Placeholder].ResolvedAt.Should().BeNull();
        rows[Placeholder].Reason.Should().Be(HoldingsImportFailureReason.ImportFailed);
    }

    private async Task SeedPendingOriginalAndPlaceholder()
    {
        using var db = FreshContext();
        db.Add(
            EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "AAPL",
                Name: "Apple",
                Cusip: "037833100"
            )
        );
        db.Add(
            EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "MSFT",
                Name: "Microsoft",
                Cusip: "594918104"
            )
        );
        await db.SaveChangesAsync();
        var failures = new HoldingsImportFailureRepository(db);
        await failures.Record(
            Original,
            Cik,
            OriginalFiled,
            Report,
            HoldingsImportFailureReason.PendingRecovery,
            CancellationToken.None
        );
        await failures.Record(
            Placeholder,
            Cik,
            PlaceholderFiled,
            Report,
            HoldingsImportFailureReason.Incomplete,
            CancellationToken.None
        );
    }

    private async Task Recover(ISecEdgarClient edgar)
    {
        using var db = FreshContext();
        var scopes = CreateScopeFactory();
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new Dictionary<(Guid, string, DateOnly), decimal>()));
        var importer = new HoldingsImportService(
            scopes,
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        );
        var ingestion = new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            importer,
            scopes,
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
        var recovery = new HoldingsImportRecoveryService(
            new HoldingsImportFailureRepository(db),
            new InstitutionalHoldingRepository(db),
            new RealtimeSweepStateRepository(db),
            edgar,
            ingestion,
            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
        );
        await recovery.Recover(new DateOnly(2020, 1, 1), CancellationToken.None);
    }

    private ISecEdgarClient TailEdgar(
        bool includeRestatement = true,
        string unreadable = null,
        bool unknownLaterPeriod = false
    )
    {
        var filings = new List<(
            string Accession,
            string Form,
            DateOnly Filed,
            string Cover,
            string Table
        )>
        {
            (
                Original,
                "13F-HR",
                OriginalFiled,
                Cover("13F-HR", null, 1, 100, confidential: false),
                Table("037833100", 100, 10)
            ),
            (
                Placeholder,
                "13F-HR/A",
                PlaceholderFiled,
                Cover("13F-HR/A", "RESTATEMENT", 0, 0, confidential: true),
                PlaceholderTable()
            ),
            (
                SameDayAddition,
                "13F-HR/A",
                PlaceholderFiled,
                Cover("13F-HR/A", "NEW HOLDINGS", 1, 1, confidential: false),
                Table("999999999", 1, 1000)
            ),
        };
        if (includeRestatement)
            filings.Add(
                (
                    Restatement,
                    "13F-HR/A",
                    RestatementFiled,
                    Cover("13F-HR/A", "RESTATEMENT", 1, 0, confidential: false),
                    ZeroTable()
                )
            );
        filings.Add(
            (
                LaterAddition,
                "13F-HR/A",
                LaterFiled,
                Cover("13F-HR/A", "NEW HOLDINGS", 1, 250, confidential: false),
                Table("594918104", 250, 25)
            )
        );

        var edgar = Substitute.For<ISecEdgarClient>();
        foreach (var filing in filings)
        {
            if (filing.Accession == unreadable)
            {
                edgar
                    .GetDocumentContent(filing.Accession, Cik, Arg.Any<CancellationToken>())
                    .Returns((string)null);
                continue;
            }
            var submission = Submission(filing.Form, filing.Cover, filing.Table);
            edgar
                .GetDocumentContent(filing.Accession, Cik, Arg.Any<CancellationToken>())
                .Returns(submission);
            edgar
                .GetDocumentFileBytes(
                    Cik,
                    filing.Accession,
                    "primary_doc.xml",
                    Arg.Any<CancellationToken>()
                )
                .Returns(System.Text.Encoding.UTF8.GetBytes(filing.Cover));
            edgar
                .GetDocumentFileBytes(
                    Cik,
                    filing.Accession,
                    "infotable.xml",
                    Arg.Any<CancellationToken>()
                )
                .Returns(System.Text.Encoding.UTF8.GetBytes(filing.Table));
            edgar
                .GetFilingArtifactNames(Cik, filing.Accession, Arg.Any<CancellationToken>())
                .Returns(["primary_doc.xml", "infotable.xml"]);
        }
        edgar
            .GetCompanyFilings(Cik, null, OriginalFiled, Arg.Any<DateOnly?>())
            .Returns(
                filings
                    .Select(filing => new FilingData
                    {
                        AccessionNumber = filing.Accession,
                        Form = filing.Form,
                        FilingDate = filing.Filed,
                        ReportDate =
                            unknownLaterPeriod && filing.Accession == LaterAddition
                                ? default
                                : Report,
                    })
                    .ToList()
            );
        return edgar;
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var ctx = _fixture.CreateDbContext();
        _contexts.Add(ctx);
        return ctx;
    }

    private IServiceScopeFactory CreateScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = FreshContext();
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                sp.GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(ctx));
                sp.GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(ctx));
                sp.GetService(typeof(ProcessedFilingRepository))
                    .Returns(new ProcessedFilingRepository(ctx));
                sp.GetService(typeof(HoldingsImportFailureRepository))
                    .Returns(new HoldingsImportFailureRepository(ctx));
                sp.GetService(typeof(Form13FConfidentialFilingRepository))
                    .Returns(new Form13FConfidentialFilingRepository(ctx));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        return scopeFactory;
    }

    private static string Cover(
        string formType,
        string amendmentType,
        int entries,
        long value,
        bool confidential
    )
    {
        var amendment =
            amendmentType == null
                ? "<isAmendment>false</isAmendment>"
                : $"<isAmendment>true</isAmendment><amendmentInfo><amendmentType>{amendmentType}</amendmentType></amendmentInfo>";
        var omitted = confidential ? "<isConfidentialOmitted>true</isConfidentialOmitted>" : "";
        return $"""
            <edgarSubmission xmlns="http://www.sec.gov/edgar/thirteenffiler">
              <headerData>
                <submissionType>{formType}</submissionType>
                <filerInfo>
                  <filer><credentials><cik>0001067984</cik></credentials></filer>
                  <periodOfReport>09-30-2024</periodOfReport>
                </filerInfo>
              </headerData>
              <formData>
                <coverPage>
                  <reportCalendarOrQuarter>09-30-2024</reportCalendarOrQuarter>
                  {amendment}
                  <filingManager><name>UNTRACKED FUND</name></filingManager>
                  <reportType>13F HOLDINGS REPORT</reportType>
                  <form13FFileNumber>028-2</form13FFileNumber>
                </coverPage>
                <summaryPage>
                  {omitted}
                  <otherIncludedManagersCount>0</otherIncludedManagersCount>
                  <tableEntryTotal>{entries}</tableEntryTotal>
                  <tableValueTotal>{value}</tableValueTotal>
                </summaryPage>
              </formData>
            </edgarSubmission>
            """;
    }

    private static string Table(string cusip, long value, long shares) =>
        $"""
            <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
              <infoTable>
                <nameOfIssuer>SOME ISSUER</nameOfIssuer><titleOfClass>COM</titleOfClass>
                <cusip>{cusip}</cusip><value>{value}</value>
                <shrsOrPrnAmt><sshPrnamt>{shares}</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <investmentDiscretion>SOLE</investmentDiscretion>
                <votingAuthority><Sole>{shares}</Sole><Shared>0</Shared><None>0</None></votingAuthority>
              </infoTable>
            </informationTable>
            """;

    private static string PlaceholderTable() =>
        """
            <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
              <infoTable>
                <nameOfIssuer>N/A</nameOfIssuer><titleOfClass>N/A</titleOfClass>
                <cusip>000000000</cusip><value>0</value>
                <shrsOrPrnAmt><sshPrnamt>0</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <putCall>Put</putCall>
                <otherManager>1</otherManager>
                <investmentDiscretion>OTR</investmentDiscretion>
                <votingAuthority><Sole>0</Sole><Shared>0</Shared><None>0</None></votingAuthority>
              </infoTable>
            </informationTable>
            """;

    private static string ZeroTable() =>
        """
            <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
              <infoTable>
                <nameOfIssuer>N/A</nameOfIssuer><titleOfClass>N/A</titleOfClass>
                <cusip>000000000</cusip><value>0</value>
                <shrsOrPrnAmt><sshPrnamt>0</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <investmentDiscretion>SOLE</investmentDiscretion>
                <votingAuthority><Sole>0</Sole><Shared>0</Shared><None>0</None></votingAuthority>
              </infoTable>
            </informationTable>
            """;

    private static string Submission(string formType, string cover, string table) =>
        $"""
            <SEC-DOCUMENT>
            <DOCUMENT>
            <TYPE>{formType}
            <FILENAME>primary_doc.xml
            <TEXT><XML>{cover}</XML></TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>INFORMATION TABLE
            <FILENAME>infotable.xml
            <TEXT><XML>{table}</XML></TEXT>
            </DOCUMENT>
            </SEC-DOCUMENT>
            """;
}
