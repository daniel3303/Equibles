using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public partial class ArchivedReportExtractionTests
{
    [Fact]
    public async Task ExtractArchived_InlineCoverWithRegistrationsAndFileNumber_LeavesLiveCoverTablesAndRearmsUntouched()
    {
        var issuer = await SeedIssuer(active: true);
        var live = await SeedDocument(issuer, DocumentType.TenK, YearEnd, null, [YearRevenue]);
        live.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        var liveRegistration = new IssuerSecurityRegistration
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = "LIVE",
            Title = "Common",
            AccessionNumber = live.AccessionNumber,
            FiledDate = live.ReportingDate,
            FullTitleDocumentId = live.Id,
            FullTitleXbrlContentId = live.XbrlContentId,
        };
        var liveEvidence = new EquityIssuerTickerEvidence
        {
            EquityIssuerId = issuer.Id,
            Ticker = "LIVE",
            FiledDate = live.ReportingDate,
            SourceDocumentId = live.Id,
            AccessionNumber = live.AccessionNumber,
        };
        var liveCoverEvidence = new IssuerCoverEvidence
        {
            EquityIssuerId = issuer.Id,
            DocumentId = live.Id,
            XbrlContentId = live.XbrlContentId!.Value,
            AccessionNumber = live.AccessionNumber,
            Form = live.DocumentType,
            FiledDate = live.ReportingDate,
            ReaderVersion = CoverEvidenceWriter.ReaderVersion,
        };
        DbContext.AddRange(liveRegistration, liveEvidence, liveCoverEvidence);
        await DbContext.SaveChangesAsync();

        var coverInline = InlineWithCover(issuer.Cik, YearRevenue);
        var archived = await SeedArchivedRaw(
            issuer,
            DocumentType.TenK,
            YearEnd,
            XbrlType.InlineIxbrl,
            coverInline
        );

        var persisted = await FullService().ExtractArchived(archived, CancellationToken.None);

        persisted.Should().Be(1);
        (await Facts()).Should().ContainSingle().Which.DocumentId.Should().Be(archived.Id);
        (await DbContext.Set<IssuerSecurityRegistration>().AsNoTracking().ToListAsync())
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new
                {
                    liveRegistration.Id,
                    TradingSymbol = "LIVE",
                    FullTitleDocumentId = (Guid?)live.Id,
                    FullTitleXbrlContentId = live.XbrlContentId,
                }
            );
        (await DbContext.Set<EquityIssuerTickerEvidence>().AsNoTracking().ToListAsync())
            .Should()
            .ContainSingle()
            .Which.SourceDocumentId.Should()
            .Be(live.Id);
        (await DbContext.Set<IssuerCoverEvidence>().AsNoTracking().ToListAsync())
            .Should()
            .ContainSingle()
            .Which.DocumentId.Should()
            .Be(live.Id);
        (await DbContext.Set<IssuerCoverStatement>().AsNoTracking().CountAsync()).Should().Be(0);
        (await DbContext.Set<IssuerCoverNameChange>().AsNoTracking().CountAsync()).Should().Be(0);
        (await Stored(live)).XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
    }

    [Theory]
    [InlineData("not captured")]
    [InlineData("missing content")]
    public async Task ExtractArchived_MissingCaptureOrContent_ThrowsBeforeAnyLiveWrite(string cause)
    {
        var issuer = await SeedIssuer();
        var archived = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        var captureId = archived.XbrlContentId!.Value;
        var registration = new IssuerSecurityRegistration
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = "MISS",
            Title = "Common",
            AccessionNumber = archived.AccessionNumber,
            FiledDate = archived.ReportingDate,
            FullTitleDocumentId = archived.Id,
            FullTitleXbrlContentId = captureId,
        };
        var coverEvidence = new IssuerCoverEvidence
        {
            EquityIssuerId = issuer.Id,
            DocumentId = archived.Id,
            XbrlContentId = captureId,
            AccessionNumber = archived.AccessionNumber,
            Form = archived.DocumentType,
            FiledDate = archived.ReportingDate,
            ReaderVersion = CoverEvidenceWriter.ReaderVersion,
        };
        DbContext.AddRange(registration, coverEvidence);
        await DbContext.SaveChangesAsync();

        if (cause == "not captured")
            archived.XbrlStatus = XbrlCaptureStatus.NotPresent;
        else
            archived.XbrlContent = null;
        await DbContext.SaveChangesAsync();

        var act = () => FullService().ExtractArchived(archived, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var storedReg = await DbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .SingleAsync();
        storedReg.FullTitleDocumentId.Should().Be(archived.Id);
        storedReg.FullTitleXbrlContentId.Should().Be(captureId);
        (await DbContext.Set<IssuerCoverEvidence>().AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("declared oversized")]
    [InlineData("actual oversized")]
    public async Task ExtractArchived_StandaloneAndOversized_LeavesTitleProofAndCoverEvidenceUntouched(
        string kind
    )
    {
        var issuer = await SeedIssuer();
        var archived = kind switch
        {
            "standalone" => await SeedArchivedRaw(
                issuer,
                DocumentType.TenK,
                YearEnd,
                XbrlType.StandaloneXbrl,
                StandaloneEnvelope(issuer.Cik, YearRevenue)
            ),
            _ => await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue),
        };
        var captureId = archived.XbrlContentId!.Value;
        var registration = new IssuerSecurityRegistration
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = "SKIP",
            Title = "Common",
            AccessionNumber = archived.AccessionNumber,
            FiledDate = archived.ReportingDate,
            FullTitleDocumentId = archived.Id,
            FullTitleXbrlContentId = captureId,
        };
        var coverEvidence = new IssuerCoverEvidence
        {
            EquityIssuerId = issuer.Id,
            DocumentId = archived.Id,
            XbrlContentId = captureId,
            AccessionNumber = archived.AccessionNumber,
            Form = archived.DocumentType,
            FiledDate = archived.ReportingDate,
            ReaderVersion = CoverEvidenceWriter.ReaderVersion,
        };
        DbContext.AddRange(registration, coverEvidence);
        if (kind == "declared oversized")
            archived.XbrlUncompressedSize = XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;
        else if (kind == "actual oversized")
            archived.XbrlContent.FileContent.Bytes = GzipCompressor.Compress(
                new byte[XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1]
            );
        await DbContext.SaveChangesAsync();

        var persisted = await FullService().ExtractArchived(archived, CancellationToken.None);

        persisted.Should().Be(kind == "standalone" ? 1 : 0);
        var storedReg = await DbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .SingleAsync();
        storedReg.FullTitleDocumentId.Should().Be(archived.Id);
        storedReg.FullTitleXbrlContentId.Should().Be(captureId);
        (await DbContext.Set<IssuerCoverEvidence>().AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BareCommonTitle_ArchivedDocumentStamped29_CannotProveLiveTitle()
    {
        var issuer = await SeedIssuer("0000001811", active: true);
        var security = issuer.Presentation.Listing.Security;
        security.RegistrationType = ListedSecurityType.Other;
        security.RegistrationTitle = "Common";
        var archived = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        archived.XbrlFactsVersion = BareCommonTitle.ReadInFullVersion;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = issuer.Presentation.Listing.Ticker,
                Title = "Common",
                AccessionNumber = archived.AccessionNumber,
                FiledDate = archived.ReportingDate,
                FullTitleDocumentId = archived.Id,
                FullTitleXbrlContentId = archived.XbrlContentId,
            }
        );
        await DbContext.SaveChangesAsync();

        (
            await new IssuerSecurityRegistrationRepository(DbContext)
                .GetCommonTitlesReadInFull()
                .AnyAsync()
        )
            .Should()
            .BeFalse();
        (await BareCommonTitle.MatchSecurities(DbContext, [issuer.Id], CancellationToken.None))
            .Should()
            .BeEmpty();
        (await RegistrationTypeRestamp.Apply(DbContext)).Should().Be(0);
        (await DbContext.Set<EquitySecurity>().AsNoTracking().SingleAsync(s => s.Id == security.Id))
            .RegistrationType.Should()
            .Be(ListedSecurityType.Other);
    }

    [Fact]
    public async Task BareCommonTitle_ArchivedOlderCopyCannotVeto_WhileOlderLiveCopyStillVetoes()
    {
        var issuer = await SeedIssuer("0000001812", active: true);
        var security = issuer.Presentation.Listing.Security;
        security.RegistrationType = ListedSecurityType.Other;
        security.RegistrationTitle = "Common";
        var live = await SeedDocument(issuer, DocumentType.TenK, YearEnd, null, [YearRevenue]);
        live.XbrlFactsVersion = BareCommonTitle.ReadInFullVersion;
        DbContext.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = issuer.Presentation.Listing.Ticker,
                Title = "Common",
                AccessionNumber = live.AccessionNumber,
                FiledDate = live.ReportingDate,
                FullTitleDocumentId = live.Id,
                FullTitleXbrlContentId = live.XbrlContentId,
            }
        );
        var archivedCopy = await SeedDocument(
            issuer,
            DocumentType.TenK,
            YearEnd,
            null,
            [YearRevenue]
        );
        archivedCopy.AccessionNumber = live.AccessionNumber;
        archivedCopy.XbrlFactsVersion = BareCommonTitle.ReadInFullVersion - 1;
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = archivedCopy.Id,
                AccessionNumber = archivedCopy.AccessionNumber,
                FilingDate = archivedCopy.ReportingDate,
                Form = archivedCopy.DocumentType.DisplayName,
                FilerCik = issuer.Cik.TrimStart('0'),
            }
        );
        await DbContext.SaveChangesAsync();

        var repo = new IssuerSecurityRegistrationRepository(DbContext);
        (await repo.GetCommonTitlesReadInFull().AnyAsync()).Should().BeTrue();
        var matches = await BareCommonTitle.MatchSecurities(
            DbContext,
            [issuer.Id],
            CancellationToken.None
        );
        matches[(issuer.Id, security.Id)].Should().Be(BareCommonTitleMatch.Active);

        // Now add an older LIVE captured copy of the same accession: it must still veto the title.
        var olderLiveCopy = await SeedDocument(
            issuer,
            DocumentType.TenK,
            YearEnd,
            null,
            [YearRevenue]
        );
        olderLiveCopy.AccessionNumber = live.AccessionNumber;
        olderLiveCopy.XbrlFactsVersion = BareCommonTitle.ReadInFullVersion - 1;
        await DbContext.SaveChangesAsync();

        (await repo.GetCommonTitlesReadInFull().AnyAsync()).Should().BeFalse();
        (await BareCommonTitle.MatchSecurities(DbContext, [issuer.Id], CancellationToken.None))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task PersistCoverListings_ArchivedDocument_IsRejectedByCoverWriteGuard()
    {
        var issuer = await SeedIssuer("0000001813", active: true);
        var security = issuer.Presentation.Listing.Security;
        security.RegistrationType = ListedSecurityType.Other;
        var archived = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        await DbContext.SaveChangesAsync();

        await FullService()
            .PersistCoverListings(
                archived,
                [
                    new ParsedSecurityListing
                    {
                        Title = "Common",
                        TradingSymbol = issuer.Presentation.Listing.Ticker,
                        ExchangeName = "NYSE",
                    },
                ],
                new CoverRegistrantSet(),
                CancellationToken.None
            );

        (await DbContext.Set<IssuerSecurityRegistration>().AsNoTracking().AnyAsync())
            .Should()
            .BeFalse();
        (await DbContext.Set<EquityIssuerTickerEvidence>().AsNoTracking().AnyAsync())
            .Should()
            .BeFalse();
        (await DbContext.Set<EquitySecurity>().AsNoTracking().SingleAsync(s => s.Id == security.Id))
            .RegistrationType.Should()
            .Be(ListedSecurityType.Other);
    }

    [Fact]
    public async Task PersistCoverListings_RearmOtherStatements_NeverResetsArchivedTargetWhileStillRearmingLive()
    {
        var issuer = await SeedIssuer("0000001814", active: true);
        var liveNewer = await SeedDocument(issuer, DocumentType.TenK, YearEnd, null, [YearRevenue]);
        var liveOlder = await SeedDocument(
            issuer,
            DocumentType.TenK,
            YearEnd.AddYears(-1),
            null,
            [YearRevenue]
        );
        var archivedOlder = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd.AddYears(-2),
            YearRevenue
        );
        liveNewer.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        liveOlder.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        liveOlder.XbrlFactsAttempts = 2;
        archivedOlder.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        archivedOlder.XbrlFactsAttempts = 2;
        DbContext.AddRange(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "OLD",
                Title = "Common",
                AccessionNumber = liveNewer.AccessionNumber,
                FiledDate = liveNewer.ReportingDate,
                FullTitleDocumentId = liveNewer.Id,
                FullTitleXbrlContentId = liveNewer.XbrlContentId,
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "OLD",
                FiledDate = liveNewer.ReportingDate,
                SourceDocumentId = liveNewer.Id,
                AccessionNumber = liveNewer.AccessionNumber,
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "OLD",
                FiledDate = liveOlder.ReportingDate,
                SourceDocumentId = liveOlder.Id,
                AccessionNumber = liveOlder.AccessionNumber,
            },
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = issuer.Id,
                Ticker = "OLD",
                FiledDate = archivedOlder.ReportingDate,
                SourceDocumentId = archivedOlder.Id,
                AccessionNumber = archivedOlder.AccessionNumber,
            }
        );
        await DbContext.SaveChangesAsync();

        await FullService()
            .PersistCoverListings(
                liveNewer,
                [
                    new ParsedSecurityListing
                    {
                        Title = "6.5% Notes due 2030",
                        TradingSymbol = "NEWN",
                        ExchangeName = "NYSE",
                    },
                ],
                new CoverRegistrantSet(),
                CancellationToken.None
            );

        var reloadedLiveOlder = await Stored(liveOlder);
        reloadedLiveOlder
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CoverRestatementVersion);
        reloadedLiveOlder.XbrlFactsAttempts.Should().Be(0);

        var reloadedArchivedOlder = await Stored(archivedOlder);
        reloadedArchivedOlder
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
        reloadedArchivedOlder.XbrlFactsAttempts.Should().Be(2);
    }

    [Theory]
    [InlineData(27)]
    [InlineData(28)]
    public async Task SelectDue_ExhaustedAt27Or28_DoesNotRenewAttempts(int attemptVersion)
    {
        var issuer = await SeedIssuer();
        var broken = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        broken.XbrlType = XbrlType.JsonXbrl;
        broken.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        broken.XbrlFactsAttemptVersion = attemptVersion;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().BeEmpty();
        await Sweep(allowance: 5);

        var stored = await Stored(broken);
        stored.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        stored.XbrlFactsAttemptVersion.Should().Be(attemptVersion);
        (await DbContext.Set<Equibles.Errors.Data.Models.Error>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(27)]
    [InlineData(28)]
    public async Task DoWork_PartiallySpentAt27Or28_SpendsFinalAttemptWithoutResettingAndExpires(
        int attemptVersion
    )
    {
        var issuer = await SeedIssuer();
        var broken = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        broken.XbrlType = XbrlType.JsonXbrl;
        broken.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts - 1;
        broken.XbrlFactsAttemptVersion = attemptVersion;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().Equal(broken.Id);
        await Sweep(allowance: 1);

        var stored = await Stored(broken);
        stored.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        stored.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_ExhaustedBelow27_GrantsOneFreshAllowanceAndExpiresAtFive()
    {
        var issuer = await SeedIssuer();
        var broken = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        broken.XbrlType = XbrlType.JsonXbrl;
        broken.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        broken.XbrlFactsAttemptVersion = 26;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().Equal(broken.Id);
        await Sweep(allowance: 1);

        var afterFirst = await Stored(broken);
        afterFirst.XbrlFactsAttempts.Should().Be(1);
        afterFirst.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Due()).Should().Equal(broken.Id);

        for (var i = 1; i < Document.MaxXbrlFactsAttempts; i++)
            await Sweep(allowance: 1);

        var exhausted = await Stored(broken);
        exhausted.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        exhausted.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        (await Due()).Should().BeEmpty();
    }

    [Fact]
    public async Task DoWork_AlreadyStampedAboveCurrentVersion_DoesNotDowngradeVersionOrAttemptVersion()
    {
        var issuer = await SeedIssuer();
        var futureVersion = XbrlFactExtractionService.CurrentVersion + 1;
        var failing = await SeedArchived(
            issuer,
            DocumentType.TenK,
            YearEnd.AddYears(1),
            YearRevenue
        );
        failing.XbrlType = XbrlType.JsonXbrl;
        failing.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts - 1;
        failing.XbrlFactsAttemptVersion = futureVersion;

        var succeeding = await SeedArchived(issuer, DocumentType.TenK, YearEnd, YearRevenue);
        succeeding.XbrlFactsVersion = futureVersion;
        succeeding.XbrlFactsAttemptVersion = futureVersion;
        succeeding.XbrlCalendarEvidenceFingerprint = "stale";
        await DbContext.SaveChangesAsync();

        await Sweep(allowance: 5);

        var storedFailing = await Stored(failing);
        storedFailing.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        storedFailing.XbrlFactsAttemptVersion.Should().Be(futureVersion);

        var storedSucceeding = await Stored(succeeding);
        storedSucceeding.XbrlFactsVersion.Should().Be(futureVersion);
        storedSucceeding.XbrlFactsAttemptVersion.Should().Be(futureVersion);
        storedSucceeding.XbrlFactsAttempts.Should().Be(0);
    }

    private XbrlFactExtractionService FullService()
    {
        var scopes = CreateFreshScopeFactory();
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return new XbrlFactExtractionService(
            scopes,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>(),
            new FiscalCalendarEvidenceReader(scopes, files, new InlineXbrlParser())
        );
    }

    private IServiceScopeFactory CreateFreshScopeFactory()
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        factory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = Fixture.CreateDbContext();
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                provider
                    .GetService(typeof(FinancialConceptRepository))
                    .Returns(new FinancialConceptRepository(ctx));
                provider
                    .GetService(typeof(IssuerSecurityRegistrationRepository))
                    .Returns(new IssuerSecurityRegistrationRepository(ctx));
                provider
                    .GetService(typeof(EquityIssuerTickerEvidenceRepository))
                    .Returns(new EquityIssuerTickerEvidenceRepository(ctx));
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(ctx));
                provider
                    .GetService(typeof(SecTickerDirectoryObservationRepository))
                    .Returns(new SecTickerDirectoryObservationRepository(ctx));
                provider
                    .GetService(typeof(IssuerCoverStatementRepository))
                    .Returns(new IssuerCoverStatementRepository(ctx));
                provider
                    .GetService(typeof(IssuerCoverNameChangeRepository))
                    .Returns(new IssuerCoverNameChangeRepository(ctx));
                provider
                    .GetService(typeof(DocumentRepository))
                    .Returns(new DocumentRepository(ctx));

                var scope = Substitute.For<IServiceScope, IAsyncDisposable>();
                scope.ServiceProvider.Returns(provider);
                scope.When(s => s.Dispose()).Do(_ => ctx.Dispose());
                ((IAsyncDisposable)scope).DisposeAsync().Returns(_ => ctx.DisposeAsync());
                return scope;
            });
        return factory;
    }

    private async Task<Document> SeedArchivedRaw(
        EquityIssuer issuer,
        DocumentType form,
        DateOnly periodEnd,
        XbrlType xbrlType,
        string envelope
    )
    {
        var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = NewFile("txt", [0x20]),
            DocumentType = form,
            ReportingForDate = periodEnd,
            ReportingDate = periodEnd.AddDays(40),
            AccessionNumber = $"{issuer.Cik}-12-{++_filings:D6}",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = xbrlType,
            XbrlContent = NewFile("gz", compressed),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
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

    private static string InlineWithCover(string cik, ReportedFact fact) =>
        $"""
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
            xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
            xmlns:dei="http://xbrl.sec.gov/dei/2025" xmlns:us-gaap="http://fasb.org/us-gaap/2012"><body>
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            <xbrli:context id="c0"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">{cik}</xbrli:identifier></xbrli:entity>
            <xbrli:period><xbrli:startDate>{fact.Start:yyyy-MM-dd}</xbrli:startDate><xbrli:endDate>{fact.End:yyyy-MM-dd}</xbrli:endDate></xbrli:period></xbrli:context>
            <ix:nonFraction name="{fact.Name}" contextRef="c0" unitRef="usd" decimals="0">{fact.Value}</ix:nonFraction>
            <ix:nonNumeric name="dei:Security12bTitle" contextRef="c0">Common</ix:nonNumeric>
            <ix:nonNumeric name="dei:TradingSymbol" contextRef="c0">ARCH</ix:nonNumeric>
            <ix:nonNumeric name="dei:SecurityExchangeName" contextRef="c0">NYSE</ix:nonNumeric>
            <ix:nonNumeric name="dei:EntityFileNumber" contextRef="c0">001-99999</ix:nonNumeric>
            <ix:nonNumeric name="dei:EntityShellCompany" contextRef="c0">true</ix:nonNumeric>
            </body></html>
            """;

    private static string StandaloneEnvelope(string cik, ReportedFact fact) =>
        $"""
            <XBRL><xbrli:xbrl xmlns:xbrli="http://www.xbrl.org/2003/instance"
            xmlns:iso4217="http://www.xbrl.org/2003/iso4217" xmlns:us-gaap="http://fasb.org/us-gaap/2012">
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            <xbrli:context id="c0"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">{cik}</xbrli:identifier></xbrli:entity>
            <xbrli:period><xbrli:startDate>{fact.Start:yyyy-MM-dd}</xbrli:startDate><xbrli:endDate>{fact.End:yyyy-MM-dd}</xbrli:endDate></xbrli:period></xbrli:context>
            <us-gaap:Revenues contextRef="c0" unitRef="usd" decimals="0">{fact.Value}</us-gaap:Revenues>
            </xbrli:xbrl></XBRL>
            """;
}
