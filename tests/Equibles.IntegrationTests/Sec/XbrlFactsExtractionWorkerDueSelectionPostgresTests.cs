using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.HostedService;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class XbrlFactsExtractionWorkerDueSelectionPostgresTests : ParadeDbMcpTestBase
{
    public XbrlFactsExtractionWorkerDueSelectionPostgresTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The co-registrant test runs once per captured filing the scan passes. Compared null-safely, the two
    // accessions cannot be matched through the accession index, and on a full corpus the selection never returns.
    [Fact]
    public async Task SelectDueDocuments_CoRegistrantCopies_AreMatchedByADirectAccessionComparison()
    {
        var reitCopy = await SeedCapturedFiling("SOHO", "0001193125-26-157013");
        var partnershipCopy = await SeedCapturedFiling("SOHOP", "0001193125-26-157013");
        await SeedCapturedFiling("ALONE", "0001193125-26-157099");
        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext).GetByXbrlStatus(XbrlCaptureStatus.Captured),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([reitCopy.Id, partnershipCopy.Id]);
        due.ToQueryString().Should().NotContain("\"AccessionNumber\" IS NULL");
    }

    [Fact]
    public async Task SelectDueDocuments_ArchiveCopies_DoNotDrainOrTriggerCoRegistrantReplay()
    {
        const string shared = "0000000001-26-000001";
        var live = await SeedCapturedFiling("LIVE", "0000000001-26-000002");
        live.XbrlFactsVersion = 0;
        await SeedCapturedFiling("SOLO", shared);
        var archived = await SeedCapturedFiling("ARCHIVE", shared);
        archived.XbrlFactsVersion = 0;
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = archived.Id,
                AccessionNumber = shared,
                FilingDate = archived.ReportingDate,
                Form = "8-K",
                FilerCik = "1",
            }
        );
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync()).Should().Equal(live.Id);
    }

    // The precision replay's form list translates, and picks periodic reports of every representation below its
    // version while an 8-K and a report already read at it stay put.
    [Fact]
    public async Task SelectDueDocuments_PeriodicReportsBelowThePrecisionReplayVersion_AreDue()
    {
        var annual = await SeedCapturedFiling("ANNUAL", "0000000003-26-000001");
        var interim = await SeedCapturedFiling("INTERIM", "0000000004-26-000001");
        var esef = await SeedCapturedFiling("ESEF", "0000000005-26-000001");
        var eightK = await SeedCapturedFiling("EVENT", "0000000006-26-000001");
        var read = await SeedCapturedFiling("READ", "0000000007-26-000001");
        var esefInterim = await SeedCapturedFiling("ESEFH", "0000000008-26-000001");
        esefInterim.DocumentType = DocumentType.EsefReport;
        annual.DocumentType = DocumentType.TenK;
        annual.XbrlType = XbrlType.StandaloneXbrl;
        interim.DocumentType = DocumentType.SixK;
        esef.DocumentType = DocumentType.EsefAnnualReport;
        esef.XbrlType = XbrlType.JsonXbrl;
        read.DocumentType = DocumentType.TenQ;
        read.XbrlFactsVersion = XbrlFactExtractionService.PrecisionReplayVersion;
        // Without a cover count stored the cover replay would read it once more.
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        DbContext.AddRange(
            cover,
            new FinancialFact
            {
                EquityIssuerId = read.EquityIssuerId,
                FinancialConceptId = cover.Id,
                DocumentId = read.Id,
                Unit = "shares",
                Value = 40_000_000m,
                PeriodType = FactPeriodType.Instant,
                PeriodStart = read.ReportingDate,
                PeriodEnd = read.ReportingDate,
                FiledDate = read.ReportingDate,
                Form = DocumentType.TenQ,
                AccessionNumber = read.AccessionNumber,
                DimensionsKey = "",
            }
        );
        foreach (var document in new[] { annual, interim, esef, esefInterim, eightK })
        {
            document.XbrlFactsVersion = XbrlFactExtractionService.PrecisionReplayVersion - 1;
        }
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([annual.Id, interim.Id, esef.Id, esefInterim.Id]);
    }

    // A European inline report without tries left is due once this version's refusal rules replace the ones that parked
    // it, and stays due while this version's own tries last. Any other parked document, and one these rules parked, stay
    // out.
    [Fact]
    public async Task SelectDueDocuments_ReportAnEarlierRefusalRuleParked_IsDueOnce()
    {
        var annual = await SeedCapturedFiling("ANNUAL", "0000000003-26-000001");
        var interim = await SeedCapturedFiling("INTERIM", "0000000004-26-000001");
        var current = await SeedCapturedFiling("CURRENT", "0000000005-26-000001");
        var json = await SeedCapturedFiling("JSON", "0000000006-26-000001");
        var domestic = await SeedCapturedFiling("DOMESTIC", "0000000007-26-000001");
        var retried = await SeedCapturedFiling("RETRIED", "0000000008-26-000001");
        foreach (var document in new[] { annual, interim, current, json, domestic, retried })
        {
            document.DocumentType = DocumentType.EsefAnnualReport;
            document.XbrlType = XbrlType.InlineIxbrl;
            document.XbrlFactsVersion = XbrlFactExtractionService.EsefRefusalReplayVersion - 1;
            document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
            document.XbrlFactsAttemptVersion =
                XbrlFactExtractionService.EsefRefusalReplayVersion - 1;
        }
        interim.DocumentType = DocumentType.EsefReport;
        current.XbrlFactsAttemptVersion = XbrlFactExtractionService.EsefRefusalReplayVersion;
        retried.XbrlFactsAttempts = 1;
        retried.XbrlFactsAttemptVersion = XbrlFactExtractionService.EsefRefusalReplayVersion;
        json.XbrlType = XbrlType.JsonXbrl;
        domestic.DocumentType = DocumentType.TwentyF;
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([annual.Id, interim.Id, retried.Id]);
    }

    // Every European inline report is due once more after the precision replay, a JSON one only from the list.
    [Fact]
    public async Task SelectDueDocuments_EuropeanInlineReports_AreDueOnce()
    {
        var annual = await SeedCapturedFiling("ANNUAL", "0000000003-26-000001");
        var interim = await SeedCapturedFiling("INTERIM", "0000000004-26-000001");
        var untyped = await SeedCapturedFiling("UNTYPED", "0000000005-26-000001");
        var json = await SeedCapturedFiling("JSON", "0000000006-26-000001");
        var listed = await SeedCapturedFiling("LISTED", "0000000007-26-000001");
        var read = await SeedCapturedFiling("READ", "0000000008-26-000001");
        foreach (var document in new[] { annual, interim, untyped, json, listed, read })
        {
            document.DocumentType = DocumentType.EsefAnnualReport;
            document.XbrlType = XbrlType.InlineIxbrl;
            document.XbrlFactsVersion = XbrlFactExtractionService.PerShareScaleReplayVersion - 1;
        }
        interim.DocumentType = DocumentType.EsefReport;
        untyped.XbrlType = null;
        json.XbrlType = listed.XbrlType = XbrlType.JsonXbrl;
        read.XbrlFactsVersion = XbrlFactExtractionService.PerShareScaleReplayVersion;
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>(),
            [listed.Id]
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([annual.Id, interim.Id, untyped.Id, listed.Id]);
    }

    // The title tests translate, and pick 8-Ks no other replay reaches while their neighbours stay put.
    [Fact]
    public async Task SelectDueDocuments_FilingBehindAStoredTitleToReadAgain_IsDue()
    {
        var right = await SeedCapturedFiling("RIGHT", "0000000009-26-000001");
        var share = await SeedCapturedFiling("SHARE", "0000000010-26-000001");
        var common = await SeedCapturedFiling("PLAIN", "0000000011-26-000001");
        foreach (
            var (document, title) in new[]
            {
                (right, "Rights to Purchase Preferred Stock"),
                (share, "Common Stock"),
                (common, "COMMON"),
            }
        )
        {
            document.XbrlFactsVersion = XbrlFactExtractionService.RightTitleReplayVersion - 1;
            DbContext.Add(
                new IssuerSecurityRegistration
                {
                    EquityIssuerId = document.EquityIssuerId,
                    TradingSymbol = "ACME",
                    Title = title,
                    AccessionNumber = document.AccessionNumber,
                    FiledDate = document.ReportingDate,
                }
            );
        }
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync()).Should().BeEquivalentTo([right.Id, common.Id]);
    }

    // Earlier readers could store only the first word of "Common Units". Exhaustion stops
    // the replay but cannot turn that fragment into proof of a share.
    [Theory]
    [InlineData(24, Document.MaxXbrlFactsAttempts - 1, false, true, false)]
    [InlineData(24, Document.MaxXbrlFactsAttempts, false, false, false)]
    [InlineData(24, 0, true, true, false)]
    [InlineData(25, 0, false, true, false)]
    [InlineData(25, Document.MaxXbrlFactsAttempts - 1, true, true, false)]
    [InlineData(25, Document.MaxXbrlFactsAttempts, true, false, false)]
    [InlineData(26, 0, false, true, false)]
    [InlineData(26, Document.MaxXbrlFactsAttempts - 1, true, true, false)]
    [InlineData(26, Document.MaxXbrlFactsAttempts, true, false, false)]
    [InlineData(27, 0, false, true, false)]
    [InlineData(27, Document.MaxXbrlFactsAttempts - 1, true, true, false)]
    [InlineData(27, Document.MaxXbrlFactsAttempts, true, false, false)]
    [InlineData(28, 0, false, true, false)]
    [InlineData(28, Document.MaxXbrlFactsAttempts - 1, true, true, false)]
    [InlineData(28, Document.MaxXbrlFactsAttempts, true, false, false)]
    [InlineData(29, 0, false, false, false)]
    [InlineData(29, 0, true, false, true)]
    [InlineData(30, 0, true, false, true)]
    public async Task SelectDueDocuments_StoredCommonTitle_RequiresAFullReadForProof(
        int version,
        int attempts,
        bool read,
        bool due,
        bool proven
    )
    {
        var filing = await SeedCapturedFiling("PLAIN", "0000000011-26-000001");
        filing.XbrlFactsVersion = version;
        filing.XbrlFactsAttempts = attempts;
        filing.XbrlFactsAttemptVersion = version;
        var registrations = DbContext.Set<IssuerSecurityRegistration>();
        registrations.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = filing.EquityIssuerId,
                TradingSymbol = "PLAIN",
                Title = "Common",
                FullTitleDocumentId = read ? filing.Id : null,
                FullTitleXbrlContentId = read ? filing.XbrlContentId : null,
                AccessionNumber = filing.AccessionNumber,
                FiledDate = filing.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();

        var selected = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            registrations,
            DbContext.Set<FinancialFact>()
        );
        var readInFull = BareCommonTitle.ReadInFull(registrations, DbContext);

        (await selected.AnyAsync(d => d.Id == filing.Id)).Should().Be(due);
        (await readInFull.AnyAsync()).Should().Be(proven);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("accession")]
    [InlineData("no accession")]
    [InlineData("empty accession")]
    [InlineData("reset")]
    [InlineData("deleted")]
    [InlineData("replaced capture")]
    [InlineData("no capture")]
    [InlineData("not captured")]
    [InlineData("standalone")]
    [InlineData("oversized")]
    [InlineData("european")]
    [InlineData("no recorded capture")]
    [InlineData("no recorded document")]
    [InlineData("archived")]
    public async Task ReadInFull_AnotherCurrentCopy_CannotStandInForTheDocumentThatReadTheRow(
        string change
    )
    {
        var filing = await SeedCapturedFiling("PLAIN", "0000000011-26-000001");
        filing.XbrlFactsVersion = 29;
        // The copy holds the same file, so neither the file nor the accession alone names the document that was read.
        var copy = CoverFilingSeed.Create(filing.EquityIssuerId, filing.AccessionNumber, 29);
        copy.XbrlContent = filing.XbrlContent;
        copy.XbrlContentId = filing.XbrlContentId;
        DbContext.Add(copy);
        var row = new IssuerSecurityRegistration
        {
            EquityIssuerId = filing.EquityIssuerId,
            TradingSymbol = "PLAIN",
            Title = "Common",
            FullTitleDocumentId = filing.Id,
            FullTitleXbrlContentId = filing.XbrlContentId,
            AccessionNumber = filing.AccessionNumber,
            FiledDate = filing.ReportingDate,
        };
        DbContext.Add(row);
        await DbContext.SaveChangesAsync();
        var proven = BareCommonTitle.ReadInFull(
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext
        );
        (await proven.AnyAsync()).Should().BeTrue();

        switch (change)
        {
            case "issuer":
                var other = await SeedCapturedFiling("OTHER", filing.AccessionNumber);
                filing.EquityIssuerId = other.EquityIssuerId;
                break;
            case "accession":
                filing.AccessionNumber = "0000000011-26-000002";
                break;
            case "no accession":
                row.AccessionNumber = filing.AccessionNumber = null;
                break;
            case "empty accession":
                row.AccessionNumber = filing.AccessionNumber = "";
                break;
            case "reset":
                filing.XbrlFactsVersion = 0;
                break;
            case "deleted":
                DbContext.Remove(filing);
                break;
            case "replaced capture":
                filing.XbrlContent = Capture();
                DbContext.Add(filing.XbrlContent);
                break;
            case "no capture":
                filing.XbrlContent = null;
                break;
            case "not captured":
                filing.XbrlStatus = XbrlCaptureStatus.NotPresent;
                break;
            case "standalone":
                filing.XbrlType = XbrlType.StandaloneXbrl;
                break;
            case "oversized":
                filing.XbrlUncompressedSize = Document.MaxParseableXbrlBytes + 1;
                break;
            case "european":
                filing.DocumentType = DocumentType.EsefAnnualReport;
                break;
            case "no recorded capture":
                row.FullTitleXbrlContentId = null;
                break;
            case "no recorded document":
                row.FullTitleDocumentId = null;
                break;
            case "archived":
                DbContext.Add(
                    new SecArchiveDocument
                    {
                        DocumentId = filing.Id,
                        AccessionNumber = filing.AccessionNumber,
                        FilingDate = filing.ReportingDate,
                        Form = filing.DocumentType.DisplayName,
                        FilerCik = "11",
                    }
                );
                break;
        }
        await DbContext.SaveChangesAsync();

        (await proven.AnyAsync()).Should().BeFalse();
    }

    // An older capture has no recorded type or size.
    [Theory]
    [InlineData(null, null)]
    [InlineData(XbrlType.InlineIxbrl, Document.MaxParseableXbrlBytes)]
    public async Task ReadInFull_CaptureTheReaderTakes_IsProof(XbrlType? type, long? size)
    {
        var filing = await SeedCapturedFiling("PLAIN", "0000000011-26-000001");
        filing.XbrlFactsVersion = 29;
        filing.XbrlType = type;
        filing.XbrlUncompressedSize = size;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = filing.EquityIssuerId,
                TradingSymbol = "PLAIN",
                Title = "Common",
                FullTitleDocumentId = filing.Id,
                FullTitleXbrlContentId = filing.XbrlContentId,
                AccessionNumber = filing.AccessionNumber,
                FiledDate = filing.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();

        (
            await BareCommonTitle
                .ReadInFull(DbContext.Set<IssuerSecurityRegistration>(), DbContext)
                .AnyAsync()
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task SelectDueDocuments_FilingBehindAStoredSplitTitle_IsDue()
    {
        var splitTrailingWord = await SeedCapturedFiling("WTFCN", "0000000011-26-000001");
        var bareDepositary = await SeedCapturedFiling("BWBBP", "0000000012-26-000001");
        var unclosedParen = await SeedCapturedFiling("RILYL", "0000000013-26-000001");
        var complete = await SeedCapturedFiling("WHOLE", "0000000014-26-000001");
        foreach (
            var (document, title) in new[]
            {
                (
                    splitTrailingWord,
                    "Depositary Shares, Each Representing a 1/125th Interest in a Share of"
                ),
                (bareDepositary, "Depositary Shares"),
                (unclosedParen, "6.75% Senior Notes due 2024 ("),
                (complete, "Common Stock, par value $1.00 per share"),
            }
        )
        {
            document.XbrlFactsVersion = XbrlFactExtractionService.SplitTitleReplayVersion - 1;
            DbContext.Add(
                new IssuerSecurityRegistration
                {
                    EquityIssuerId = document.EquityIssuerId,
                    TradingSymbol = "ACME",
                    Title = title,
                    AccessionNumber = document.AccessionNumber,
                    FiledDate = document.ReportingDate,
                }
            );
        }
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>(),
            DbContext.Set<IssuerSecurityRegistration>(),
            DbContext.Set<FinancialFact>()
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([splitTrailingWord.Id, bareDepositary.Id, unclosedParen.Id]);
        due.ToQueryString().Should().NotContain("\"AccessionNumber\" IS NULL");
    }

    [Fact]
    public async Task TradingPlanSelection_OnlySchedulesLiveCapturedAnnualFilings()
    {
        var live = await SeedCapturedFiling("LIVE", "0000000001-26-000001");
        var archived = await SeedCapturedFiling("ARCHIVE", "0000000002-26-000001");
        live.DocumentType = DocumentType.TenK;
        archived.DocumentType = DocumentType.TenK;
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = archived.Id,
                AccessionNumber = archived.AccessionNumber,
                FilingDate = archived.ReportingDate,
                Form = "10-K",
                FilerCik = "2",
            }
        );
        await DbContext.SaveChangesAsync();

        var due = InsiderTradingPlanWorker.SelectDueDocuments(new DocumentRepository(DbContext));

        (await due.Select(d => d.Id).ToListAsync()).Should().Equal(live.Id);
    }

    private static Equibles.Media.Data.Models.File Capture() =>
        new()
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
        };

    // An 8-K read at the periodic replay version is due only as a co-registrant copy.
    private async Task<Document> SeedCapturedFiling(string ticker, string accession)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: null
        );
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = new Equibles.Media.Data.Models.File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.EightK,
            ReportingDate = new DateOnly(2026, 4, 15),
            ReportingForDate = new DateOnly(2026, 4, 15),
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = Capture(),
            XbrlFactsVersion = XbrlFactExtractionService.PeriodicReplayVersion,
        };
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }
}
