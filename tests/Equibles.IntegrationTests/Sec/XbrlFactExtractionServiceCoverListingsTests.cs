using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// End-to-end pin of the cover-page 12(b) extraction (#5568): a captured
/// inline envelope's Security12bTitle / TradingSymbol / SecurityExchangeName
/// facts land as ListedSecurity rows, and the row matching the stock's own
/// ticker materializes its ListedSecurityType — so an issuer whose only listed
/// security is a baby bond stops passing for common equity. Also pins the
/// ordering guard (the historical drain visits old filings after new ones, so
/// an older filing's statement must never overwrite a newer row) and symbol
/// normalization end to end (filings write "BRK.B" where the ticker feed says
/// "BRK-B").
/// </summary>
[Collection(HistoricalEquityDbCollection.Name)]
public class XbrlFactExtractionServiceCoverListingsTests : ParadeDbMcpTestBase
{
    public XbrlFactExtractionServiceCoverListingsTests(HistoricalEquityDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Extract_CoverWithNoteAndCommonRows_PersistsListingsAndClassifiesTicker()
    {
        // The QVC shape: the stock row's ticker IS the listed baby bond.
        EquityIssuer stock = SeedStock(ticker: "QVCC");
        var document = await SeedDocument(
            stock,
            CoverEnvelope(
                ("Common", "Common Stock, par value $0.01 per share", "QVCGA", "NASDAQ"),
                ("Notes68", "6.875% Senior Secured Notes due 2068", "QVCC", "NASDAQ")
            ),
            accession: "0001355096-26-000010",
            reportingDate: new DateOnly(2026, 5, 15)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        var rows = await DbContext
            .Set<IssuerSecurityRegistration>()
            .Where(r => r.EquityIssuerId == stock.Id)
            .OrderBy(r => r.TradingSymbol)
            .ToListAsync(CancellationToken.None);

        rows.Should().HaveCount(2);
        rows[0].TradingSymbol.Should().Be("QVCC");
        rows[0].Title.Should().Be("6.875% Senior Secured Notes due 2068");
        rows[0].ExchangeName.Should().Be("NASDAQ");
        rows[0].AccessionNumber.Should().Be("0001355096-26-000010");
        rows[0].FiledDate.Should().Be(new DateOnly(2026, 5, 15));
        rows[1].TradingSymbol.Should().Be("QVCGA");
        var evidence = await DbContext
            .Set<EquityIssuerTickerEvidence>()
            .Where(row => row.EquityIssuerId == stock.Id)
            .OrderBy(row => row.Ticker)
            .ToListAsync(CancellationToken.None);
        evidence.Select(row => row.Ticker).Should().Equal("QVCC", "QVCGA");
        evidence.Should().OnlyContain(row => row.FiledDate == new DateOnly(2026, 5, 15));

        EquityIssuer reloaded = await ReloadStock(stock);
        reloaded
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.DebtSecurities);
        reloaded
            .Presentation.Listing.Security.RegistrationTitle.Should()
            .Be("6.875% Senior Secured Notes due 2068");
    }

    [Fact]
    public async Task Extract_OlderFiling_NeverOverwritesNewerStatement()
    {
        EquityIssuer stock = SeedStock(ticker: "SOHO");
        var newer = await SeedDocument(
            stock,
            CoverEnvelope(("C1", "Common Stock, par value $0.01", "SOHO", "NASDAQ")),
            accession: "0001301236-26-000020",
            reportingDate: new DateOnly(2026, 4, 15)
        );
        var older = await SeedDocument(
            stock,
            CoverEnvelope(("C1", "An obsolete earlier title", "SOHO", "NYSE")),
            accession: "0001301236-25-000009",
            reportingDate: new DateOnly(2025, 3, 20)
        );

        var sut = BuildSut();
        await sut.Extract(newer, CancellationToken.None);
        await sut.Extract(older, CancellationToken.None);

        var row = (
            await DbContext
                .Set<IssuerSecurityRegistration>()
                .Where(r => r.EquityIssuerId == stock.Id)
                .ToListAsync(CancellationToken.None)
        )
            .Should()
            .ContainSingle()
            .Subject;
        row.Title.Should().Be("Common Stock, par value $0.01");
        row.FiledDate.Should().Be(new DateOnly(2026, 4, 15));

        var evidenceDates = await DbContext
            .Set<EquityIssuerTickerEvidence>()
            .Where(evidence => evidence.EquityIssuerId == stock.Id)
            .OrderBy(evidence => evidence.FiledDate)
            .Select(evidence => evidence.FiledDate)
            .ToListAsync(CancellationToken.None);
        evidenceDates.Should().Equal(new DateOnly(2025, 3, 20), new DateOnly(2026, 4, 15));

        EquityIssuer reloaded = await ReloadStock(stock);
        reloaded
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.CommonShares);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("declared oversized", false)]
    [InlineData("actual oversized", false)]
    [InlineData("standalone", false)]
    [InlineData("ESEF", false)]
    [InlineData("missing", true)]
    [InlineData("declared oversized", true)]
    [InlineData("actual oversized", true)]
    [InlineData("standalone", true)]
    [InlineData("ESEF", true)]
    public async Task Extract_WithoutReadingTheSecCover_NeverProvesAStoredFragment(
        string reason,
        bool reopened
    )
    {
        var (_, document) = await SeedTruncatedTitle(
            "<ix:continuation id=\"t1\"> Units</ix:continuation>"
        );
        var registrations = DbContext.Set<IssuerSecurityRegistration>();
        var proven = BareCommonTitle.ReadInFull(registrations, DbContext);
        if (reopened)
        {
            var replacement = document.XbrlContent.FileContent.Bytes;
            document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
                System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", "Common", "ACME", "NYSE")))
            );
            await ExtractAndStamp(document);
            (await proven.AnyAsync()).Should().BeTrue();
            document.XbrlFactsVersion = 0;
            document.XbrlContent.FileContent.Bytes = replacement;
        }
        switch (reason)
        {
            case "missing":
                document.XbrlContent = null;
                break;
            case "declared oversized":
                document.XbrlUncompressedSize =
                    XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;
                break;
            case "actual oversized":
                document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
                    new byte[XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1]
                );
                break;
            case "standalone":
                document.XbrlType = XbrlType.StandaloneXbrl;
                break;
            case "ESEF":
                document.DocumentType = DocumentType.EsefAnnualReport;
                break;
        }
        await DbContext.SaveChangesAsync();

        await ExtractAndStamp(document);

        var row = await registrations.AsNoTracking().SingleAsync();
        row.Title.Should().Be("Common");
        row.FullTitleDocumentId.Should().BeNull();
        (await proven.AnyAsync()).Should().BeFalse();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        if (reopened)
            await AssertSavedCommon(ListedSecurityType.Other);
    }

    // An earlier version stored the first fragment of this title. The re-read corrects the row and the kind.
    [Fact]
    public async Task Extract_StoredFirstFragmentOfAContinuedTitle_IsReplacedByTheWholeTitle()
    {
        var (stock, document) = await SeedTruncatedTitle(
            "<ix:continuation id=\"t1\"> Units</ix:continuation>"
        );
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        await ExtractAndStamp(document);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        var row = await DbContext.Set<IssuerSecurityRegistration>().AsNoTracking().SingleAsync();
        row.Title.Should().Be("Common Units");
        row.FullTitleDocumentId.Should().BeNull();
        var security = (await ReloadStock(stock)).Presentation.Listing.Security;
        security.RegistrationType.Should().Be(ListedSecurityType.Units);
        security.RegistrationTitle.Should().Be("Common Units");
    }

    [Fact]
    public async Task Extract_RetiredSymbol_StillRestampsButCannotSupportANewMatch()
    {
        var (stock, document) = await SeedTruncatedTitle(
            "<ix:continuation id=\"t1\"> </ix:continuation>"
        );
        await ExtractAndStamp(document);
        await DbContext
            .Set<EquityListing>()
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.Active, false));
        await DbContext
            .Set<EquitySecurity>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(security => security.RegistrationType, ListedSecurityType.Other)
            );

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(1);
        await AssertSavedCommon(ListedSecurityType.CommonShares);
        var matches = await BareCommonTitle.MatchSecurities(DbContext, [stock.Id], default);
        matches[(stock.Id, stock.Presentation.Listing.EquitySecurityId)]
            .Should()
            .Be(BareCommonTitleMatch.NoActiveMatch);
    }

    [Fact]
    public async Task Extract_UnchangedCommonTitle_ProvesOnlyTheOwnedRowAndOnlyAfterTheStamp()
    {
        var (stock, document) = await SeedTruncatedTitle(
            "<ix:continuation id=\"t1\"> </ix:continuation>"
        );
        var registrations = DbContext.Set<IssuerSecurityRegistration>();
        var proven = BareCommonTitle.ReadInFull(registrations, DbContext);
        var original = await registrations.AsNoTracking().SingleAsync();

        await BuildSut().Extract(document, CancellationToken.None);

        var read = await registrations.AsNoTracking().SingleAsync();
        read.Id.Should().Be(original.Id);
        read.Title.Should().Be(original.Title);
        read.FullTitleDocumentId.Should().Be(document.Id);
        read.FullTitleXbrlContentId.Should().Be(document.XbrlContentId);
        (await ReloadStock(stock))
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.CommonShares);
        (await proven.AnyAsync()).Should().BeFalse();
        document.XbrlFactsVersion = 29;
        await DbContext.SaveChangesAsync();
        (await proven.SingleAsync()).Id.Should().Be(original.Id);

        var newer = await SeedDocument(
            stock,
            CoverEnvelope(("C", "Common", "ACME", "NYSE")),
            "0000000001-26-000003",
            document.ReportingDate.AddDays(1)
        );
        await ExtractAndStamp(newer);
        (await proven.AsNoTracking().SingleAsync()).FullTitleDocumentId.Should().Be(newer.Id);

        newer.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", "Common Units", "ACME", "NYSE")))
        );
        await ExtractAndStamp(newer);
        var replacement = await registrations.AsNoTracking().SingleAsync();
        replacement.Title.Should().Be("Common Units");
        replacement.FullTitleDocumentId.Should().BeNull();
        replacement.FullTitleXbrlContentId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_BrokenOrAbsentOnReread_WithdrawsPreviouslyProvenCommon(bool broken)
    {
        var (_, document) = await SeedTruncatedTitle("");
        var brokenCover = document.XbrlContent.FileContent.Bytes;
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", "Common", "ACME", "NYSE")))
        );
        await ExtractAndStamp(document);
        (await DbContext.Set<IssuerSecurityRegistration>().AsNoTracking().SingleAsync())
            .FullTitleDocumentId.Should()
            .Be(document.Id);

        document.XbrlContent.FileContent.Bytes = broken
            ? brokenCover
            : GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(CoverEnvelope()));
        await ExtractAndStamp(document);

        (await DbContext.Set<IssuerSecurityRegistration>().AnyAsync()).Should().BeFalse();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        await AssertSavedCommon(ListedSecurityType.Other);
    }

    // The proof stands under the symbol the listing had then, so losing that row takes the kind back in the same write.
    [Theory]
    [InlineData("Common", ListedSecurityType.CommonShares)]
    [InlineData("Common Units", ListedSecurityType.Other)]
    public async Task Extract_ProvenUnderAnEarlierSymbol_KeepsTheKindUntilThatRowChanges(
        string reread,
        ListedSecurityType kind
    )
    {
        var (stock, document) = await SeedTruncatedTitle("");
        foreach (var title in new[] { "Common", reread })
        {
            document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
                System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", title, "ACME", "NYSE")))
            );
            await ExtractAndStamp(document);
            await DbContext.Entry(stock.Presentation.Listing.Security).ReloadAsync();
            stock.Presentation.Listing.Ticker = "NEWCO";
            await DbContext.SaveChangesAsync();
        }

        await AssertSavedCommon(kind);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        await AssertSavedCommon(kind);
    }

    // The symbol the main line trades under was a sibling's before, so a cover that says only "Common" may mean either. It
    // gives the main line no kind, and one it had from that title goes. A whole title needs no proof and still counts.
    [Theory]
    [InlineData("Common", false, ListedSecurityType.Other)]
    [InlineData("Common", true, ListedSecurityType.Other)]
    [InlineData("Common Stock", false, ListedSecurityType.CommonShares)]
    public async Task Extract_SymbolASiblingHadBefore_ProvesNoBareCommon(
        string title,
        bool stampedBefore,
        ListedSecurityType kind
    )
    {
        var (stock, document) = await SeedTruncatedTitle("");
        var main = stock.Presentation.Listing.Security;
        if (stampedBefore)
            main.RegistrationType = ListedSecurityType.CommonShares;
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", title, "ACME", "NYSE")))
        );
        var sibling = new EquitySecurity { EquityIssuerId = stock.Id };
        sibling.Listings.Add(
            new EquityListing
            {
                EquitySecurityId = sibling.Id,
                MarketCountryCode = "US",
                Ticker = "AC-ME",
            }
        );
        DbContext.Add(sibling);
        await DbContext.SaveChangesAsync();
        sibling.Listings.Single().Ticker = "ACMEB";
        await DbContext.SaveChangesAsync();

        await ExtractAndStamp(document);

        var stored = await DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .SingleAsync(security => security.Id == main.Id);
        stored.RegistrationTitle.Should().Be(title);
        stored.RegistrationType.Should().Be(kind);
    }

    private async Task AssertSavedCommon(ListedSecurityType kind)
    {
        var security = await DbContext.Set<EquitySecurity>().AsNoTracking().SingleAsync();
        security.RegistrationTitle.Should().Be("Common");
        security.RegistrationType.Should().Be(kind);
    }

    // The kind goes with the lost title, also while another filing names the shares in full under the security's second
    // symbol: that row does not say how the main line's title ends. Where the security's own title is a whole one it goes
    // too while the row under its symbol is an unproven "Common", and stays once that row is gone.
    [Theory]
    [InlineData("other row", true)]
    [InlineData("other row", false)]
    [InlineData("whole title", true)]
    [InlineData("whole title", false)]
    public async Task Extract_CommonWithdrawnOrUnproven_KeepsAWholeTitlesKindOnlyWithoutTheRow(
        string basis,
        bool withdrawn
    )
    {
        var (stock, document) = await SeedTruncatedTitle("");
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", "Common", "ACME", "NYSE")))
        );
        await ExtractAndStamp(document);
        var securityId = stock.Presentation.Listing.EquitySecurityId;
        if (basis == "other row")
            DbContext.AddRange(
                new EquityListing
                {
                    EquitySecurityId = securityId,
                    MarketCountryCode = "US",
                    Ticker = "ACME-A",
                },
                new IssuerSecurityRegistration
                {
                    EquityIssuerId = stock.Id,
                    TradingSymbol = "ACME.A",
                    Title = "Common Stock, par value $0.01 per share",
                    AccessionNumber = "0000000001-26-000009",
                    FiledDate = document.ReportingDate,
                }
            );
        await DbContext.SaveChangesAsync();
        var title = basis == "whole title" ? "Common Stock, par value $0.01 per share" : "Common";
        await DbContext
            .Set<EquitySecurity>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RegistrationTitle, title));
        if (withdrawn)
            document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
                System.Text.Encoding.UTF8.GetBytes(CoverEnvelope())
            );
        else
            document.XbrlContent = null;
        await DbContext.SaveChangesAsync();

        await ExtractAndStamp(document);

        var rows = DbContext.Set<IssuerSecurityRegistration>().AsNoTracking();
        (await rows.AnyAsync(row => row.FullTitleDocumentId != null)).Should().BeFalse();
        (await rows.AnyAsync(row => row.TradingSymbol == "ACME")).Should().Be(!withdrawn);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        var security = await DbContext.Set<EquitySecurity>().AsNoTracking().SingleAsync();
        security.RegistrationTitle.Should().Be(title);
        security
            .RegistrationType.Should()
            .Be(
                basis == "whole title" && withdrawn
                    ? ListedSecurityType.CommonShares
                    : ListedSecurityType.Other
            );
    }

    // Reading the cover in full after its capture was lost gives the main line its title and its kind again.
    [Fact]
    public async Task Extract_CommonReadAgainInFull_BringsTheKindOfAWholeTitleBack()
    {
        var (stock, document) = await SeedTruncatedTitle("");
        var capture = document.XbrlContent;
        capture.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope(("C", "Common", "ACME", "NYSE")))
        );
        await ExtractAndStamp(document);
        var main = stock.Presentation.Listing.Security;
        main.RegistrationTitle = "Common Stock";
        document.XbrlContent = null;
        await DbContext.SaveChangesAsync();
        await ExtractAndStamp(document);
        await DbContext.Entry(main).ReloadAsync();
        main.RegistrationType.Should().Be(ListedSecurityType.Other);
        main.RegistrationTitle.Should().Be("Common Stock");

        document.XbrlContent = capture;
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        await DbContext.SaveChangesAsync();
        await ExtractAndStamp(document);

        await AssertSavedCommon(ListedSecurityType.CommonShares);
    }

    // The filing's new reading names the second class's symbol "Common Units". The class had its kind from the "Common"
    // stored before, and only the main line is stamped from the new title.
    [Fact]
    public async Task Extract_CommonOfASecondClassReplaced_TakesItsKindBack()
    {
        var (stock, document) = await SeedTruncatedTitle("");
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(stock, ["ACMEU"]);
        var second = stock.Securities.Single(s =>
            s.Id != stock.Presentation.Listing.EquitySecurityId
        );
        second.RegistrationTitle = "Common";
        second.RegistrationType = ListedSecurityType.CommonShares;
        DbContext.Add(second);
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(
                CoverEnvelope(("C", "Common", "ACME", "NYSE"), ("U", "Common", "ACMEU", "NYSE"))
            )
        );
        await ExtractAndStamp(document);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(
                CoverEnvelope(
                    ("C", "Common", "ACME", "NYSE"),
                    ("U", "Common Units", "ACMEU", "NYSE")
                )
            )
        );

        await ExtractAndStamp(document);

        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        var kinds = await DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.Id, row => row.RegistrationType);
        kinds[second.Id].Should().Be(ListedSecurityType.Other);
        kinds[stock.Presentation.Listing.EquitySecurityId]
            .Should()
            .Be(ListedSecurityType.CommonShares);
    }

    // The re-read cannot find the title's end: the stored first part is withdrawn, the filing's symbol stays as
    // evidence, and the re-stamp never takes the part for a share. The filing's other stored row is complete
    // and stays.
    [Fact]
    public async Task Extract_StoredFirstFragmentOfABrokenTitle_IsWithdrawnAndNeverRestamped()
    {
        var (stock, document) = await SeedTruncatedTitle("");
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = stock.Id,
                TradingSymbol = "ACMEN",
                Title = "6.5% Notes due 2030",
                AccessionNumber = document.AccessionNumber,
                FiledDate = document.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);

        await ExtractAndStamp(document);
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);

        (await DbContext.Set<IssuerSecurityRegistration>().Select(row => row.Title).ToListAsync())
            .Should()
            .Equal("6.5% Notes due 2030");
        (await DbContext.Set<EquityIssuerTickerEvidence>().Select(row => row.Ticker).ToListAsync())
            .Should()
            .Equal("ACME");
        (await ReloadStock(stock))
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.Other);
    }

    [Fact]
    public async Task Extract_StoredCommonTheFilingNoLongerStates_IsWithdrawn()
    {
        var (_, document) = await SeedTruncatedTitle("");
        document.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
            System.Text.Encoding.UTF8.GetBytes(CoverEnvelope())
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);

        await ExtractAndStamp(document);

        (await DbContext.Set<IssuerSecurityRegistration>().AnyAsync()).Should().BeFalse();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
    }

    // Reading another of the issuer's filings must not settle a title that filing did not state.
    [Fact]
    public async Task Extract_AnotherFiling_LeavesACommonTitleAloneUntilItsOwnFilingIsReadInFull()
    {
        var (stock, document) = await SeedTruncatedTitle(
            "<ix:continuation id=\"t1\"> </ix:continuation>"
        );
        var other = await SeedDocument(
            stock,
            CoverEnvelope(("N", "6.5% Notes due 2030", "ACMEN", "NYSE")),
            accession: "0000000001-26-000003",
            reportingDate: new DateOnly(2026, 7, 1)
        );

        await ExtractAndStamp(other);
        (await ReloadStock(stock))
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.Other);

        document.XbrlFactsVersion = 29;
        await DbContext.SaveChangesAsync(CancellationToken.None);
        await ExtractAndStamp(other);
        (await ReloadStock(stock))
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.Other);

        await ExtractAndStamp(document);
        stock.Presentation.Listing.Security.RegistrationType = ListedSecurityType.Other;
        await DbContext.SaveChangesAsync();
        await ExtractAndStamp(other);
        (await ReloadStock(stock))
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.CommonShares);
    }

    // What the previous extraction version left behind for a title continued in a second fragment.
    private async Task<(EquityIssuer Stock, Document Document)> SeedTruncatedTitle(
        string continuation
    )
    {
        EquityIssuer stock = SeedStock(ticker: "ACME");
        stock.Presentation.Listing.Security.RegistrationType = ListedSecurityType.Other;
        stock.Presentation.Listing.Security.RegistrationTitle = "Common";
        var document = await SeedDocument(
            stock,
            CoverEnvelope(("C", "Common", "ACME", "NYSE"))
                .Replace(
                    "name=\"dei:Security12bTitle\"",
                    "name=\"dei:Security12bTitle\" continuedAt=\"t1\""
                )
                .Replace("</body>", continuation + "</body>"),
            accession: "0000000001-26-000002",
            reportingDate: new DateOnly(2026, 6, 1)
        );
        document.XbrlFactsVersion = BareCommonTitle.ReadInFullVersion - 1;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = stock.Id,
                TradingSymbol = "ACME",
                Title = "Common",
                AccessionNumber = document.AccessionNumber,
                FiledDate = document.ReportingDate,
            }
        );
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = stock.Id,
                Ticker = "ACME",
                FiledDate = document.ReportingDate,
                SourceDocumentId = document.Id,
                AccessionNumber = document.AccessionNumber,
            }
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);
        return (stock, document);
    }

    private async Task ExtractAndStamp(Document document)
    {
        await BuildSut().Extract(document, CancellationToken.None);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync(CancellationToken.None);
    }

    // A member the cover names no registrant for is a subsidiary's or trust's security the filer registers.
    [Fact]
    public async Task Extract_LegalEntityRowOnACoverNamingOneRegistrant_StaysTheFilers()
    {
        EquityIssuer reit = SeedStock(ticker: "SOHON", cik: "1301236");
        var envelope = CombinedCoverEnvelope(
            "0001301236",
            ("Pref", "8.0% Series B Preferred Stock", "SOHOB", null),
            ("Notes", "7.0% Notes due 2030", "SOHOL", "soho:SotherlyHotelsLpMember")
        );
        var only = await SeedDocument(
            reit,
            envelope,
            "0001193125-26-157013",
            new DateOnly(2026, 4, 15)
        );
        DbContext.ChangeTracker.Clear();

        await BuildSut().Extract(only, CancellationToken.None);

        var registrations = await DbContext
            .Set<IssuerSecurityRegistration>()
            .OrderBy(row => row.TradingSymbol)
            .Select(row => new { row.EquityIssuerId, row.TradingSymbol })
            .ToListAsync(CancellationToken.None);
        registrations
            .Should()
            .Equal(
                new { EquityIssuerId = reit.Id, TradingSymbol = "SOHOB" },
                new { EquityIssuerId = reit.Id, TradingSymbol = "SOHOL" }
            );
    }

    [Fact]
    public async Task Extract_FiledDotSymbol_MatchesDashTicker()
    {
        // The ticker feed writes class shares with a dash; the filing uses a
        // dot. Both must normalize onto the same row or the class share never
        // classifies.
        EquityIssuer stock = SeedStock(ticker: "BRK-B");
        var document = await SeedDocument(
            stock,
            CoverEnvelope(("C1", "Class B Common Stock", "BRK.B", "NYSE")),
            accession: "0001067983-26-000005",
            reportingDate: new DateOnly(2026, 2, 25)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        EquityIssuer reloaded = await ReloadStock(stock);
        reloaded
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.CommonShares);
        reloaded
            .Presentation.Listing.Security.RegistrationTitle.Should()
            .Be("Class B Common Stock");
    }

    [Fact]
    public async Task Extract_EnvelopeWithoutCoverFacts_LeavesClassificationUntouched()
    {
        // Many report types carry no 12(b) table; absence is not evidence.
        EquityIssuer stock = SeedStock(ticker: "ACME");
        var document = await SeedDocument(
            stock,
            CoverEnvelope(),
            accession: "0000000001-26-000001",
            reportingDate: new DateOnly(2026, 6, 1)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        (await DbContext.Set<IssuerSecurityRegistration>().CountAsync(CancellationToken.None))
            .Should()
            .Be(0);
        EquityIssuer reloaded = await ReloadStock(stock);
        reloaded
            .Presentation.Listing.Security.RegistrationType.Should()
            .Be(ListedSecurityType.Unknown);
        reloaded.Presentation.Listing.Security.RegistrationTitle.Should().BeNull();
    }

    [Fact]
    public async Task Extract_SameDocumentTwice_KeepsOneRowPerSymbol()
    {
        EquityIssuer stock = SeedStock(ticker: "ACME");
        var document = await SeedDocument(
            stock,
            CoverEnvelope(("C1", "Common Stock", "ACME", "NYSE")),
            accession: "0000000001-26-000002",
            reportingDate: new DateOnly(2026, 6, 1)
        );

        var sut = BuildSut();
        await sut.Extract(document, CancellationToken.None);
        await sut.Extract(document, CancellationToken.None);

        (
            await DbContext
                .Set<IssuerSecurityRegistration>()
                .CountAsync(r => r.EquityIssuerId == stock.Id, CancellationToken.None)
        )
            .Should()
            .Be(1);
    }

    // Reading the filing again is the whole correction of a line an earlier read named after its attached right.
    [Theory]
    [InlineData(
        "regis-8k-2026-12-07.htm.gz",
        "EightK",
        "RGS",
        "716643",
        "Common Stock, $0.05 par value"
    )]
    [InlineData(
        "descartes-40f-2024-01-31.htm.gz",
        "FortyF",
        "DSGX",
        "1050140",
        "Common Shares, no par value"
    )]
    public async Task Extract_FilingThatNamedALineAfterItsAttachedRight_RestoresTheShare(
        string fixture,
        string form,
        string ticker,
        string cik,
        string shareTitle
    )
    {
        const string RightTitle = "Rights to Purchase Preferred Stock";
        EquityIssuer stock = SeedStock(ticker, cik);
        var envelope = System.Text.Encoding.UTF8.GetString(
            GzipCompressor.Decompress(
                System.IO.File.ReadAllBytes(
                    System.IO.Path.Combine("TestAssets", "Sec", "AttachedRights", fixture)
                )
            )
        );
        var document = await SeedDocument(
            stock,
            envelope,
            accession: "0000000001-26-000003",
            reportingDate: new DateOnly(2026, 12, 7),
            type: DocumentType.FromValue(form)
        );
        stock.Presentation.Listing.Security.RegistrationType = ListedSecurityType.Rights;
        stock.Presentation.Listing.Security.RegistrationTitle = RightTitle;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = stock.Id,
                TradingSymbol = ticker,
                Title = RightTitle,
                AccessionNumber = document.AccessionNumber,
                FiledDate = document.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);

        await BuildSut().Extract(document, CancellationToken.None);

        var row = await DbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .SingleAsync(r => r.EquityIssuerId == stock.Id, CancellationToken.None);
        row.Title.Should().Be(shareTitle);
        var security = (await ReloadStock(stock)).Presentation.Listing.Security;
        security.RegistrationType.Should().Be(ListedSecurityType.CommonShares);
        security.RegistrationTitle.Should().Be(shareTitle);
    }

    [Fact]
    public async Task Extract_AfterLegacyOwnerRetirement_PersistsNativeEvidenceAndClassification()
    {
        var legacy = new CommonStock
        {
            Ticker = "NATIVE",
            Name = "Native Corp.",
            Cik = "NATIVE",
        };
        DbContext.Add(legacy);
        await DbContext.SaveChangesAsync();
        var stock = await new EquityIssuerRepository(DbContext).Get(legacy.Id);
        var document = await SeedDocument(
            stock,
            CoverEnvelope(("C1", "Class A Common Stock", "NATIVE", "NYSE")),
            "0000000001-26-000010",
            new DateOnly(2026, 6, 1)
        );
        DbContext.Remove(legacy);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildSut().Extract(document, CancellationToken.None);

        (await DbContext.Set<CommonStock>().CountAsync()).Should().Be(0);
        (await DbContext.Set<EquityIssuerTickerEvidence>().SingleAsync())
            .EquityIssuerId.Should()
            .Be(stock.Id);
        var registration = await DbContext.Set<IssuerSecurityRegistration>().SingleAsync();
        registration.Title.Should().Be("Class A Common Stock");
        registration.EquityIssuerId.Should().Be(stock.Id);
        var security = await DbContext
            .Set<EquitySecurity>()
            .SingleAsync(row => row.EquityIssuerId == stock.Id);
        security.RegistrationType.Should().Be(ListedSecurityType.CommonShares);
        security.RegistrationTitle.Should().Be(registration.Title);
    }

    private XbrlFactExtractionService BuildSut()
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), DbContext),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(DbContext)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIssuerTickerEvidenceRepository),
                new EquityIssuerTickerEvidenceRepository(DbContext)
            ),
            (
                typeof(IssuerSecurityRegistrationRepository),
                new IssuerSecurityRegistrationRepository(DbContext)
            )
        );
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>()
        );
    }

    private EquityIssuer SeedStock(string ticker, string cik = null)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Corp.",
            Cik: cik ?? ticker
        );
        DbContext.Add(stock);
        return stock;
    }

    private async Task<EquityIssuer> ReloadStock(EquityIssuer stock)
    {
        return await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .FirstAsync(s => s.Id == stock.Id, CancellationToken.None);
    }

    private async Task<Document> SeedDocument(
        EquityIssuer stock,
        string envelope,
        string accession,
        DateOnly reportingDate,
        DocumentType type = null
    )
    {
        var compressed = GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));
        var xbrlFile = new File
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
            Size = compressed.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
        };
        var contentFile = new File
        {
            Name = "primary-doc",
            Extension = "txt",
            ContentType = "text/plain",
            Size = 1,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
        };

        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = contentFile,
            DocumentType = type ?? DocumentType.TenQ,
            ReportingDate = reportingDate,
            ReportingForDate = reportingDate.AddMonths(-1),
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = xbrlFile,
            XbrlUncompressedSize = envelope.Length,
        };

        DbContext.Add(document);
        await DbContext.SaveChangesAsync(CancellationToken.None);
        return document;
    }

    // A combined filing's cover: every row's context names the filer CIK on a class axis, and a
    // co-registrant's row adds its legal-entity member.
    private static string CombinedCoverEnvelope(
        string filerCik,
        params (string Context, string Title, string Symbol, string LegalEntity)[] listings
    )
    {
        var contexts = string.Concat(
            listings.Select(l =>
                $"<xbrli:context id=\"{l.Context}\"><xbrli:entity>"
                + $"<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{filerCik}</xbrli:identifier><xbrli:segment>"
                + $"<xbrldi:explicitMember dimension=\"us-gaap:StatementClassOfStockAxis\">soho:{l.Context}Member</xbrldi:explicitMember>"
                + (
                    l.LegalEntity == null
                        ? ""
                        : $"<xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">{l.LegalEntity}</xbrldi:explicitMember>"
                )
                + "</xbrli:segment></xbrli:entity><xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate>"
                + "<xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>"
            )
        );
        var body = string.Concat(
            listings.Select(l =>
                $"<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"{l.Context}\">{l.Title}</ix:nonNumeric>"
                + $"<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"{l.Context}\">{l.Symbol}</ix:nonNumeric>"
            )
        );
        return "<html xmlns=\"http://www.w3.org/1999/xhtml\" "
            + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
            + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
            + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\">"
            + "<body><ix:header><ix:resources>"
            + contexts
            + "</ix:resources></ix:header>"
            + body
            + "</body></html>";
    }

    // A minimal inline envelope whose only iXBRL content is the cover's 12(b)
    // rows — one context per registered security.
    private static string CoverEnvelope(
        params (string Context, string Title, string Symbol, string Exchange)[] listings
    )
    {
        var body = string.Concat(
            listings.Select(l =>
                $"<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"{l.Context}\">{l.Title}</ix:nonNumeric>"
                + $"<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"{l.Context}\">{l.Symbol}</ix:nonNumeric>"
                + $"<ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"{l.Context}\">{l.Exchange}</ix:nonNumeric>"
            )
        );
        return "<html xmlns=\"http://www.w3.org/1999/xhtml\" "
            + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
            + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\">"
            + "<body>"
            + body
            + "</body></html>";
    }
}
