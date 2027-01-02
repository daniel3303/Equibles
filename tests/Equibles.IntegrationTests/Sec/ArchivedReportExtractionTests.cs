using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Runs the facts worker over archived reports of a filer that closed its books in June while its record says December,
/// as a record kept after a merger does.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class ArchivedReportExtractionTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Cik = "0000001801";
    private static readonly DateOnly YearStart = new(2011, 7, 1);
    private static readonly DateOnly YearEnd = new(2012, 6, 30);
    private static readonly DateOnly QuarterStart = new(2012, 1, 1);
    private static readonly DateOnly QuarterEnd = new(2012, 3, 31);

    private static readonly ReportedFact YearRevenue = new(
        "us-gaap:Revenues",
        YearStart,
        YearEnd,
        400
    );

    private static readonly ReportedFact QuarterRevenue = new(
        "us-gaap:Revenues",
        QuarterStart,
        QuarterEnd,
        100
    );

    private int _filings;

    // An instant when it starts and ends on one day. Cik is the one its context names, the issuer's own when null.
    private sealed record ReportedFact(string Name, DateOnly Start, DateOnly End, decimal Value)
    {
        public string Cik { get; init; }
        public string Axis { get; init; }
    }

    [Fact]
    public async Task DoWork_WithoutAnAllowance_LeavesArchivedReportsUnread()
    {
        var annual = await SeedArchived(
            await SeedIssuer(),
            DocumentType.TenK,
            YearEnd,
            YearRevenue
        );

        await Sweep(allowance: 0);

        (await Stored(annual)).XbrlFactsVersion.Should().Be(0);
        (await Facts()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_Allowance_ReadsThatManyAnnualsFirstOnTheirOwnFiscalYear()
    {
        var issuer = await SeedIssuer();
        var quarter = await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd, QuarterRevenue);
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);

        await Sweep(allowance: 1);

        (await Stored(annual))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
        (await Stored(quarter)).XbrlFactsVersion.Should().Be(0);
        (await Facts())
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(new { FiscalYear = 2012, FiscalPeriod = SecFiscalPeriod.FullYear });

        await Sweep(allowance: 1);

        // The recorded December year end would call this quarter the first of 2012.
        (await Facts())
            .Single(fact => fact.DocumentId == quarter.Id)
            .Should()
            .BeEquivalentTo(new { FiscalYear = 2012, FiscalPeriod = SecFiscalPeriod.Q3 });
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_PeriodWithoutEvidence_WaitsUntilTheIssuerHoldsMore()
    {
        var issuer = await SeedIssuer();
        var quarter = await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd, QuarterRevenue);

        await Sweep(allowance: 5);

        (await Facts()).Should().BeEmpty();
        var parked = await Stored(quarter);
        parked.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        parked.XbrlFactsAttempts.Should().Be(0);
        (await Due()).Should().BeEmpty();
        (await DbContext.Set<Error>().CountAsync()).Should().Be(0);

        // The annual report also compares a year no held report covers, which stays out.
        var annual = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd,
            YearRevenue,
            YearRevenue with
            {
                Start = YearStart.AddYears(-1),
                End = YearEnd.AddYears(-1),
            }
        );
        await Sweep(allowance: 5);

        var facts = await Facts();
        facts
            .Single(fact => fact.DocumentId == annual.Id)
            .Should()
            .BeEquivalentTo(new { PeriodEnd = YearEnd, FiscalPeriod = SecFiscalPeriod.FullYear });
        facts
            .Single(fact => fact.DocumentId == quarter.Id)
            .Should()
            .BeEquivalentTo(new { FiscalYear = 2012, FiscalPeriod = SecFiscalPeriod.Q3 });
        (await Stored(quarter))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_RecoveredFixedYearEnd_DoesNotPlaceAnArchivedBalance()
    {
        var issuer = await SeedIssuer();
        issuer.FiscalYearEndMonthChangedAt = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        issuer.FiscalYearEndFromReports.Should().BeTrue();
        // An interim report can compare its balance with the last year end without declaring a calendar.
        var balanceEnd = new DateOnly(2011, 12, 31);
        var quarter = await SeedArchived(
            issuer,
            DocumentType.TenQ,
            QuarterEnd,
            new ReportedFact("us-gaap:Assets", balanceEnd, balanceEnd, 1_000)
        );

        await Sweep(allowance: 5);

        (await Facts()).Should().BeEmpty();
        (await Stored(quarter))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
    }

    [Fact]
    public async Task DoWork_YearLongSpanOffTheFiscalYearEnd_IsNeverStoredAsAFiscalYear()
    {
        var quarter = await SeedArchived(
            await SeedIssuer(),
            DocumentType.TenQ,
            QuarterEnd,
            statedYearEnd: "--06-30",
            facts:
            [
                QuarterRevenue,
                new("co:TrailingRevenue", QuarterEnd.AddYears(-1).AddDays(1), QuarterEnd, 380),
            ]
        );

        await Sweep(allowance: 5);

        (await Facts())
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new
                {
                    PeriodStart = QuarterStart,
                    FiscalYear = 2012,
                    FiscalPeriod = SecFiscalPeriod.Q3,
                }
            );
        (await Stored(quarter))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
    }

    [Theory]
    [InlineData(false, 399)]
    [InlineData(true, 400)]
    public async Task DoWork_RowAnotherSourceStored_KeepsItsValueLabelAndPrecision(
        bool recoveredYearEnd,
        int companyFactsRevenue
    )
    {
        var issuer = await SeedIssuer();
        if (recoveredYearEnd)
            issuer.FiscalYearEndMonthChangedAt = new DateTime(
                2026,
                12,
                30,
                0,
                0,
                0,
                DateTimeKind.Utc
            );
        issuer.FiscalYearEndFromReports.Should().Be(recoveredYearEnd);
        var annual = await SeedArchived(
            issuer,
            DocumentType.TwentyF,
            YearEnd,
            YearRevenue,
            YearRevenue with
            {
                Name = "us-gaap:NetIncomeLoss",
                Value = 40,
            }
        );
        // Company Facts links no row to an archived document.
        var companyFact = CompanyFact(
            issuer,
            annual,
            "Revenues",
            YearStart,
            YearEnd,
            companyFactsRevenue
        );
        companyFact.DocumentId = null;
        DbContext.Add(companyFact);
        await DbContext.SaveChangesAsync();

        await Sweep(allowance: 5);
        // Even a matching value under this accession cannot take precision from the archive.
        (await Facts())
            .Single(fact => fact.Id == companyFact.Id)
            .Decimals.Should()
            .BeNull();

        // A second read repairs what the first one wrote, and still nothing else.
        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.DocumentId == annual.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(fact => fact.FiscalYear, 1999));
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == annual.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(document => document.XbrlFactsVersion, 0));
        await Sweep(allowance: 5);

        var facts = await Facts();
        facts.Should().HaveCount(2);
        facts
            .Single(fact => fact.DocumentId == null)
            .Should()
            .BeEquivalentTo(
                new
                {
                    Value = (decimal)companyFactsRevenue,
                    FiscalYear = 2011,
                    FiscalPeriod = SecFiscalPeriod.Q4,
                    Decimals = (int?)null,
                    Source = FinancialFactSource.CompanyFacts,
                }
            );
        facts
            .Single(fact => fact.DocumentId == annual.Id)
            .Should()
            .BeEquivalentTo(
                new
                {
                    Value = 40m,
                    FiscalYear = 2012,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                }
            );
    }

    [Fact]
    public async Task DoWork_ReportThatFails_KeepsItsOtherTriesAndHoldsNothingBack()
    {
        var issuer = await SeedIssuer();
        var broken = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd.AddYears(1),
            YearRevenue
        );
        // No reader takes this representation for an SEC report.
        broken.XbrlType = XbrlType.JsonXbrl;
        await DbContext.SaveChangesAsync();
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);

        await Sweep(allowance: 5);

        (await Stored(broken)).XbrlFactsAttempts.Should().Be(1);
        (await DbContext.Set<Error>().CountAsync()).Should().Be(1);
        (await Facts()).Should().ContainSingle().Which.DocumentId.Should().Be(annual.Id);
        (await Due()).Should().Equal(broken.Id);
    }

    [Fact]
    public async Task DoWork_ReportsThatAlwaysFail_RunOutOfTriesAndGiveWayToTheOthers()
    {
        var issuer = await SeedIssuer();
        var first = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        var second = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd.AddYears(1),
            YearRevenue
        );
        first.XbrlType = XbrlType.JsonXbrl;
        second.XbrlType = XbrlType.JsonXbrl;
        await DbContext.SaveChangesAsync();
        var quarter = await SeedArchived(
            issuer,
            DocumentType.TenQ,
            QuarterEnd,
            statedYearEnd: "--06-30",
            facts: [QuarterRevenue]
        );

        // Both fail once, and the quarter comes before their second try.
        for (var cycle = 0; cycle < 3; cycle++)
            await Sweep(allowance: 1);
        (await Facts()).Should().ContainSingle().Which.DocumentId.Should().Be(quarter.Id);

        for (var cycle = 0; cycle < 12; cycle++)
            await Sweep(allowance: 1);

        (await DbContext.Set<Error>().CountAsync()).Should().Be(2 * Document.MaxXbrlFactsAttempts);
        (await Stored(first)).XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        (await Stored(second)).XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_NewAnnualEvidenceContradictsAPlace_RemovesWhatWasStored()
    {
        var issuer = await SeedIssuer();
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        var quarter = await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd, QuarterRevenue);
        await Sweep(allowance: 5);
        await Sweep(allowance: 5);
        (await Facts()).Should().Contain(fact => fact.DocumentId == quarter.Id);
        (await Due()).Should().BeEmpty();

        // Another annual report ends a year on the quarter's own last day.
        var other = await SeedArchived(
            issuer,
            DocumentType.TenK,
            QuarterEnd,
            YearRevenue with
            {
                Start = QuarterEnd.AddYears(-1).AddDays(1),
                End = QuarterEnd,
            }
        );
        await Sweep(allowance: 5);

        (await Facts())
            .Select(fact => fact.DocumentId)
            .Should()
            .BeEquivalentTo([(Guid?)annual.Id, other.Id]);
        await Sweep(allowance: 5);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_EnvelopeGoneOnNewEvidence_KeepsWhatAnEarlierReadProved()
    {
        var issuer = await SeedIssuer();
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        await Sweep(allowance: 1);
        var stored = (await Facts()).Should().ContainSingle().Subject;
        var bytes = annual.XbrlContent.FileContent.Bytes;
        annual.XbrlContent.FileContent.Bytes = [1, 2, 3];
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == annual.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(document => document.XbrlCalendarEvidenceFingerprint, "earlier")
            );

        await Sweep(allowance: 1);

        (await Facts()).Should().ContainSingle().Which.Id.Should().Be(stored.Id);
        (await Stored(annual)).XbrlFactsAttempts.Should().Be(1);

        annual.XbrlContent.FileContent.Bytes = bytes;
        await DbContext.SaveChangesAsync();
        await Sweep(allowance: 1);

        (await Facts()).Should().ContainSingle().Which.Id.Should().Be(stored.Id);
        (await Stored(annual)).XbrlFactsAttempts.Should().Be(0);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_FileThatDeclaredAYearEndGone_KeepsThePeriodItPlaced()
    {
        // The annual report compares a quarter only the quarterly report's own declaration places.
        var comparative = QuarterRevenue with
        {
            Start = QuarterStart.AddYears(-1),
            End = QuarterEnd.AddYears(-1),
        };
        var issuer = await SeedIssuer();
        var quarter = await SeedArchived(
            issuer,
            DocumentType.TenQ,
            comparative.End,
            statedYearEnd: "--06-30",
            facts: [comparative]
        );
        var annual = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd,
            YearRevenue,
            comparative
        );
        await Sweep(allowance: 5);
        (await Facts()).Count(fact => fact.DocumentId == annual.Id).Should().Be(2);

        quarter.XbrlContent.FileContent.Bytes = [1, 2, 3];
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == annual.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(document => document.XbrlFactsVersion, 0));
        await Sweep(allowance: 1);

        (await Stored(annual))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
        (await Facts()).Count(fact => fact.DocumentId == annual.Id).Should().Be(2);
    }

    [Fact]
    public async Task ExtractArchived_LiveDocument_IsRefused()
    {
        var live = await SeedDocument(
            await SeedIssuer(),
            DocumentType.TenK,
            YearEnd,
            null,
            [YearRevenue]
        );

        var read = () => Service(DbContext).ExtractArchived(live, CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>();
        (await Facts()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "1301236", "1313536", "sotherly-10k-2025.htm.gz", 2025, 12, 31)]
    [InlineData(false, "811156", "201533", "cms-10q-2026-09-30.htm.gz", 2026, 9, 30)]
    public async Task ExtractArchived_SharedStandaloneReport_WritesOnlyItsFact(
        bool annual,
        string filerCik,
        string otherCik,
        string fixtureName,
        int year,
        int month,
        int day
    )
    {
        var form = annual ? DocumentType.TenK : DocumentType.TenQ;
        var end = new DateOnly(year, month, day);
        var captured = await System.IO.File.ReadAllBytesAsync(
            Path.Combine("TestAssets", "Sec", "CombinedCovers", fixtureName)
        );
        var assets = new InlineXbrlParser()
            .Parse(Encoding.UTF8.GetString(GzipCompressor.Decompress(captured)))
            .First(fact =>
                fact.Taxonomy == "us-gaap"
                && fact.Tag == "Assets"
                && fact.PeriodEnd == end
                && fact.ConsolidatedCik?.TrimStart('0') == filerCik
            );
        var filer = await SeedIssuer(filerCik.PadLeft(10, '0'));
        var other = await SeedIssuer(otherCik.PadLeft(10, '0'), active: true);
        var report = await SeedArchived(filer, form, end);
        var live = await SeedDocument(other, form, end, null, []);
        live.AccessionNumber = report.AccessionNumber;
        // Keep the recorded primary CIK, balance-sheet figure and year end in the standalone instance.
        var instance = FormattableString.Invariant(
            $"""
            <xbrl xmlns="http://www.xbrl.org/2003/instance" xmlns:us-gaap="http://fasb.org/us-gaap/2025"
                xmlns:dei="http://xbrl.sec.gov/dei/2025" xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
                xmlns:xbrldi="http://xbrl.org/2006/xbrldi" xmlns:co="http://www.example.com/2025">
              <context id="filer"><entity><identifier scheme="http://www.sec.gov/CIK">{filerCik}</identifier></entity>
                <period><instant>{end:yyyy-MM-dd}</instant></period></context>
              <context id="other"><entity><identifier scheme="http://www.sec.gov/CIK">{filerCik}</identifier>
                <segment><xbrldi:explicitMember dimension="dei:LegalEntityAxis">co:Other</xbrldi:explicitMember></segment>
                </entity><period><instant>{end:yyyy-MM-dd}</instant></period></context>
              <unit id="usd"><measure>iso4217:USD</measure></unit>
              <dei:EntityCentralIndexKey contextRef="filer">{filerCik}</dei:EntityCentralIndexKey>
              <dei:EntityCentralIndexKey contextRef="other">{otherCik}</dei:EntityCentralIndexKey>
              <dei:CurrentFiscalYearEndDate contextRef="filer">--12-31</dei:CurrentFiscalYearEndDate>
              <us-gaap:Assets contextRef="filer" unitRef="usd">{assets.Value}</us-gaap:Assets>
            </xbrl>
            """
        );
        report.XbrlType = XbrlType.StandaloneXbrl;
        report.XbrlUncompressedSize = Encoding.UTF8.GetByteCount(instance);
        report.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            Encoding.UTF8.GetBytes(instance)
        );
        filer.FilesAsCoRegistrant = true;
        var checkpoint = new FinancialFactsSyncStatus
        {
            EquityIssuerId = filer.Id,
            ImporterVersion = 7,
            LastFiledDateSeen = report.ReportingDate,
        };
        var liveFact = CompanyFact(other, live, "Assets", end, end, 100);
        var refusal = new FinancialFactRefusal
        {
            EquityIssuerId = filer.Id,
            FinancialConcept = liveFact.FinancialConcept,
            AccessionNumber = report.AccessionNumber,
            Form = form,
            FiledDate = report.ReportingDate,
            Source = FinancialFactSource.CompanyFacts,
            PeriodType = FactPeriodType.Instant,
            // A refusal of the current balance would legitimately keep that balance out.
            PeriodStart = end.AddYears(-1),
            PeriodEnd = end.AddYears(-1),
            Unit = "USD",
            Value = 50,
            Rule = nameof(BalanceSheetRule.TotalBelowOwnLine),
            Evidence = "{}",
            RefusedAt = DateTime.UtcNow,
        };
        DbContext.AddRange(checkpoint, liveFact, refusal);
        await DbContext.SaveChangesAsync();

        var stored = await Service(DbContext).ExtractArchived(report, CancellationToken.None);

        (await DbContext.Set<IssuerCoverStatement>().CountAsync()).Should().Be(0);
        (await DbContext.Set<IssuerCoverEvidence>().CountAsync()).Should().Be(0);
        await DbContext.Entry(filer).ReloadAsync();
        await DbContext.Entry(checkpoint).ReloadAsync();
        filer.FilesAsCoRegistrant.Should().BeTrue();
        checkpoint.ImporterVersion.Should().Be(7);
        stored.Should().Be(1);
        var facts = await Facts();
        facts.Single(fact => fact.DocumentId == report.Id).Value.Should().Be(assets.Value);
        facts
            .Single(fact => fact.DocumentId == live.Id)
            .Should()
            .BeEquivalentTo(
                new
                {
                    liveFact.Id,
                    liveFact.Value,
                    liveFact.Source,
                }
            );
        var ledger = await DbContext.Set<FinancialFactRefusal>().AsNoTracking().SingleAsync();
        ledger
            .Should()
            .BeEquivalentTo(
                new
                {
                    refusal.Id,
                    refusal.Value,
                    refusal.Source,
                }
            );
    }

    [Fact]
    public async Task Run_LiveDocumentUnread_StopsBeforeTheNextArchivedReport()
    {
        var issuer = await SeedIssuer();
        await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        var live = await SeedDocument(issuer, DocumentType.EightK, YearEnd, null, [YearRevenue]);

        (await Run()).Should().BeTrue();
        (await Facts()).Should().BeEmpty();

        live.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync();
        (await Run()).Should().BeFalse();
        (await Facts()).Should().ContainSingle();

        async Task<bool> Run()
        {
            await using var context = Fixture.CreateDbContext();
            await using var writes = Fixture.CreateDbContext();
            return await new ArchivedReportExtraction(
                Scopes(context, writes),
                NullLogger<XbrlFactsExtractionWorker>(),
                Reporter(writes),
                ErrorSource.FinancialFactsScraper
            ).Run(5, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DoWork_CompanyFactsCheckpointChanges_ReadsTheReportAgain()
    {
        var issuer = await SeedIssuer();
        var quarter = await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd, QuarterRevenue);
        var live = await SeedDocument(issuer, DocumentType.TenK, YearEnd, null, []);
        live.XbrlStatus = XbrlCaptureStatus.NotPresent;
        var checkpoint = new FinancialFactsSyncStatus
        {
            EquityIssuerId = issuer.Id,
            ImporterVersion = 1,
            LastFiledDateSeen = QuarterEnd,
            CalendarEvidenceFingerprint = new string('A', 64),
        };
        DbContext.Add(checkpoint);
        await DbContext.SaveChangesAsync();
        await Sweep(allowance: 5);
        (await Facts()).Should().BeEmpty();

        // A check that imported nothing new is no evidence.
        checkpoint.LastCheckedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();
        (await Due()).Should().BeEmpty();

        DbContext.Add(CompanyFact(issuer, live, "SalesRevenueNet", YearStart, YearEnd, 400));
        checkpoint.LastFiledDateSeen = live.ReportingDate;
        await DbContext.SaveChangesAsync();
        await Sweep(allowance: 5);

        (await Facts())
            .Single(fact => fact.DocumentId == quarter.Id)
            .Should()
            .BeEquivalentTo(new { FiscalYear = 2012, FiscalPeriod = SecFiscalPeriod.Q3 });
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == quarter.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(
                    document => document.XbrlFactsVersion,
                    XbrlFactExtractionService.RegistrantReplayVersion - 1
                )
            );
        (await Due()).Should().BeEmpty("a successful archive does not join the live replay");

        checkpoint.CalendarEvidenceFingerprint = new string('B', 64);
        await DbContext.SaveChangesAsync();
        (await Due()).Should().Equal(quarter.Id);
        await Sweep(allowance: 5);
        (await Stored(quarter))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_CombinedFiling_StoresOnlyFactsOfTheArchivedFiler()
    {
        const string parent = "0000009999";
        var annual = await SeedArchived(
            await SeedIssuer(),
            DocumentType.TenK,
            YearEnd,
            YearRevenue with
            {
                Cik = parent,
            },
            YearRevenue with
            {
                Name = "co:Subscribers",
                Cik = parent,
            },
            YearRevenue with
            {
                Cik = parent,
                Axis = "srt:ProductOrServiceAxis",
            },
            YearRevenue with
            {
                Axis = "dei:LegalEntityAxis",
            }
        );

        await Sweep(allowance: 5);

        // Neither the parent's year nor its figures count for the filer.
        (await Facts())
            .Should()
            .BeEmpty();

        // The same report once its contexts name the filer.
        annual.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            Encoding.UTF8.GetBytes(
                Envelope(
                    Cik,
                    null,
                    [YearRevenue, YearRevenue with { Axis = "srt:ProductOrServiceAxis" }]
                )
            )
        );
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(document => document.Id == annual.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(document => document.XbrlFactsVersion, 0));
        await Sweep(allowance: 5);

        (await Facts()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(XbrlType.InlineIxbrl)]
    [InlineData(XbrlType.StandaloneXbrl)]
    public async Task ExtractArchived_QualifiedAndDuplicateContexts_StoresOnlyTheProvenFigures(
        XbrlType type
    )
    {
        const string filerCik = "0001301236";
        const string revenueTag = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var end = new DateOnly(2025, 12, 31);
        var recorded = await System.IO.File.ReadAllBytesAsync(
            Path.Combine("TestAssets", "Sec", "CombinedCovers", "sotherly-10k-2025.htm.gz")
        );
        var annual = new InlineXbrlParser()
            .Parse(Encoding.UTF8.GetString(GzipCompressor.Decompress(recorded)))
            .Single(fact =>
                fact.Tag == revenueTag
                && fact.ConsolidatedCik?.TrimStart('0') == filerCik.TrimStart('0')
                && fact.PeriodStart == new DateOnly(2025, 1, 1)
                && fact.PeriodEnd == end
            );
        var revenue = new ReportedFact(
            "us-gaap:" + revenueTag,
            annual.PeriodStart,
            end,
            annual.Value
        );
        var dimensional = revenue with { Axis = "srt:ProductOrServiceAxis" };
        var report = await SeedArchived(
            await SeedIssuer(filerCik),
            DocumentType.TenK,
            end,
            revenue,
            dimensional,
            dimensional,
            dimensional,
            dimensional,
            dimensional
        );
        var envelope = XDocument.Parse(
            Encoding.UTF8.GetString(GzipCompressor.Decompress(report.XbrlContent.FileContent.Bytes))
        );
        XNamespace xbrli = "http://www.xbrl.org/2003/instance";
        XNamespace xbrldi = "http://xbrl.org/2006/xbrldi";
        var contexts = envelope.Descendants(xbrli + "context").ToArray();
        for (var index = 1; index < contexts.Length; index++)
            contexts[index].Descendants(xbrldi + "explicitMember").Single().Value =
                $"co:Member{index}";
        contexts[2]
            .Descendants(xbrli + "segment")
            .Single()
            .Add(
                new XElement(
                    xbrldi + "typedMember",
                    new XAttribute("dimension", "co:TerritoryAxis")
                )
            );
        contexts[3].Descendants(xbrldi + "explicitMember").Single().Attribute("dimension").Remove();
        var before = new XElement(contexts[4]);
        before.Element(xbrli + "period").Remove();
        contexts[4].AddBeforeSelf(before);
        var after = new XElement(contexts[5]);
        after.Element(xbrli + "period").Remove();
        contexts[5].AddAfterSelf(after);

        var captured =
            type == XbrlType.StandaloneXbrl ? AsStandalone(envelope) : envelope.ToString();
        var parsed =
            type == XbrlType.StandaloneXbrl
                ? new StandaloneXbrlParser().Parse(captured)
                : new InlineXbrlParser().Parse(captured);
        parsed.Should().HaveCount(6);
        parsed.Count(fact => fact.HasUnparsedContext).Should().Be(4);
        parsed.Count(fact => fact.FilerCik == null).Should().Be(2);

        report.XbrlType = type;
        report.XbrlUncompressedSize = Encoding.UTF8.GetByteCount(captured);
        report.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            Encoding.UTF8.GetBytes(captured)
        );
        await DbContext.SaveChangesAsync();

        (await Service(DbContext).ExtractArchived(report, CancellationToken.None)).Should().Be(2);

        var facts = await Facts();
        facts.Should().HaveCount(2).And.OnlyContain(fact => fact.Value == annual.Value);
        facts.Should().ContainSingle(fact => fact.DimensionsKey == "");
        var dimensionKey = facts.Single(fact => fact.DimensionsKey != "").DimensionsKey;
        (
            await DbContext
                .Set<FinancialDimensionSetMember>()
                .Where(member => member.DimensionSetKey == dimensionKey)
                .Select(member => member.Member)
                .ToListAsync()
        )
            .Should()
            .Equal("co:Member1");
    }

    private static string AsStandalone(XDocument envelope)
    {
        XNamespace xbrli = "http://www.xbrl.org/2003/instance";
        XNamespace ix = "http://www.xbrl.org/2013/inlineXBRL";
        var root = envelope.Root;
        var body = root.Element(root.Name.Namespace + "body");
        return new XElement(
            xbrli + "xbrl",
            root.Attributes()
                .Where(attribute =>
                    attribute.IsNamespaceDeclaration && attribute.Name.LocalName != "xmlns"
                ),
            body.Elements()
                .Select(element =>
                {
                    if (element.Name != ix + "nonFraction")
                        return element;
                    var name = ((string)element.Attribute("name")).Split(':');
                    return new XElement(
                        root.GetNamespaceOfPrefix(name[0]) + name[1],
                        element.Attributes().Where(attribute => attribute.Name != "name"),
                        element.Value
                    );
                })
        ).ToString();
    }

    [Fact]
    public async Task DoWork_ImpossibleBalance_IsLeftOutWithoutTouchingTheLiveOnes()
    {
        var issuer = await SeedIssuer();
        // Each filing vouches for the other's totals and states one line above everything the company owns.
        (string Tag, decimal Value)[] totals =
        [
            ("Assets", 25_940_000m),
            ("Liabilities", 6_137_000m),
            ("StockholdersEquity", 19_803_000m),
        ];
        (string Tag, decimal Value)[] archivedSheet = [.. totals, ("LongTermDebt", 3_684_000_000m)];
        (string Tag, decimal Value)[] liveSheet = [.. totals, ("InventoryNet", 2_500_000_000m)];
        // Not an amendment: a report and its own amendment count as one witness.
        var live = await SeedDocument(issuer, DocumentType.TenK, YearEnd, null, []);
        live.XbrlStatus = XbrlCaptureStatus.NotPresent;
        DbContext.AddRange(
            liveSheet.Select(line =>
                CompanyFact(issuer, live, line.Tag, YearEnd, YearEnd, line.Value)
            )
        );
        DbContext.Add(
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = issuer.Id,
                ImporterVersion = 7,
                LastFiledDateSeen = live.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        var annual = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd,
            [
                YearRevenue,
                .. archivedSheet.Select(line => new ReportedFact(
                    "us-gaap:" + line.Tag,
                    YearEnd,
                    YearEnd,
                    line.Value
                )),
            ]
        );

        await Sweep(allowance: 5);
        // The live judgement of due issuers runs in every cycle and must not find this one.
        await Sweep(allowance: 5);

        var facts = await Facts();
        facts
            .Where(fact => fact.DocumentId == annual.Id)
            .Select(fact => fact.Value)
            .Should()
            .BeEquivalentTo([400m, 25_940_000m, 6_137_000m, 19_803_000m]);
        facts
            .Where(fact => fact.DocumentId == live.Id)
            .Select(fact => fact.Value)
            .Should()
            .BeEquivalentTo(liveSheet.Select(line => line.Value));
        (await DbContext.Set<FinancialFactRefusal>().CountAsync()).Should().Be(0);
        (await DbContext.Set<BalanceSheetJudgementState>().CountAsync()).Should().Be(0);
        (await DbContext.Set<FinancialFactsSyncStatus>().AsNoTracking().SingleAsync())
            .ImporterVersion.Should()
            .Be(7);
    }

    [Fact]
    public async Task DoWork_CorruptFileOfAnotherReport_WithholdsOnlyItsOwnEvidence()
    {
        var issuer = await SeedIssuer();
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        var corrupt = await SeedArchived(
            issuer,
            DocumentType.TenQ,
            QuarterEnd.AddYears(-1),
            QuarterRevenue
        );
        corrupt.XbrlContent.FileContent.Bytes = [1, 2, 3];
        await DbContext.SaveChangesAsync();

        await Sweep(allowance: 1);

        (await Facts()).Should().ContainSingle().Which.DocumentId.Should().Be(annual.Id);
        (await DbContext.Set<Error>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SelectDue_TakesOnlyArchivedCapturedReportsOfDepartedFilers()
    {
        var departed = await SeedIssuer();
        var followed = await SeedIssuer("0000001802", active: true);
        var due = await SeedArchived(departed, DocumentType.TenK, YearEnd, YearRevenue);
        await SeedArchived(followed, DocumentType.TenK, YearEnd, YearRevenue);
        await SeedDocument(departed, DocumentType.TenK, YearEnd.AddYears(-1), null, [YearRevenue]);
        await SeedArchived(departed, DocumentType.EightK, YearEnd, YearRevenue);
        await SeedArchived(departed, DocumentType.TenK, DateOnly.MinValue, YearRevenue);
        var uncaptured = await SeedArchived(departed, DocumentType.TenQ, QuarterEnd);
        uncaptured.XbrlStatus = XbrlCaptureStatus.NotPresent;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().Equal(due.Id);
    }

    // The text is stored on every report read, so a changed spelling would read the whole archive again.
    [Theory]
    [InlineData("2012-03-05", "ABCDEF0123456789", "7:20120305:ABCDEF012345")]
    [InlineData("2012-11-30", null, "7:20121130:")]
    [InlineData(null, "ABCDEF0123456789", "-")]
    public async Task SelectDue_CompanyFactsCheckpoint_KeepsTheEvidenceTextStoredReportsHold(
        string lastFiled,
        string fingerprint,
        string checkpointText
    )
    {
        var issuer = await SeedIssuer();
        var quarter = await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd, QuarterRevenue);
        await SeedArchived(issuer, DocumentType.TenQ, QuarterEnd.AddYears(-1), QuarterRevenue);
        var annual = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        annual.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        DbContext.Add(
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = issuer.Id,
                ImporterVersion = 7,
                LastFiledDateSeen = lastFiled == null ? null : DateOnly.Parse(lastFiled),
                CalendarEvidenceFingerprint = fingerprint,
            }
        );
        await DbContext.SaveChangesAsync();

        await using (var context = Fixture.CreateDbContext())
            (
                await ArchivedReportExtraction
                    .SelectDue(context)
                    .Where(due => due.Document.Id == quarter.Id)
                    .Select(due => due.Evidence)
                    .SingleAsync()
            )
                .Should()
                .Be($"archive-1:2:1:{checkpointText}");

        quarter.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        quarter.XbrlCalendarEvidenceFingerprint = $"archive-1:2:1:{checkpointText}";
        await DbContext.SaveChangesAsync();
        (await Due()).Should().NotContain(quarter.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_ReadIsCancelled_StopsOnlyWhenTheRunItselfWasCancelled(bool isShutdown)
    {
        var annual = await SeedArchived(
            await SeedIssuer(),
            DocumentType.TenK,
            YearEnd,
            YearRevenue
        );
        using var shutdown = new CancellationTokenSource();
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Stream>(_ =>
            {
                if (isShutdown)
                    shutdown.Cancel();
                throw new OperationCanceledException();
            });
        await using var context = Fixture.CreateDbContext();
        await using var writes = Fixture.CreateDbContext();
        var extraction = new ArchivedReportExtraction(
            Scopes(context, writes, files),
            NullLogger<XbrlFactsExtractionWorker>(),
            Reporter(writes),
            ErrorSource.FinancialFactsScraper
        );

        var run = () => extraction.Run(5, shutdown.Token);

        if (isShutdown)
            await run.Should().ThrowAsync<OperationCanceledException>();
        else
            await run.Should().NotThrowAsync();
        (await Stored(annual)).XbrlFactsAttempts.Should().Be(1);
        (await Due()).Should().Equal(annual.Id);
    }

    private async Task<List<Guid>> Due()
    {
        await using var context = Fixture.CreateDbContext();
        return await ArchivedReportExtraction
            .InReadingOrder(ArchivedReportExtraction.SelectDue(context))
            .Select(due => due.Document.Id)
            .ToListAsync();
    }

    private async Task<Document> Stored(Document document)
    {
        await using var context = Fixture.CreateDbContext();
        return await context.Set<Document>().AsNoTracking().SingleAsync(d => d.Id == document.Id);
    }

    private async Task<List<FinancialFact>> Facts()
    {
        await using var context = Fixture.CreateDbContext();
        return await context.Set<FinancialFact>().AsNoTracking().ToListAsync();
    }

    private async Task Sweep(int allowance)
    {
        await using var context = Fixture.CreateDbContext();
        await using var writes = Fixture.CreateDbContext();
        await using var errors = Fixture.CreateDbContext();
        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            Scopes(context, writes),
            Reporter(errors),
            Options.Create(new XbrlFactsExtractionOptions { ArchivedReportsPerCycle = allowance })
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;
    }

    private static IServiceScopeFactory Scopes(
        EquiblesFinancialDbContext context,
        EquiblesFinancialDbContext writes,
        IFileManager files = null
    ) =>
        ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(DocumentRepository), new DocumentRepository(context)),
            (typeof(XbrlFactExtractionService), Service(writes, files)),
            (
                typeof(BalanceSheetRefusalGate),
                new BalanceSheetRefusalGate(
                    ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), writes)),
                    NullLogger<BalanceSheetRefusalGate>()
                )
            )
        );

    private static ErrorReporter Reporter(EquiblesFinancialDbContext context) =>
        new(
            ServiceScopeSubstitute.Create(
                (typeof(ErrorManager), new ErrorManager(new ErrorRepository(context)))
            ),
            NullLogger<ErrorReporter>()
        );

    private static XbrlFactExtractionService Service(
        EquiblesFinancialDbContext context,
        IFileManager files = null
    )
    {
        var scopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
            (typeof(IssuerCoverStatementRepository), new IssuerCoverStatementRepository(context))
        );
        if (files == null)
        {
            files = Substitute.For<IFileManager>();
            files
                .OpenRead(Arg.Any<File>())
                .Returns(call => new MemoryStream(
                    call.Arg<File>().FileContent.Bytes,
                    writable: false
                ));
        }
        return new XbrlFactExtractionService(
            scopes,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>(),
            new FiscalCalendarEvidenceReader(scopes, files, new InlineXbrlParser())
        );
    }

    // Labelled as no reading here would label it, so a row that was rewritten shows.
    private static FinancialFact CompanyFact(
        EquityIssuer issuer,
        Document source,
        string tag,
        DateOnly start,
        DateOnly end,
        decimal value
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConcept = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = tag },
            DocumentId = source.Id,
            Unit = "USD",
            PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
            FiscalYear = 2011,
            FiscalPeriod = SecFiscalPeriod.Q4,
            Form = source.DocumentType,
            FiledDate = source.ReportingDate,
            AccessionNumber = source.AccessionNumber,
            DimensionsKey = "",
            Source = FinancialFactSource.CompanyFacts,
        };

    private async Task<EquityIssuer> SeedIssuer(string cik = Cik, bool active = false)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "T" + cik[^4..],
            Name: "Issuer " + cik,
            Cik: cik,
            Active: active,
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private Task<Document> SeedArchived(
        EquityIssuer issuer,
        DocumentType form,
        DateOnly periodEnd,
        params ReportedFact[] facts
    ) => SeedArchived(issuer, form, periodEnd, statedYearEnd: null, facts);

    private async Task<Document> SeedArchived(
        EquityIssuer issuer,
        DocumentType form,
        DateOnly periodEnd,
        string statedYearEnd,
        ReportedFact[] facts
    )
    {
        var document = await SeedDocument(issuer, form, periodEnd, statedYearEnd, facts);
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = document.Id,
                AccessionNumber = document.AccessionNumber,
                FilingDate = document.ReportingDate,
                Form = form.DisplayName,
                FilerCik = issuer.Cik.TrimStart('0'),
            }
        );
        await DbContext.SaveChangesAsync();
        return document;
    }

    private async Task<Document> SeedDocument(
        EquityIssuer issuer,
        DocumentType form,
        DateOnly periodEnd,
        string statedYearEnd,
        ReportedFact[] facts
    )
    {
        var envelope = Envelope(issuer.Cik, statedYearEnd, facts);
        var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = NewFile("txt", [0x20]),
            DocumentType = form,
            ReportingForDate = periodEnd,
            ReportingDate = periodEnd == DateOnly.MinValue ? YearEnd : periodEnd.AddDays(40),
            AccessionNumber = $"{issuer.Cik}-12-{++_filings:D6}",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = NewFile("gz", compressed),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static File NewFile(string extension, byte[] bytes) =>
        new()
        {
            Name = "filing",
            Extension = extension,
            ContentType = "application/octet-stream",
            Size = bytes.Length,
            FileContent = new FileContent { Bytes = bytes },
        };

    private static string Envelope(string cik, string statedYearEnd, ReportedFact[] facts)
    {
        var body = new StringBuilder();
        for (var i = 0; i < facts.Length; i++)
        {
            var fact = facts[i];
            var segment =
                fact.Axis == null
                    ? ""
                    : $"""<xbrli:segment><xbrldi:explicitMember dimension="{fact.Axis}">co:SomeMember</xbrldi:explicitMember></xbrli:segment>""";
            var period =
                fact.Start == fact.End
                    ? $"<xbrli:instant>{fact.End:yyyy-MM-dd}</xbrli:instant>"
                    : $"<xbrli:startDate>{fact.Start:yyyy-MM-dd}</xbrli:startDate><xbrli:endDate>{fact.End:yyyy-MM-dd}</xbrli:endDate>";
            body.Append(
                $"""
                <xbrli:context id="c{i}"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">{fact.Cik
                    ?? cik}</xbrli:identifier>{segment}</xbrli:entity>
                <xbrli:period>{period}</xbrli:period></xbrli:context>
                <ix:nonFraction name="{fact.Name}" contextRef="c{i}" unitRef="usd" decimals="0">{fact.Value}</ix:nonFraction>
                """
            );
        }
        if (statedYearEnd != null)
            body.Append(
                $"""<ix:nonNumeric name="dei:CurrentFiscalYearEndDate" contextRef="c0">{statedYearEnd}</ix:nonNumeric>"""
            );
        return $"""
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
            xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
            xmlns:xbrldi="http://xbrl.org/2006/xbrldi" xmlns:srt="http://fasb.org/srt/2012"
            xmlns:dei="http://xbrl.sec.gov/dei/2012" xmlns:us-gaap="http://fasb.org/us-gaap/2012" xmlns:co="http://www.example.com/2012"><body>
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            {body}
            </body></html>
            """;
    }
}
