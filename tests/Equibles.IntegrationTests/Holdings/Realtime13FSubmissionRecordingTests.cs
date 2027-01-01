using System.Globalization;
using System.Text;
using Equibles.CommonStocks.Data.Models;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class Realtime13FSubmissionRecordingTests : IAsyncLifetime
{
    private const string Cusip = "037833100";

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly CultureInfo _previousCulture;

    public Realtime13FSubmissionRecordingTests(ParadeDbFixture fixture)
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
                sp.GetService(typeof(RealtimeSweepStateRepository))
                    .Returns(new RealtimeSweepStateRepository(ctx));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        return scopeFactory;
    }

    private Realtime13FIngestionService CreateIngestion(ISecEdgarClient edgar)
    {
        var scopes = CreateScopeFactory();
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var result = new Dictionary<(Guid, string, DateOnly), decimal>();
                foreach (
                    var (id, ticker, date) in call.ArgAt<IEnumerable<(Guid, string, DateOnly)>>(0)
                )
                    result[(id, ticker, date)] = 100m;
                return Task.FromResult(result);
            });
        var importer = new HoldingsImportService(
            scopes,
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        );
        return new Realtime13FIngestionService(
            edgar,
            new Filing13FXmlParser(),
            new Realtime13FArchiveBuilder(),
            importer,
            scopes,
            Substitute.For<ILogger<Realtime13FIngestionService>>()
        );
    }

    private async Task SeedTrackedStock()
    {
        using var seed = FreshContext();
        seed.Set<EquityIssuer>()
            .Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Id: Guid.NewGuid(),
                    Ticker: "AAPL",
                    Name: "Apple Inc",
                    Cik: "0000320193",
                    Cusip: Cusip
                )
            );
        await seed.SaveChangesAsync();
    }

    private static string CoverXml(
        string cik,
        string submissionType,
        string isAmendment,
        string amendmentType = null
    )
    {
        var amendmentTypeElement = string.IsNullOrEmpty(amendmentType)
            ? string.Empty
            : $"<amendmentType>{amendmentType}</amendmentType>";
        return $"""
            <?xml version="1.0"?>
            <edgarSubmission xmlns="http://www.sec.gov/edgar/thirteenffiler">
              <headerData>
                <submissionType>{submissionType}</submissionType>
                <filerInfo>
                  <filer><credentials><cik>{cik}</cik></credentials></filer>
                  <periodOfReport>06-30-2026</periodOfReport>
                </filerInfo>
              </headerData>
              <formData>
                <coverPage>
                  <reportCalendarOrQuarter>06-30-2026</reportCalendarOrQuarter>
                  <isAmendment>{isAmendment}</isAmendment>
                  {amendmentTypeElement}
                  <filingManager><name>EXAMPLE FUND</name></filingManager>
                  <reportType>13F HOLDINGS REPORT</reportType>
                </coverPage>
                <summaryPage>
                  <otherIncludedManagersCount>0</otherIncludedManagersCount>
                  <tableEntryTotal>1</tableEntryTotal>
                  <tableValueTotal>100000</tableValueTotal>
                </summaryPage>
              </formData>
            </edgarSubmission>
            """;
    }

    private static string InfoTableXml() =>
        """
            <?xml version="1.0"?>
            <informationTable xmlns="http://www.sec.gov/edgar/document/thirteenf/informationtable">
              <infoTable>
                <nameOfIssuer>APPLE INC</nameOfIssuer><titleOfClass>COM</titleOfClass>
                <cusip>037833100</cusip><value>100000</value>
                <shrsOrPrnAmt><sshPrnamt>1000</sshPrnamt><sshPrnamtType>SH</sshPrnamtType></shrsOrPrnAmt>
                <investmentDiscretion>SOLE</investmentDiscretion>
                <votingAuthority><Sole>1000</Sole><Shared>0</Shared><None>0</None></votingAuthority>
              </infoTable>
            </informationTable>
            """;

    private static string CompleteSubmission(string formType, string coverXml, string tableXml) =>
        $"""
            <SEC-DOCUMENT>
            <DOCUMENT>
            <TYPE>{formType}
            <SEQUENCE>1
            <FILENAME>primary_doc.xml
            <TEXT>
            <XML>
            {coverXml}
            </XML>
            </TEXT>
            </DOCUMENT>
            <DOCUMENT>
            <TYPE>INFORMATION TABLE
            <SEQUENCE>2
            <FILENAME>infotable.xml
            <TEXT>
            <XML>
            {tableXml}
            </XML>
            </TEXT>
            </DOCUMENT>
            </SEC-DOCUMENT>
            """;

    private static void ServeFiling(
        ISecEdgarClient edgar,
        string cik,
        string accession,
        string formType,
        string isAmendment,
        string amendmentType,
        bool serveCompleteSubmission
    )
    {
        var cover = CoverXml(cik, formType, isAmendment, amendmentType);
        var table = InfoTableXml();
        if (serveCompleteSubmission)
        {
            edgar
                .GetDocumentContent(accession, cik, Arg.Any<CancellationToken>())
                .Returns(CompleteSubmission(formType, cover, table));
        }
        else
        {
            edgar
                .GetDocumentContent(accession, cik, Arg.Any<CancellationToken>())
                .Returns<Task<string>>(_ => throw new HttpRequestException("unavailable"));
        }
        edgar
            .GetFilingArtifactNames(cik, accession, Arg.Any<CancellationToken>())
            .Returns(["primary_doc.xml", "infotable.xml"]);
        edgar
            .GetDocumentFileBytes(cik, accession, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                Encoding.UTF8.GetBytes(call.ArgAt<string>(2) == "primary_doc.xml" ? cover : table)
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IngestRecentFilings_Original13FWithCoverAmendmentChecked_RecordsOriginalSubmission(
        bool inconsistentEnvelopeServed
    )
    {
        await SeedTrackedStock();
        const string accession = "0001376474-26-000479";
        const string cik = "0002051980";
        var filed = new DateOnly(2026, 7, 13);

        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetDailyIndex(filed, Arg.Any<CancellationToken>())
            .Returns([
                new EdgarDailyIndexEntry
                {
                    AccessionNumber = accession,
                    Cik = cik,
                    FormType = "13F-HR",
                    DateFiled = filed,
                    StatedFilingDate = filed,
                },
            ]);
        ServeFiling(
            edgar,
            cik,
            accession,
            formType: "13F-HR",
            isAmendment: "Y",
            amendmentType: "NEW HOLDINGS",
            serveCompleteSubmission: inconsistentEnvelopeServed
        );

        var result = await CreateIngestion(edgar)
            .IngestRecentFilings(filed, 1, new DateOnly(2024, 1, 1), CancellationToken.None);

        result.FilingsImported.Should().Be(1);
        using var verify = FreshContext();
        var submission = await verify.Set<Form13FSubmission>().SingleAsync();
        submission.AccessionNumber.Should().Be(accession);
        submission.FilerCik.Should().Be("2051980");
        submission.ReportDate.Should().Be(new DateOnly(2026, 6, 30));
        submission.FilingDate.Should().Be(filed);
        submission.IsAmendment.Should().BeFalse();
        submission.AmendmentType.Should().Be(Form13FAmendmentType.NewHoldings);
        submission.DataSetFileName.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IngestRecentFilings_ReDisseminatedFilingAndReplay_StoresStatedDateWithoutClobberingConfirmedRecord(
        bool completeSubmissionServed
    )
    {
        await SeedTrackedStock();
        const string accession = "0001582681-26-000008";
        const string cik = "0001582681";
        var statedDate = new DateOnly(2026, 8, 3);
        var sweepDate = new DateOnly(2026, 8, 25);

        var edgar = Substitute.For<ISecEdgarClient>();
        var reListed = new EdgarDailyIndexEntry
        {
            AccessionNumber = accession,
            Cik = cik,
            FormType = "13F-HR",
            DateFiled = sweepDate,
            StatedFilingDate = statedDate,
        };
        edgar.GetDailyIndex(sweepDate, Arg.Any<CancellationToken>()).Returns([reListed]);
        ServeFiling(
            edgar,
            cik,
            accession,
            formType: "13F-HR",
            isAmendment: "false",
            amendmentType: null,
            serveCompleteSubmission: completeSubmissionServed
        );
        var ingestion = CreateIngestion(edgar);

        var result = await ingestion.IngestRecentFilings(
            sweepDate,
            1,
            new DateOnly(2024, 1, 1),
            CancellationToken.None
        );

        result.FilingsImported.Should().Be(1);
        Guid storedId;
        using (var verify = FreshContext())
        {
            var submission = await verify.Set<Form13FSubmission>().SingleAsync();
            storedId = submission.Id;
            submission.FilingDate.Should().Be(statedDate);
            submission.IsAmendment.Should().BeFalse();
            submission.DataSetFileName.Should().BeNull();
            (await verify.Set<InstitutionalHolding>().SingleAsync())
                .FilingDate.Should()
                .Be(sweepDate);

            // Simulate a stale unconfirmed row written before StatedFilingDate/FormType preservation.
            submission.FilingDate = sweepDate;
            submission.IsAmendment = true;
            await verify.SaveChangesAsync();
        }

        // Realtime replay corrects the unconfirmed row in place.
        (
            await ingestion.IngestSpecificFilings(
                [reListed],
                new DateOnly(2024, 1, 1),
                CancellationToken.None
            )
        )
            .Should()
            .Be(1);
        using (var verify = FreshContext())
        {
            var submission = await verify.Set<Form13FSubmission>().SingleAsync();
            submission.Id.Should().Be(storedId);
            submission.FilingDate.Should().Be(statedDate);
            submission.IsAmendment.Should().BeFalse();
            submission.DataSetFileName.Should().BeNull();

            // Quarterly data-set confirmation locks the record against later realtime replays.
            submission.DataSetFileName = "01jun2026-31aug2026_form13f.zip";
            await verify.SaveChangesAsync();
        }

        await ingestion.IngestSpecificFilings(
            [
                new EdgarDailyIndexEntry
                {
                    AccessionNumber = accession,
                    Cik = cik,
                    FormType = "13F-HR",
                    DateFiled = sweepDate,
                    StatedFilingDate = new DateOnly(2026, 8, 19),
                },
            ],
            new DateOnly(2024, 1, 1),
            CancellationToken.None
        );

        using (var verify = FreshContext())
        {
            var confirmed = await verify.Set<Form13FSubmission>().SingleAsync();
            confirmed.Id.Should().Be(storedId);
            confirmed.FilingDate.Should().Be(statedDate);
            confirmed.DataSetFileName.Should().Be("01jun2026-31aug2026_form13f.zip");
        }
    }

    [Fact]
    public async Task DuplicateAccessionFixture_UpdatesUnconfirmedSubmissionAndLeavesConfirmedUntouched()
    {
        await SeedTrackedStock();
        const string reListedAccession = "0001582681-26-000008";
        const string replayedAccession = "0001582681-26-000009";
        const string confirmedAccession = "0001582681-26-000010";
        const string cik = "0001582681";
        var statedDate = new DateOnly(2026, 8, 3);
        var amendmentDate = new DateOnly(2026, 8, 17);
        var restatementDate = new DateOnly(2026, 8, 24);
        var sweepDate = new DateOnly(2026, 8, 25);

        using (var seed = FreshContext())
        {
            seed.Set<Form13FSubmission>()
                .Add(
                    new Form13FSubmission
                    {
                        AccessionNumber = confirmedAccession,
                        FilerCik = "1582681",
                        ReportDate = new DateOnly(2026, 6, 30),
                        FilingDate = restatementDate,
                        IsAmendment = true,
                        AmendmentType = Form13FAmendmentType.Restatement,
                        DataSetFileName = "01jun2026-31aug2026_form13f.zip",
                    }
                );
            await seed.SaveChangesAsync();
        }

        var edgar = Substitute.For<ISecEdgarClient>();
        // Explicit duplicate-accession daily index fixture: the second row omits StatedFilingDate.
        edgar
            .GetDailyIndex(sweepDate, Arg.Any<CancellationToken>())
            .Returns([
                new EdgarDailyIndexEntry
                {
                    AccessionNumber = reListedAccession,
                    Cik = cik,
                    FormType = "13F-HR",
                    DateFiled = sweepDate,
                    StatedFilingDate = statedDate,
                },
                new EdgarDailyIndexEntry
                {
                    AccessionNumber = reListedAccession,
                    Cik = cik,
                    FormType = "13F-HR",
                    DateFiled = sweepDate,
                    StatedFilingDate = null,
                },
            ]);
        ServeFiling(
            edgar,
            cik,
            reListedAccession,
            formType: "13F-HR",
            isAmendment: "false",
            amendmentType: null,
            serveCompleteSubmission: true
        );
        ServeFiling(
            edgar,
            cik,
            replayedAccession,
            formType: "13F-HR/A",
            isAmendment: "true",
            amendmentType: "NEW HOLDINGS",
            serveCompleteSubmission: true
        );
        ServeFiling(
            edgar,
            cik,
            confirmedAccession,
            formType: "13F-HR/A",
            isAmendment: "true",
            amendmentType: "RESTATEMENT",
            serveCompleteSubmission: true
        );
        var ingestion = CreateIngestion(edgar);

        (
            await ingestion.IngestRecentFilings(
                sweepDate,
                1,
                new DateOnly(2024, 1, 1),
                CancellationToken.None
            )
        )
            .FilingsImported.Should()
            .Be(1);

        // Explicit duplicate-accession replay fixture: first pass lacks StatedFilingDate, second supplies it,
        // while confirmedAccession already has a quarterly-confirmed row that must not be clobbered.
        (
            await ingestion.IngestSpecificFilings(
                [
                    new EdgarDailyIndexEntry
                    {
                        AccessionNumber = replayedAccession,
                        Cik = cik,
                        FormType = "13F-HR/A",
                        DateFiled = sweepDate,
                        StatedFilingDate = null,
                    },
                    new EdgarDailyIndexEntry
                    {
                        AccessionNumber = replayedAccession,
                        Cik = cik,
                        FormType = "13F-HR/A",
                        DateFiled = sweepDate,
                        StatedFilingDate = amendmentDate,
                    },
                    new EdgarDailyIndexEntry
                    {
                        AccessionNumber = confirmedAccession,
                        Cik = cik,
                        FormType = "13F-HR/A",
                        DateFiled = sweepDate,
                        StatedFilingDate = sweepDate,
                    },
                ],
                new DateOnly(2024, 1, 1),
                CancellationToken.None
            )
        )
            .Should()
            .Be(3);

        // Direct writer batch with duplicate accessions (both unconfirmed and confirmed+unconfirmed).
        using (var batchWrite = FreshContext())
        {
            await Form13FSubmissionWriter.Record(
                batchWrite,
                [
                    new Form13FSubmission
                    {
                        AccessionNumber = reListedAccession,
                        FilerCik = "1582681",
                        ReportDate = new DateOnly(2026, 6, 30),
                        FilingDate = sweepDate,
                        IsAmendment = false,
                    },
                    new Form13FSubmission
                    {
                        AccessionNumber = reListedAccession,
                        FilerCik = "1582681",
                        ReportDate = new DateOnly(2026, 6, 30),
                        FilingDate = statedDate,
                        IsAmendment = false,
                    },
                ],
                CancellationToken.None
            );
        }

        using var verify = FreshContext();
        var rows = await verify
            .Set<Form13FSubmission>()
            .OrderBy(row => row.AccessionNumber)
            .ToListAsync();
        rows.Select(row =>
                (row.AccessionNumber, row.FilingDate, row.IsAmendment, row.DataSetFileName)
            )
            .Should()
            .Equal(
                (reListedAccession, statedDate, false, null),
                (replayedAccession, amendmentDate, true, null),
                (confirmedAccession, restatementDate, true, "01jun2026-31aug2026_form13f.zip")
            );
    }
}
