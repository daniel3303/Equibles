using System.Data.Common;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins how each copy of a combined filing persists its cover 12(b) rows: the recorded covers in
/// TestAssets/Sec/CombinedCovers settle one owner per row, a copy withdraws what it wrote under an
/// earlier attribution, and the rows left do not depend on the order the copies are read in.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class XbrlFactExtractionServiceCombinedCoverTests : ParadeDbMcpTestBase
{
    private const string PartnershipEightK = "0001193125-26-079386";
    private const string ReitTenK = "0001193125-26-157013";
    private static readonly DateOnly PartnershipEightKFiled = new(2026, 2, 27);
    private static readonly DateOnly ReitTenKFiled = new(2026, 4, 15);

    public XbrlFactExtractionServiceCombinedCoverTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistCoverListings_RecordedSotherlyCovers_LeaveThePreferredsWithTheReitOnly(
        bool reversed
    )
    {
        // The 8-K names the partnership as filer CIK and the 10-K names the REIT: mirror images. Before
        // the fix the partnership's 8-K copy held the REIT's three preferreds.
        EquityIssuer reit = SeedStock("SOHON", "1301236");
        EquityIssuer partnership = SeedStock("SOHOB", "1313536");
        var eightK = ParseFixture("sotherly-8k-2026-02-27.htm.gz");
        var tenK = ParseFixture("sotherly-10k-2025.htm.gz");
        var reads = new List<(Document Document, InlineXbrlParseResult Cover)>
        {
            (
                await SeedDocument(
                    reit,
                    PartnershipEightK,
                    PartnershipEightKFiled,
                    DocumentType.EightK
                ),
                eightK
            ),
            (
                await SeedDocument(
                    partnership,
                    PartnershipEightK,
                    PartnershipEightKFiled,
                    DocumentType.EightK
                ),
                eightK
            ),
            (await SeedDocument(reit, ReitTenK, ReitTenKFiled, DocumentType.TenK), tenK),
            (await SeedDocument(partnership, ReitTenK, ReitTenKFiled, DocumentType.TenK), tenK),
        };
        await SeedStaleRows(partnership, reads[1].Document, "SOHOB", "SOHON", "SOHOO");
        if (reversed)
            reads.Reverse();

        var sut = BuildSut();
        foreach (var (document, cover) in reads)
            await Persist(sut, document, cover);

        var registrations = await DbContext
            .Set<IssuerSecurityRegistration>()
            .OrderBy(row => row.TradingSymbol)
            .Select(row => new
            {
                row.EquityIssuerId,
                row.TradingSymbol,
                row.AccessionNumber,
            })
            .ToListAsync(CancellationToken.None);
        registrations
            .Should()
            .Equal(
                new
                {
                    EquityIssuerId = reit.Id,
                    TradingSymbol = "SOHOB",
                    AccessionNumber = ReitTenK,
                },
                new
                {
                    EquityIssuerId = reit.Id,
                    TradingSymbol = "SOHON",
                    AccessionNumber = ReitTenK,
                },
                new
                {
                    EquityIssuerId = reit.Id,
                    TradingSymbol = "SOHOO",
                    AccessionNumber = ReitTenK,
                }
            );
        (
            await DbContext
                .Set<EquityIssuerTickerEvidence>()
                .Where(row => row.EquityIssuerId == partnership.Id)
                .CountAsync(CancellationToken.None)
        )
            .Should()
            .Be(0);
    }

    [Fact]
    public async Task PersistCoverListings_RecordedUtilityEightK_GivesTheParentsSymbolsByTheDirectory()
    {
        EquityIssuer parent = SeedStock("SRE", "1032208");
        EquityIssuer utility = SeedStock("SOCAL", "92108");
        SeedDirectory(("1032208", "SRE"), ("1032208", "SREA"));
        const string Accession = "0001193125-26-361126";
        var filed = new DateOnly(2026, 8, 21);
        var utilityCopy = await SeedDocument(utility, Accession, filed, DocumentType.EightK);
        var parentCopy = await SeedDocument(parent, Accession, filed, DocumentType.EightK);
        await SeedStaleRows(utility, utilityCopy, "SRE", "SREA");
        var cover = ParseFixture("sempra-8k-2026-08-21.htm.gz");

        var sut = BuildSut();
        await Persist(sut, utilityCopy, cover);
        await Persist(sut, parentCopy, cover);

        var registrations = await DbContext
            .Set<IssuerSecurityRegistration>()
            .OrderBy(row => row.TradingSymbol)
            .Select(row => new { row.EquityIssuerId, row.TradingSymbol })
            .ToListAsync(CancellationToken.None);
        registrations
            .Should()
            .Equal(
                new { EquityIssuerId = parent.Id, TradingSymbol = "SRE" },
                new { EquityIssuerId = parent.Id, TradingSymbol = "SREA" }
            );
    }

    [Fact]
    public async Task Extract_CombinedFilingCopies_GiveTheFilersRowsOnlyToTheFiler()
    {
        // The REIT files the 10-Q; the partnership is a co-registrant the cover names by CIK, and its
        // notes carry its member. The partnership's copy still holds the REIT's preferred from before.
        EquityIssuer reit = SeedStock("SOHON", "1301236");
        EquityIssuer partnership = SeedStock("SOHOB", "1313536");
        var envelope = CombinedCoverEnvelope(
            "0001301236",
            [("soho:SotherlyHotelsLpMember", "0001313536")],
            ("Pref", "8.0% Series B Preferred Stock", "SOHOB", null),
            ("Notes", "7.0% Notes due 2030", "SOHOL", "soho:SotherlyHotelsLpMember")
        );
        const string Accession = "0001193125-26-157013";
        var reitCopy = await SeedDocument(
            reit,
            Accession,
            ReitTenKFiled,
            DocumentType.TenQ,
            envelope
        );
        var partnershipCopy = await SeedDocument(
            partnership,
            Accession,
            ReitTenKFiled,
            DocumentType.TenQ,
            envelope
        );
        await SeedStaleRows(partnership, partnershipCopy, "SOHOB");

        var sut = BuildSut();
        await sut.Extract(reitCopy, CancellationToken.None);
        await sut.Extract(partnershipCopy, CancellationToken.None);

        var registrations = await DbContext
            .Set<IssuerSecurityRegistration>()
            .OrderBy(row => row.TradingSymbol)
            .Select(row => new { row.EquityIssuerId, row.TradingSymbol })
            .ToListAsync(CancellationToken.None);
        registrations
            .Should()
            .Equal(
                new { EquityIssuerId = reit.Id, TradingSymbol = "SOHOB" },
                new { EquityIssuerId = partnership.Id, TradingSymbol = "SOHOL" }
            );
        var evidence = await DbContext
            .Set<EquityIssuerTickerEvidence>()
            .OrderBy(row => row.Ticker)
            .Select(row => new { row.EquityIssuerId, row.Ticker })
            .ToListAsync(CancellationToken.None);
        evidence
            .Should()
            .Equal(
                new { EquityIssuerId = reit.Id, Ticker = "SOHOB" },
                new { EquityIssuerId = partnership.Id, Ticker = "SOHOL" }
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistCoverListings_WithdrawnNewestStatement_HandsTheRowToTheOlderOne(
        bool eightKFirst
    )
    {
        // The REIT's 8-K copy wrote SOHO under the old attribution; the 8-K's filer CIK is the
        // partnership, so the row is open and now goes to no one. The older 10-Q still states it.
        EquityIssuer reit = SeedStock("SOHO", "1301236");
        var tenQ = await SeedDocument(
            reit,
            "0001193125-25-250001",
            new DateOnly(2025, 11, 10),
            DocumentType.TenQ,
            CombinedCoverEnvelope(
                "0001301236",
                [("soho:SotherlyHotelsLpMember", "0001313536")],
                ("Common", "Common Stock", "SOHO", null)
            )
        );
        var eightK = await SeedDocument(
            reit,
            "0001193125-26-019327",
            new DateOnly(2026, 1, 22),
            DocumentType.EightK,
            CombinedCoverEnvelope(
                "0001313536",
                [("soho:SotherlyHotelsIncMember", "0001301236")],
                ("Common", "Common Stock", "SOHO", null)
            )
        );
        await SeedStaleRows(reit, eightK, "SOHO");
        DbContext.Add(Evidence(reit, tenQ, "SOHO"));
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var sut = BuildSut();
        foreach (var document in eightKFirst ? new[] { eightK, tenQ } : [tenQ, eightK])
            await Read(sut, document);
        // The worker rereads whatever was sent back below its floor.
        foreach (
            var document in await DbContext
                .Set<Document>()
                .Where(row =>
                    row.XbrlFactsVersion == XbrlFactExtractionService.CoverRestatementVersion
                )
                .ToListAsync(CancellationToken.None)
        )
            await Read(sut, document);

        var row = await DbContext
            .Set<IssuerSecurityRegistration>()
            .SingleAsync(CancellationToken.None);
        row.TradingSymbol.Should().Be("SOHO");
        row.AccessionNumber.Should().Be(tenQ.AccessionNumber);
        row.FiledDate.Should().Be(new DateOnly(2025, 11, 10));
    }

    [Fact]
    public async Task PersistCoverListings_StopBetweenWithdrawalAndRearm_LosesNoRow()
    {
        // A stop (a deploy, a dropped connection) while the REIT's 8-K copy withdraws SOHO must
        // leave the row where it was. Saved alone, the withdrawal left the retry nothing to
        // withdraw, so the 10-Q that states SOHO, already read at the current version, was never
        // sent back and the row was gone for good. The stop fails the write that sends the 10-Q
        // back: with one save that is the whole batch, and with the old two saves it fell between
        // them, which is the order this test catches.
        EquityIssuer reit = SeedStock("SOHO", "1301236");
        var tenQ = await SeedDocument(
            reit,
            "0001193125-25-250001",
            new DateOnly(2025, 11, 10),
            DocumentType.TenQ,
            CombinedCoverEnvelope(
                "0001301236",
                [("soho:SotherlyHotelsLpMember", "0001313536")],
                ("Common", "Common Stock", "SOHO", null)
            )
        );
        var eightKEnvelope = CombinedCoverEnvelope(
            "0001313536",
            [("soho:SotherlyHotelsIncMember", "0001301236")],
            ("Common", "Common Stock", "SOHO", null)
        );
        var eightK = await SeedDocument(
            reit,
            "0001193125-26-019327",
            new DateOnly(2026, 1, 22),
            DocumentType.EightK,
            eightKEnvelope
        );
        await SeedStaleRows(reit, eightK, "SOHO");
        DbContext.Add(Evidence(reit, tenQ, "SOHO"));
        tenQ.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync(CancellationToken.None);

        await using (
            var stopping = Fixture.CreateDbContext(options =>
                options.AddInterceptors(new StopWhenAFilingIsSentBack())
            )
        )
        {
            var stopped = () =>
                Persist(
                    BuildSut(stopping),
                    eightK,
                    new InlineXbrlParser().ParseEnvelope(eightKEnvelope)
                );
            await stopped.Should().ThrowAsync<OperationCanceledException>();
        }
        await using (var verify = Fixture.CreateDbContext())
        {
            (await verify.Set<IssuerSecurityRegistration>().SingleAsync(CancellationToken.None))
                .AccessionNumber.Should()
                .Be(eightK.AccessionNumber);
            (await verify.Set<EquityIssuerTickerEvidence>().CountAsync(CancellationToken.None))
                .Should()
                .Be(2);
        }

        // The worker retries the 8-K, then rereads what the retry sent back.
        var sut = BuildSut();
        await Read(sut, eightK);
        foreach (
            var document in await DbContext
                .Set<Document>()
                .Where(row =>
                    row.XbrlFactsVersion == XbrlFactExtractionService.CoverRestatementVersion
                )
                .ToListAsync(CancellationToken.None)
        )
            await Read(sut, document);

        var row = await DbContext
            .Set<IssuerSecurityRegistration>()
            .SingleAsync(CancellationToken.None);
        row.AccessionNumber.Should().Be(tenQ.AccessionNumber);
    }

    // The parent's 10-Q names its subsidiary by file number only and lists the subsidiary's
    // preferred without a member; the directory lists that symbol under one holder. A third
    // registrant stores its own copy of the filing too. When only the subsidiary's own covers state
    // that file number, its CIK is the co-registrant's; when the third registrant's covers state it
    // too, the co-registrant's CIK stays unknown.
    [Theory]
    // The holder is the subsidiary: its copy alone keeps the row, mapped or not.
    [InlineData("102", 1, "SUBS", false)]
    [InlineData("102", 1, "SUBS", true)]
    [InlineData("102", 0, "SUBS", false)]
    [InlineData("102", 0, "SUBS", true)]
    // An unrelated company reuses the symbol: once the file number names the subsidiary, the
    // parent keeps its row through the periodic-report fallback; unmapped, no copy keeps it.
    [InlineData("999", 1, "PRNT", false)]
    [InlineData("999", 1, "PRNT", true)]
    [InlineData("999", 0, null, false)]
    [InlineData("999", 0, null, true)]
    [InlineData("999", 2, null, false)]
    [InlineData("999", 2, null, true)]
    [InlineData("999", 2, "PRNT", false, true)]
    [InlineData("999", 2, "PRNT", true, true)]
    public async Task Extract_CoRegistrantNamedByFileNumberOnly_FollowsTheIssuerStatingTheFileNumber(
        string holder,
        int issuersStatingTheFileNumber,
        string owner,
        bool subsidiaryFirst,
        bool otherCopyArchived = false
    )
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer other = SeedStock("OTHR", "0000000103");
        SeedDirectory((holder, "SUBSP"));
        foreach (var stating in new[] { subsidiary, other }.Take(issuersStatingTheFileNumber))
            await SeedFileNumberStatement(stating, "001-99990");
        var (parentCopy, subsidiaryCopy) = await SeedFileNumberOnlyCover(parent, subsidiary);
        var otherCopy = await SeedDocument(
            other,
            parentCopy.AccessionNumber,
            parentCopy.ReportingDate,
            DocumentType.TenQ,
            FileNumberOnlyCover
        );
        if (otherCopyArchived)
        {
            DbContext.Add(
                new SecArchiveDocument
                {
                    DocumentId = otherCopy.Id,
                    AccessionNumber = otherCopy.AccessionNumber,
                    FilingDate = otherCopy.ReportingDate,
                    Form = "10-Q",
                    FilerCik = "103",
                }
            );
            await DbContext.SaveChangesAsync();
        }

        var sut = BuildSut();
        foreach (
            var document in subsidiaryFirst
                ? new[] { subsidiaryCopy, parentCopy }
                : [parentCopy, subsidiaryCopy]
        )
            await sut.Extract(document, CancellationToken.None);

        var expected = owner switch
        {
            "SUBS" => new[] { subsidiary.Id },
            "PRNT" => new[] { parent.Id },
            _ => Array.Empty<Guid>(),
        };
        (await Owners("SUBSP")).Should().Equal(expected);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // The same cover, but the subsidiary files no periodic report of its own, so none of its own
    // statements names the file number, and the directory lists the preferred under the subsidiary.
    // An issuer that stores no copy of the filing misstates that file number on its own 10-K,
    // before both copies are read or between them. It is no registrant of the filing, so the number
    // stays unresolved and the subsidiary alone keeps the row in every order. Mapped to the
    // misstating issuer, the parent's copy took the row through the periodic-report fallback, beside
    // the subsidiary's copy when that was read first.
    [Theory]
    [InlineData("statement,parent,subsidiary")]
    [InlineData("statement,subsidiary,parent")]
    [InlineData("subsidiary,statement,parent")]
    [InlineData("parent,statement,subsidiary")]
    public async Task Extract_FileNumberMisstatedByAnIssuerOffTheFiling_LeavesTheRowWithItsHolder(
        string order
    )
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer misstating = SeedStock("MSST", "0000000104");
        SeedDirectory(("102", "SUBSP"));
        var (parentCopy, subsidiaryCopy) = await SeedFileNumberOnlyCover(parent, subsidiary);

        var sut = BuildSut();
        foreach (var step in order.Split(','))
        {
            if (step == "statement")
                await SeedFileNumberStatement(misstating, "001-99990");
            else
                await sut.Extract(
                    step == "parent" ? parentCopy : subsidiaryCopy,
                    CancellationToken.None
                );
        }

        (await Owners("SUBSP")).Should().Equal(subsidiary.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // The parent's 10-Q names its subsidiary by file number only and a trust by CIK. The subsidiary
    // files no periodic report of its own, but the trust's own 10-K states the subsidiary's number.
    // The trust is already one of the cover's registrants, so the number cannot be its own: it stays
    // unresolved, and the directory's holder, the subsidiary, keeps its preferred in both orders.
    // Resolved to the trust, the row went to the parent through the periodic-report fallback.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_FileNumberStatedByARegistrantTheCoverNamesByCik_StaysUnresolved(
        bool subsidiaryFirst
    )
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer trust = SeedStock("TRST", "0000000103");
        SeedDirectory(("102", "SUBSP"));
        await SeedFileNumberStatement(trust, "001-99990");
        var envelope = CombinedCoverEnvelope(
            "0000000101",
            [("x:SubsidiaryMember", null), ("x:TrustMember", "0000000103")],
            ("Common", "Common Stock", "PRNT", null),
            ("Preferred", "Series A Preferred Stock", "SUBSP", null)
        );
        var copies = await SeedCopies(envelope, parent, subsidiary, trust);

        var sut = BuildSut();
        foreach (var copy in subsidiaryFirst ? new[] { copies[1], copies[0] } : copies[..2])
            await Read(sut, copy);
        await Settle(sut);

        (await Owners("SUBSP")).Should().Equal(subsidiary.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // The parent's 10-Q names its subsidiary by file number only. A third company stores its own
    // copy of the filing but the cover does not name it, and the directory lists the preferred under
    // that company. The subsidiary's own 10-K states the number between the two copies' reads. Read
    // before, a copy takes the third company for possibly that co-registrant; read after, the third
    // company is another holder and the parent keeps its row through the periodic-report fallback.
    // The later copy sends the earlier one back, so the parent alone keeps the row in both orders,
    // where before the parent and the third company both kept it, or neither did.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_FileNumberResolvedBetweenCopies_SettlesOnOneOwner(bool thirdFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer third = SeedStock("THRD", "0000000105");
        SeedDirectory(("105", "SUBSP"));
        var copies = await SeedCopies(FileNumberOnlyCover, parent, subsidiary, third);

        var sut = BuildSut();
        await Read(sut, thirdFirst ? copies[2] : copies[0]);
        await SeedFileNumberStatement(subsidiary, "001-99990");
        await Read(sut, thirdFirst ? copies[0] : copies[2]);
        await Settle(sut);

        (await Owners("SUBSP")).Should().Equal(parent.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // The parent's 10-Q names its subsidiary by CIK and lists the subsidiary's preferred without a
    // member. Between the two copies' reads the directory moves the preferred from the subsidiary to
    // an unrelated company. Read before the move, a copy gives the row to the subsidiary; read after,
    // to the parent through the periodic-report fallback. The later copy sends the earlier one back,
    // so the parent alone keeps the row in both orders.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_DirectoryMovedBetweenCopies_SettlesOnOneOwner(bool subsidiaryFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        SeedDirectory(("102", "SUBSP"));
        var envelope = CombinedCoverEnvelope(
            "0000000101",
            [("x:SubsidiaryMember", "0000000102")],
            ("Common", "Common Stock", "PRNT", null),
            ("Preferred", "Series A Preferred Stock", "SUBSP", null)
        );
        var copies = await SeedCopies(envelope, parent, subsidiary);

        var sut = BuildSut();
        await Read(sut, subsidiaryFirst ? copies[1] : copies[0]);
        DbContext.Add(
            new SecTickerDirectoryObservation
            {
                Cik = "999",
                Ticker = "SUBSP",
                Exchange = "NYSE",
                FirstObservedOn = new DateOnly(2026, 12, 8),
                LastObservedOn = new DateOnly(2026, 12, 8),
            }
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);
        await Read(sut, subsidiaryFirst ? copies[0] : copies[1]);
        await Settle(sut);

        (await Owners("SUBSP")).Should().Equal(parent.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // A cover whose contexts name no usable CIK leaves every copy its member-less row, as before
    // contexts were read. The row is not open, so the re-arm sends no copy back over it, and each
    // copy is read once with every one keeping it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_EveryCopyKeepingTheRow_Settles(bool secondFirst)
    {
        EquityIssuer first = SeedStock("FRST", "0000000101");
        EquityIssuer second = SeedStock("SCND", "0000000102");
        var envelope = CombinedCoverEnvelope(
            "0000000000",
            [("x:SecondMember", "0000000102")],
            ("Common", "Common Stock", "SHRD", null)
        );
        var copies = await SeedCopies(envelope, first, second);

        var reads = await ReadAsTheWorker(secondFirst ? new[] { copies[1], copies[0] } : copies);

        reads.Should().Be(copies.Length);
        (await Owners("SHRD")).Should().BeEquivalentTo([first.Id, second.Id]);
    }

    // Two copies whose covers parse the preferred's row differently: the parent's names the
    // subsidiary on the row's member, the subsidiary's leaves the row member-less, and the directory
    // lists it under the parent, so each copy gives the row to the other. Only the copy where the
    // row is open sends the other back; the parent's copy, where the cover names the row's owner,
    // sends none, so the parent's copy goes back at most once and the copies settle. Which copy
    // should keep a row the copies' covers disagree on is out of scope here.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsTheWorker_CopiesParsingTheRowDifferently_Settle(bool parentFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        SeedDirectory(("101", "SUBSP"));
        string Cover(string legalEntity) =>
            CombinedCoverEnvelope(
                "0000000101",
                [("x:SubsidiaryMember", "0000000102")],
                ("Preferred", "Series A Preferred Stock", "SUBSP", legalEntity)
            );
        const string Accession = "0000000101-26-000030";
        var filed = new DateOnly(2026, 5, 8);
        var parentCopy = await SeedDocument(
            parent,
            Accession,
            filed,
            DocumentType.TenQ,
            Cover("x:SubsidiaryMember")
        );
        var subsidiaryCopy = await SeedDocument(
            subsidiary,
            Accession,
            filed,
            DocumentType.TenQ,
            Cover(null)
        );

        var reads = await ReadAsTheWorker(
            parentFirst
                ? new[] { parentCopy, subsidiaryCopy }
                : new[] { subsidiaryCopy, parentCopy }
        );

        reads.Should().Be(parentFirst ? 3 : 2);
    }

    // Invesco DB's 8-K names five funds by file number only; each fund stores its own copy, its own
    // 10-K states its number, and the directory lists its symbol under it (as read on 2026-12-07).
    // Every number resolves to its fund, so each fund alone keeps its own row whichever copy is read
    // first, and the five copies settle without sending one another back for ever.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_InvescoFundCopies_SettleOnOneOwnerPerFund(bool reversed)
    {
        (string Symbol, string Cik, string FileNumber)[] funds =
        [
            ("DBA", "0001383082", "001-33238"),
            ("DBB", "0001383084", "001-33236"),
            ("DBE", "0001383062", "001-33240"),
            ("DBO", "0001383058", "001-33242"),
            ("DBP", "0001383057", "001-33244"),
        ];
        var issuers = funds.Select(fund => SeedStock($"{fund.Symbol}F", fund.Cik)).ToArray();
        SeedDirectory(funds.Select(fund => (fund.Cik.TrimStart('0'), fund.Symbol)).ToArray());
        foreach (var (issuer, fund) in issuers.Zip(funds))
            await SeedFileNumberStatement(issuer, fund.FileNumber);
        var copies = new List<Document>();
        foreach (var issuer in issuers)
            copies.Add(
                await SeedDocument(
                    issuer,
                    "0001193125-26-427828",
                    new DateOnly(2026, 10, 21),
                    DocumentType.EightK,
                    FixtureEnvelope("invesco-db-8k-2026-10-21.htm.gz")
                )
            );
        if (reversed)
            copies.Reverse();

        var sut = BuildSut();
        foreach (var copy in copies)
            await Read(sut, copy);
        await Settle(sut);

        foreach (var (issuer, fund) in issuers.Zip(funds))
        {
            (await Owners(fund.Symbol)).Should().Equal(issuer.Id);
        }
    }

    // The parent's 10-Q names two subsidiaries by file number only, and the first subsidiary's own
    // covers state both numbers. One company is never two of a cover's registrants, so neither number
    // resolves, and the directory's holder of the second subsidiary's preferred keeps it in both
    // orders. Resolved, both numbers named the first subsidiary, and the row went to the parent
    // through the periodic-report fallback.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_TwoFileNumbersStatedByOneRegistrant_StayUnresolved(bool secondFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer first = SeedStock("FRST", "0000000102");
        EquityIssuer second = SeedStock("SCND", "0000000103");
        SeedDirectory(("103", "SCNDP"));
        await SeedFileNumberStatement(first, "001-99990");
        await SeedFileNumberStatement(first, "001-99991", filing: 2);
        var envelope = CombinedCoverEnvelope(
            "0000000101",
            [("x:FirstMember", null), ("x:SecondMember", null)],
            ("Common", "Common Stock", "PRNT", null),
            ("Preferred", "Series A Preferred Stock", "SCNDP", null)
        );
        var copies = await SeedCopies(envelope, parent, first, second);

        var sut = BuildSut();
        foreach (var copy in secondFirst ? new[] { copies[2], copies[0] } : [copies[0], copies[2]])
            await Read(sut, copy);
        await Settle(sut);

        (await Owners("SCNDP")).Should().Equal(second.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // The worker reads a batch on one context and stamps each document there after its own read,
    // while every read runs on a context of its own. The third company's copy is read and stamped
    // before the subsidiary's statement lands, and a copy read later in the same batch sends it back:
    // the worker's stamp must not overwrite that mark, so the parent alone keeps the row.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsTheWorker_FileNumberResolvedMidBatch_SettlesOnOneOwner(bool thirdFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer third = SeedStock("THRD", "0000000105");
        SeedDirectory(("105", "SUBSP"));
        var copies = await SeedCopies(FileNumberOnlyCover, parent, subsidiary, third);
        var order = thirdFirst ? new[] { copies[2], copies[1], copies[0] } : copies;

        var reads = await ReadAsTheWorker(
            order,
            async read =>
            {
                if (read == 0)
                    await SeedFileNumberStatement(subsidiary, "001-99990");
            }
        );

        (await Owners("SUBSP")).Should().Equal(parent.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
        reads
            .Should()
            .BeGreaterThan(copies.Length, "a copy stamped earlier in the batch goes back");
    }

    // A copy holds rows written under an earlier attribution, and every copy is due in one batch
    // with no input changing. Whichever copy the batch reads first, the copies settle on the rule's
    // owner of each row.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsTheWorker_StaleRowsOnACopy_SettleOnOneOwner(bool parentFirst)
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        EquityIssuer third = SeedStock("THRD", "0000000105");
        SeedDirectory(("102", "SUBSP"));
        var envelope = CombinedCoverEnvelope(
            "0000000101",
            [("x:SubsidiaryMember", "0000000102")],
            ("Common", "Common Stock", "PRNT", null),
            ("Preferred", "Series A Preferred Stock", "SUBSP", null)
        );
        var copies = await SeedCopies(envelope, parent, subsidiary, third);
        await SeedStaleRows(third, copies[2], "SUBSP", "PRNT");

        await ReadAsTheWorker(
            parentFirst
                ? new[] { copies[0], copies[2], copies[1] }
                : [copies[2], copies[1], copies[0]]
        );

        (await Owners("SUBSP")).Should().Equal(subsidiary.Id);
        (await Owners("PRNT")).Should().Equal(parent.Id);
    }

    // Each copy keeps its own open row: the directory lists the parent's common under the parent and
    // the subsidiary's preferred under the subsidiary. Every read reaches the re-arm and finds the
    // other copy agreeing, so no copy goes back and each is read once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsTheWorker_EveryCopyKeepingItsOpenRow_ReadsEachCopyOnce(
        bool subsidiaryFirst
    )
    {
        EquityIssuer parent = SeedStock("PRNT", "0000000101");
        EquityIssuer subsidiary = SeedStock("SUBS", "0000000102");
        SeedDirectory(("101", "PRNT"), ("102", "SUBSP"));
        var envelope = CombinedCoverEnvelope(
            "0000000101",
            [("x:SubsidiaryMember", "0000000102")],
            ("Common", "Common Stock", "PRNT", null),
            ("Preferred", "Series A Preferred Stock", "SUBSP", null)
        );
        var copies = await SeedCopies(envelope, parent, subsidiary);

        var reads = await ReadAsTheWorker(
            subsidiaryFirst ? new[] { copies[1], copies[0] } : copies
        );

        reads.Should().Be(copies.Length);
        (await Owners("PRNT")).Should().Equal(parent.Id);
        (await Owners("SUBSP")).Should().Equal(subsidiary.Id);
    }

    // A 10-Q the parent files with its subsidiary, which the cover names by file number 001-99990
    // and no CIK, listing the parent's common and the subsidiary's preferred without a member.
    private static readonly string FileNumberOnlyCover = CombinedCoverEnvelope(
        "0000000101",
        [("x:SubsidiaryMember", null)],
        ("Common", "Common Stock", "PRNT", null),
        ("Preferred", "Series A Preferred Stock", "SUBSP", null)
    );

    private async Task<(Document Parent, Document Subsidiary)> SeedFileNumberOnlyCover(
        EquityIssuer parent,
        EquityIssuer subsidiary
    )
    {
        const string Accession = "0000000101-26-000010";
        var filed = new DateOnly(2026, 5, 8);
        return (
            await SeedDocument(parent, Accession, filed, DocumentType.TenQ, FileNumberOnlyCover),
            await SeedDocument(subsidiary, Accession, filed, DocumentType.TenQ, FileNumberOnlyCover)
        );
    }

    // What an issuer's own 10-K cover states as its file number.
    private async Task SeedFileNumberStatement(
        EquityIssuer issuer,
        string fileNumber,
        int filing = 1
    )
    {
        var tenK = await SeedDocument(
            issuer,
            $"{issuer.Cik}-26-{filing:D6}",
            new DateOnly(2026, 3, 2),
            DocumentType.TenK
        );
        DbContext.Add(
            new IssuerCoverStatement
            {
                EquityIssuerId = issuer.Id,
                DocumentId = tenK.Id,
                AccessionNumber = tenK.AccessionNumber,
                Form = DocumentType.TenK,
                FiledDate = tenK.ReportingDate,
                FileNumber = fileNumber,
            }
        );
        await DbContext.SaveChangesAsync(CancellationToken.None);
    }

    // One copy of a filing per issuer, in the order given.
    private async Task<Document[]> SeedCopies(string envelope, params EquityIssuer[] issuers)
    {
        var copies = new Document[issuers.Length];
        for (var i = 0; i < issuers.Length; i++)
            copies[i] = await SeedDocument(
                issuers[i],
                "0000000101-26-000020",
                new DateOnly(2026, 5, 8),
                DocumentType.TenQ,
                envelope
            );
        return copies;
    }

    // Reads the copies as XbrlFactsExtractionWorker does: one context per batch loads the documents
    // and stamps each after its own read, while every read runs on a fresh context of its own. The
    // first batch reads the copies in the order given (afterRead runs after each of those reads);
    // later batches read whatever copy of the filing went back below the replay floor, until none
    // does. Returns the number of reads; a filing whose copies keep going back fails the cap.
    private async Task<int> ReadAsTheWorker(
        IReadOnlyList<Document> firstBatch,
        Func<int, Task> afterRead = null
    )
    {
        var accession = firstBatch[0].AccessionNumber;
        var reads = 0;
        for (var batch = 0; batch < 6; batch++)
        {
            await using var workerContext = Fixture.CreateDbContext();
            var documents = workerContext
                .Set<Document>()
                .Include(document => document.XbrlContent)
                    .ThenInclude(file => file.FileContent)
                .Include(document => document.Issuer);
            var due = new List<Document>();
            if (batch == 0)
            {
                var ids = firstBatch.Select(document => document.Id).ToList();
                var loaded = await documents
                    .Where(document => ids.Contains(document.Id))
                    .ToListAsync(CancellationToken.None);
                due.AddRange(ids.Select(id => loaded.Single(document => document.Id == id)));
            }
            else
                due.AddRange(
                    await documents
                        .Where(document =>
                            document.AccessionNumber == accession
                            && document.XbrlFactsVersion
                                < XbrlFactExtractionService.TargetedReplayFloor
                        )
                        .ToListAsync(CancellationToken.None)
                );
            if (due.Count == 0)
                return reads;
            foreach (var document in due)
            {
                await using (var readContext = Fixture.CreateDbContext())
                    await BuildSut(readContext).Extract(document, CancellationToken.None);
                document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
                await workerContext.SaveChangesAsync(CancellationToken.None);
                if (batch == 0 && afterRead != null)
                    await afterRead(reads);
                reads++;
            }
        }
        throw new InvalidOperationException("The filing's copies kept going back to the worker.");
    }

    // The worker rereads whatever was sent back below its floor until nothing is; a copy that keeps
    // being sent back fails the cap.
    private async Task Settle(XbrlFactExtractionService sut)
    {
        for (var pass = 1; ; pass++)
        {
            var due = await DbContext
                .Set<Document>()
                .Where(row =>
                    row.XbrlFactsVersion == XbrlFactExtractionService.CoverRestatementVersion
                )
                .ToListAsync(CancellationToken.None);
            if (due.Count == 0)
                return;
            pass.Should().BeLessThanOrEqualTo(5, "every copy sent back settles");
            foreach (var document in due)
                await Read(sut, document);
        }
    }

    private Task<List<Guid>> Owners(string symbol) =>
        DbContext
            .Set<IssuerSecurityRegistration>()
            .Where(row => row.TradingSymbol == symbol)
            .Select(row => row.EquityIssuerId)
            .ToListAsync(CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistCoverListings_StatementsFiledTheSameDay_KeepTheGreaterAccession(
        bool reversed
    )
    {
        EquityIssuer stock = SeedStock("ACME", "0000000101");
        var filed = new DateOnly(2026, 6, 1);
        var first = await SeedDocument(
            stock,
            "0000000101-26-000001",
            filed,
            DocumentType.EightK,
            CombinedCoverEnvelope("0000000101", [], ("C", "Common Stock", "ACME", null))
        );
        var second = await SeedDocument(
            stock,
            "0000000101-26-000002",
            filed,
            DocumentType.TenQ,
            CombinedCoverEnvelope("0000000101", [], ("C", "Class A Common Stock", "ACME", null))
        );

        var sut = BuildSut();
        foreach (var document in reversed ? new[] { second, first } : [first, second])
            await sut.Extract(document, CancellationToken.None);

        var row = await DbContext
            .Set<IssuerSecurityRegistration>()
            .SingleAsync(CancellationToken.None);
        row.AccessionNumber.Should().Be("0000000101-26-000002");
        row.Title.Should().Be("Class A Common Stock");
    }

    private async Task Read(XbrlFactExtractionService sut, Document document)
    {
        // The worker loads a filing when it is due, after whatever sent it back.
        await DbContext.Entry(document).ReloadAsync(CancellationToken.None);
        await sut.Extract(document, CancellationToken.None);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static Task Persist(
        XbrlFactExtractionService sut,
        Document document,
        InlineXbrlParseResult cover
    ) =>
        sut.PersistCoverListings(
            document,
            cover.CoverListings,
            cover.CoverRegistrants,
            CancellationToken.None
        );

    private async Task SeedStaleRows(EquityIssuer issuer, Document source, params string[] symbols)
    {
        foreach (var symbol in symbols)
        {
            DbContext.Add(
                new IssuerSecurityRegistration
                {
                    EquityIssuerId = issuer.Id,
                    TradingSymbol = symbol,
                    Title = $"{symbol} security",
                    AccessionNumber = source.AccessionNumber,
                    FiledDate = source.ReportingDate,
                }
            );
            DbContext.Add(Evidence(issuer, source, symbol));
        }
        await DbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static EquityIssuerTickerEvidence Evidence(
        EquityIssuer issuer,
        Document source,
        string symbol
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            Ticker = symbol,
            FiledDate = source.ReportingDate,
            SourceDocumentId = source.Id,
            AccessionNumber = source.AccessionNumber,
        };

    private void SeedDirectory(params (string Cik, string Ticker)[] spans)
    {
        foreach (var (cik, ticker) in spans)
            DbContext.Add(
                new SecTickerDirectoryObservation
                {
                    Cik = cik,
                    Ticker = ticker,
                    Exchange = "NYSE",
                    FirstObservedOn = new DateOnly(2026, 10, 22),
                    LastObservedOn = new DateOnly(2026, 12, 7),
                }
            );
    }

    // Fails the save that sends a filing back to the worker, as a deploy's shutdown would.
    private sealed class StopWhenAFilingIsSentBack : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Stop(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Stop(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private static void Stop(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE \"Document\"", StringComparison.Ordinal))
                throw new OperationCanceledException("The worker stopped.");
        }
    }

    private XbrlFactExtractionService BuildSut() => BuildSut(DbContext);

    private XbrlFactExtractionService BuildSut(EquiblesFinancialDbContext context)
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(context)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(context)),
            (
                typeof(EquityIssuerTickerEvidenceRepository),
                new EquityIssuerTickerEvidenceRepository(context)
            ),
            (
                typeof(IssuerSecurityRegistrationRepository),
                new IssuerSecurityRegistrationRepository(context)
            ),
            (
                typeof(SecTickerDirectoryObservationRepository),
                new SecTickerDirectoryObservationRepository(context)
            ),
            (typeof(IssuerCoverStatementRepository), new IssuerCoverStatementRepository(context))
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

    private EquityIssuer SeedStock(string ticker, string cik)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Corp.",
            Cik: cik
        );
        DbContext.Add(stock);
        return stock;
    }

    private async Task<Document> SeedDocument(
        EquityIssuer stock,
        string accession,
        DateOnly reportingDate,
        DocumentType type,
        string envelope = "<html></html>"
    )
    {
        var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = type,
            ReportingDate = reportingDate,
            ReportingForDate = reportingDate.AddMonths(-1),
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = new File
            {
                Name = "xbrl-envelope",
                Extension = "gz",
                ContentType = "application/gzip",
                Size = compressed.Length,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
            },
            XbrlUncompressedSize = envelope.Length,
            XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync(CancellationToken.None);
        return document;
    }

    private static InlineXbrlParseResult ParseFixture(string fixture) =>
        new InlineXbrlParser().ParseEnvelope(FixtureEnvelope(fixture));

    private static string FixtureEnvelope(string fixture) =>
        Encoding.UTF8.GetString(
            GzipCompressor.Decompress(
                System.IO.File.ReadAllBytes(
                    Path.Combine("TestAssets", "Sec", "CombinedCovers", fixture)
                )
            )
        );

    // A combined cover: every context names the filer CIK, each co-registrant states its CIK (or, given
    // none, a file number) on a context carrying only its legal-entity member, and a row may add a
    // member to its class axis.
    private static string CombinedCoverEnvelope(
        string filerCik,
        (string Member, string Cik)[] coRegistrants,
        params (string Context, string Title, string Symbol, string LegalEntity)[] listings
    )
    {
        string Context(string id, string segment) =>
            $"<xbrli:context id=\"{id}\"><xbrli:entity>"
            + $"<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{filerCik}</xbrli:identifier>"
            + (segment == "" ? "" : $"<xbrli:segment>{segment}</xbrli:segment>")
            + "</xbrli:entity><xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate>"
            + "<xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>";
        string LegalEntity(string member) =>
            $"<xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">{member}</xbrldi:explicitMember>";
        string Fact(string name, string context, string value) =>
            $"<ix:nonNumeric name=\"dei:{name}\" contextRef=\"{context}\">{value}</ix:nonNumeric>";

        var contexts =
            Context("Filer", "")
            + string.Concat(
                coRegistrants.Select((r, i) => Context($"Registrant{i}", LegalEntity(r.Member)))
            )
            + string.Concat(
                listings.Select(l =>
                    Context(
                        l.Context,
                        $"<xbrldi:explicitMember dimension=\"us-gaap:StatementClassOfStockAxis\">soho:{l.Context}Member</xbrldi:explicitMember>"
                            + (l.LegalEntity == null ? "" : LegalEntity(l.LegalEntity))
                    )
                )
            );
        var body =
            Fact("EntityCentralIndexKey", "Filer", filerCik)
            + string.Concat(
                coRegistrants.Select(
                    (r, i) =>
                        r.Cik == null
                            ? Fact("EntityFileNumber", $"Registrant{i}", $"001-9999{i}")
                            : Fact("EntityCentralIndexKey", $"Registrant{i}", r.Cik)
                )
            )
            + string.Concat(
                listings.Select(l =>
                    Fact("Security12bTitle", l.Context, l.Title)
                    + Fact("TradingSymbol", l.Context, l.Symbol)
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
}
