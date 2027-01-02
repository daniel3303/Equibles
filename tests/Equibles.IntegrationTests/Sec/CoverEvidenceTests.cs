using System.Data.Common;
using System.Reflection;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the per-filing history of cover registrations and share counts beside the latest-symbol rows: each filing and
/// registrant keeps its own statement whatever order filings are read in, a second reading changes nothing, and stored
/// reports are read again only within the allowance and without touching anything else derived from them.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CoverEvidenceTests : ParadeDbMcpTestBase
{
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";
    private const string Liberty = "ClassCovers/liberty-tripadvisor-10k-2020.htm.gz";

    public CoverEvidenceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Extract_RecordedReportOfTwoClasses_StoresEachStatementWithItsProof()
    {
        var issuer = Seed("LTRPA", "0001606745");
        var document = await SeedReport(
            issuer,
            "0001558370-21-001294",
            new DateOnly(2021, 2, 26),
            DocumentType.TenK,
            Recorded(Liberty)
        );

        await Extract(document);

        var evidence = await Stored(document);
        evidence.EquityIssuerId.Should().Be(issuer.Id);
        evidence.AccessionNumber.Should().Be("0001558370-21-001294");
        evidence.Form.Should().Be(DocumentType.TenK);
        evidence.FiledDate.Should().Be(new DateOnly(2021, 2, 26));
        evidence.ReaderVersion.Should().Be(CoverEvidenceWriter.ReaderVersion);
        evidence
            .Registrations.Select(row =>
                (row.RowNumber, row.TradingSymbol, row.Title, row.ExchangeName, row.ClassMember)
            )
            .Should()
            .Equal(
                (1, "LTRPA", "Series A common stock", "The Nasdaq Stock Market LLC", ClassA),
                (2, "LTRPB", "Series B common stock", "The Nasdaq Stock Market LLC", ClassB)
            );
        evidence
            .Registrations.Should()
            .OnlyContain(row =>
                row.ClassEvidence == CoverClassEvidence.Stated
                && row.ClassAxis == "us-gaap:StatementClassOfStockAxis"
                && row.RegistrantEvidence == CoverRegistrantEvidence.Stated
                && row.RegistrantCik == "1606745"
                && row.FilerCik == "1606745"
                && row.PeriodEnd == new DateOnly(2020, 12, 31)
                && row.ContextId != null
            );
        evidence
            .ShareCounts.Select(row => (row.Value, row.ClassMember, row.AsOfDate, row.Unit))
            .Should()
            .Equal(
                (72_227_256m, ClassA, new DateOnly(2021, 1, 31), "shares"),
                (2_973_665m, ClassB, new DateOnly(2021, 1, 31), "shares")
            );

        // The key is the one the filing's own facts carry, so a per-share fact on the class joins by it.
        await using var reader = Fixture.CreateDbContext();
        var key = evidence.Registrations[0].DimensionsKey;
        key.Should().Be(evidence.ShareCounts[0].DimensionsKey);
        (await reader.Set<FinancialDimensionSetMember>().SingleAsync(m => m.DimensionSetKey == key))
            .Member.Should()
            .Be(ClassA);
        (
            await reader
                .Set<FinancialFact>()
                .AnyAsync(f =>
                    f.DocumentId == document.Id
                    && f.DimensionsKey == key
                    && f.FinancialConcept.Tag == "EntityCommonStockSharesOutstanding"
                )
        )
            .Should()
            .BeTrue();

        // The latest-symbol rows stay what they were.
        (await LatestRows())
            .Should()
            .Equal(
                ("LTRPA", "Series A common stock", "0001558370-21-001294"),
                ("LTRPB", "Series B common stock", "0001558370-21-001294")
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_AmendmentAndLaterClassChange_KeepEveryFilingInAnyOrder(bool reversed)
    {
        // The symbol moves from Class B to Class A between two reports, and an amendment restates the first.
        var issuer = Seed("ACME", "0000000101");
        var original = await SeedReport(
            issuer,
            "0000000101-25-000001",
            new DateOnly(2025, 3, 1),
            DocumentType.TenK,
            Cover("Class B Common Stock", ClassB)
        );
        var amendment = await SeedReport(
            issuer,
            "0000000101-25-000002",
            new DateOnly(2025, 4, 1),
            DocumentType.TenKa,
            Cover("Class B Common Stock, par value $0.01", ClassB)
        );
        var later = await SeedReport(
            issuer,
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.TenK,
            Cover("Class A Common Stock", ClassA)
        );
        var untagged = await SeedReport(
            issuer,
            "0000000101-26-000002",
            new DateOnly(2026, 5, 1),
            DocumentType.TenQ,
            Cover("Class A Common Stock", null)
        );

        Document[] order = [original, amendment, later, untagged];
        foreach (var document in reversed ? order.Reverse() : order)
            await Extract(document);

        var history = new List<(DocumentType, string, string, CoverClassEvidence)>();
        foreach (var document in order)
        {
            var evidence = await Stored(document);
            var row = evidence.Registrations.Should().ContainSingle().Subject;
            history.Add((evidence.Form, row.Title, row.ClassMember, row.ClassEvidence));
        }
        history
            .Should()
            .Equal(
                (DocumentType.TenK, "Class B Common Stock", ClassB, CoverClassEvidence.Stated),
                (
                    DocumentType.TenKa,
                    "Class B Common Stock, par value $0.01",
                    ClassB,
                    CoverClassEvidence.Stated
                ),
                (DocumentType.TenK, "Class A Common Stock", ClassA, CoverClassEvidence.Stated),
                // The class the filing before it stated is not carried here.
                (DocumentType.TenQ, "Class A Common Stock", null, CoverClassEvidence.NotStated)
            );
        (await LatestRows())
            .Should()
            .Equal(("ACME", "Class A Common Stock", "0000000101-26-000002"));
    }

    [Fact]
    public async Task PersistCoverEvidence_CombinedReport_GivesEachRegistrantWhatTheCoverProves()
    {
        // The cover gives each count to its registrant and names none for the 12(b) rows of either.
        var cover = ParseFixture("CombinedCovers/cms-10q-2026-09-30.htm.gz");
        var parent = Seed("CMS", "0000811156");
        var utility = Seed("CMSPB", "0000201533");
        const string accession = "0000811156-26-000100";
        var filed = new DateOnly(2026, 10, 22);
        var copies = new List<Document>();
        foreach (var issuer in new[] { parent, utility })
            copies.Add(await SeedReport(issuer, accession, filed, DocumentType.TenQ, "<html/>"));

        // SEC's directory lists the preferred under the parent today; the history never asks it.
        DbContext.Add(
            new SecTickerDirectoryObservation
            {
                Cik = "811156",
                Ticker = "CMSPB",
                Exchange = "NYSE",
                FirstObservedOn = filed,
                LastObservedOn = filed,
            }
        );
        await DbContext.SaveChangesAsync();
        foreach (var copy in copies)
            await WithService(service =>
                service.PersistCoverEvidence(copy, cover, CancellationToken.None)
            );

        var own = await Stored(copies[0]);
        var subsidiary = await Stored(copies[1]);
        own.ShareCounts.Should().ContainSingle().Which.Value.Should().Be(313_625_618m);
        subsidiary.ShareCounts.Should().ContainSingle().Which.Value.Should().Be(84_108_789m);
        subsidiary
            .ShareCounts[0]
            .RowNumber.Should()
            .Be(2, "the copies share the cover's numbering");
        subsidiary.ShareCounts[0].LegalEntityMember.Should().Be("cms:ConsumersEnergyCompanyMember");
        foreach (var evidence in new[] { own, subsidiary })
        {
            evidence.Registrations.Should().HaveCount(6);
            evidence
                .Registrations.Should()
                .OnlyContain(row =>
                    row.RegistrantEvidence == CoverRegistrantEvidence.Unresolved
                    && row.RegistrantCik == null
                    && row.ClassEvidence == CoverClassEvidence.Stated
                );
        }
    }

    [Fact]
    public async Task PersistCoverEvidence_CoverNamingOnlyTheFiler_RecordsThatTheOtherCopyHasNone()
    {
        var cover = ParseFixture("CombinedCovers/sotherly-10k-2025.htm.gz");
        var reit = Seed("SOHO", "0001301236");
        var partnership = Seed("SOHOP", "0001313536");
        var filed = new DateOnly(2026, 4, 15);
        const string accession = "0001193125-26-157013";
        var own = await SeedReport(reit, accession, filed, DocumentType.TenK, "<html/>");
        var other = await SeedReport(partnership, accession, filed, DocumentType.TenK, "<html/>");
        foreach (var copy in new[] { own, other })
            await WithService(service =>
                service.PersistCoverEvidence(copy, cover, CancellationToken.None)
            );

        (await Stored(own))
            .Registrations.Select(row => row.TradingSymbol)
            .Should()
            .Equal("SOHOB", "SOHOO", "SOHON");
        var empty = await Stored(other);
        empty.ReaderVersion.Should().Be(CoverEvidenceWriter.ReaderVersion);
        empty.Registrations.Should().BeEmpty();
        empty.ShareCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task PersistCoverEvidence_SameCoverReadAgain_ChangesNoRow()
    {
        var cover = ParseFixture(Liberty);
        var document = await SeedReport(
            Seed("LTRPA", "0001606745"),
            "0001558370-21-001294",
            new DateOnly(2021, 2, 26),
            DocumentType.TenK,
            "<html/>"
        );
        Task Read(InlineXbrlParseResult read) =>
            WithService(service =>
                service.PersistCoverEvidence(document, read, CancellationToken.None)
            );

        await Read(cover);
        var first = await RowVersions();
        await Read(cover);
        (await RowVersions()).Should().Equal(first);

        // A changed capture replaces the rows, and what it no longer states goes.
        await Read(
            new InlineXbrlParser().ParseEnvelope(
                Cover("Series A common stock, restated", ClassA, "0001606745")
            )
        );
        var evidence = await Stored(document);
        var row = evidence.Registrations.Should().ContainSingle().Subject;
        row.Title.Should().Be("Series A common stock, restated");
        evidence.ShareCounts.Should().BeEmpty();
        (await RowVersions())
            .Select(version => version.Id)
            .Should()
            .BeSubsetOf(first.Select(version => version.Id));
    }

    [Fact]
    public async Task PersistCoverEvidence_RowWithoutASymbol_IsKeptAndTheLatestRowsStillSkipIt()
    {
        // The rights of a 2020 cover are registered under no symbol.
        var cover = ParseFixture("CombinedCovers/centurylink-8k-2020-12-14.htm.gz");
        var document = await SeedReport(
            Seed("LUMN", "0000018926"),
            "0000018926-20-000001",
            new DateOnly(2020, 12, 14),
            DocumentType.EightK,
            "<html/>"
        );

        await WithService(service =>
            service.PersistCoverEvidence(document, cover, CancellationToken.None)
        );

        var rights = (await Stored(document)).Registrations.Single(row =>
            row.TradingSymbol == null
        );
        rights.Title.Should().Be("Preferred Stock Purchase Rights");
        rights.FiledTradingSymbol.Should().BeNull();
    }

    [Fact]
    public async Task Sweep_StoredReportsWithoutEvidence_AreReadWithinTheAllowanceOnly()
    {
        var classes = Seed("DUAL", "0000000201");
        var single = Seed("MONO", "0000000202");
        var newest = await SeedRead(classes, "0000000201-26-000002", new DateOnly(2026, 5, 1));
        var oldest = await SeedRead(classes, "0000000201-25-000001", new DateOnly(2025, 5, 1));
        await SeedRead(
            classes,
            "0000000201-26-000003",
            new DateOnly(2026, 6, 1),
            DocumentType.EightK
        );
        var unrelated = await SeedRead(single, "0000000202-26-000001", new DateOnly(2026, 5, 2));
        await SeedClassEarnings(newest, ClassA);
        await SeedClassEarnings(unrelated, null);
        var before = await FactsAndLatestRows();

        await Sweep(allowance: 0);
        (await EvidenceDocuments())
            .Should()
            .BeEmpty("the replay is off until it is given an allowance");
        await Sweep(allowance: 1);
        (await EvidenceDocuments()).Should().ContainSingle();
        await Sweep(allowance: 5);
        (await EvidenceDocuments()).Should().BeEquivalentTo([newest.Id, oldest.Id]);

        (await Stored(oldest)).Registrations.Single().ClassMember.Should().Be(ClassA);
        (await FactsAndLatestRows()).Should().Be(before);
        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<Document>().Select(d => d.XbrlFactsVersion).Distinct().ToListAsync())
            .Should()
            .Equal(XbrlFactExtractionService.CurrentVersion);
    }

    [Fact]
    public async Task Sweep_ReportThatKeepsFailing_StopsAtTheLimitAndHoldsUpNoOther()
    {
        var issuer = Seed("DUAL", "0000000201");
        var broken = await SeedRead(issuer, "0000000201-26-000002", new DateOnly(2026, 5, 1));
        var sound = await SeedRead(issuer, "0000000201-25-000001", new DateOnly(2025, 5, 1));
        await SeedClassEarnings(sound, ClassA);
        var reads = 0;
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call =>
            {
                var file = (File)call[0];
                if (file.Id != broken.XbrlContentId)
                    return new MemoryStream(file.FileContent.Bytes, writable: false);
                reads++;
                throw new IOException("The store did not answer.");
            });

        for (var cycle = 0; cycle < Document.MaxXbrlFactsAttempts + 2; cycle++)
            await Sweep(allowance: 2, files);

        reads.Should().Be(Document.MaxXbrlFactsAttempts);
        var failed = await Stored(broken);
        failed.ReaderVersion.Should().Be(0);
        failed.Attempts.Should().Be(Document.MaxXbrlFactsAttempts);
        (await Stored(sound)).ReaderVersion.Should().Be(CoverEvidenceWriter.ReaderVersion);
    }

    [Fact]
    public async Task Write_ReadOfAReplacedCapture_LeavesTheNewerRows()
    {
        var document = await SeedReport(
            Seed("ACME", "0000000101"),
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.TenK,
            Cover("Class B Common Stock", ClassB)
        );
        var late = await Load(document);
        await Recapture(document, Cover("Class A Common Stock", ClassA));
        await Extract(document);

        await WithService(service =>
            service.PersistCoverEvidence(
                late,
                new InlineXbrlParser().ParseEnvelope(Cover("Class B Common Stock", ClassB)),
                CancellationToken.None
            )
        );

        (await Stored(document)).Registrations.Single().ClassMember.Should().Be(ClassA);
    }

    [Fact]
    public async Task Write_NewerReadersRowsOfTheSameCapture_AreKept()
    {
        var document = await SeedReport(
            Seed("ACME", "0000000101"),
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.TenK,
            Cover("Class A Common Stock", ClassA)
        );
        await Extract(document);
        await using (var context = Fixture.CreateDbContext())
        {
            await context
                .Set<IssuerCoverEvidence>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReaderVersion, 99));
            await context
                .Set<IssuerCoverRegistration>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.Title, "Read by a newer one")
                );
        }

        await Extract(document);

        var evidence = await Stored(document);
        evidence.ReaderVersion.Should().Be(99);
        evidence.Registrations.Single().Title.Should().Be("Read by a newer one");
    }

    [Fact]
    public async Task Write_TwoFirstReadersAtOnce_StoreOneSetOfRows()
    {
        var document = await SeedReport(
            Seed("ACME", "0000000101"),
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.TenK,
            Cover("Class A Common Stock", ClassA)
        );
        var cover = new InlineXbrlParser().ParseEnvelope(Cover("Class A Common Stock", ClassA));
        // Holds each reader's first look at the stored rows until the other has looked, or a second has passed.
        var gate = new MeetAtTheFirstLook();
        async Task Read()
        {
            await using var context = Fixture.CreateDbContext(options =>
                options.AddInterceptors(gate)
            );
            await new CoverEvidenceWriter(context).Write(document, cover, CancellationToken.None);
        }

        await Task.WhenAll(Read(), Read());

        (await Stored(document)).Registrations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("standalone")]
    [InlineData("oversized")]
    [InlineData("without a cover")]
    public async Task Recapture_ThatNoLongerStatesTheCover_WithdrawsTheEvidence(string change)
    {
        var document = await SeedReport(
            Seed("ACME", "0000000101"),
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.EightK,
            Cover("Class A Common Stock", ClassA)
        );
        await Extract(document);
        (await EvidenceDocuments()).Should().Equal(document.Id);

        await Recapture(
            document,
            change == "absent" ? null : "<html><body>Exhibit</body></html>",
            changed =>
            {
                if (change == "standalone")
                    changed.XbrlType = XbrlType.StandaloneXbrl;
                if (change == "oversized")
                    changed.XbrlUncompressedSize =
                        XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;
            }
        );
        if (change == "standalone")
            await WithService(async service =>
            {
                // An empty instance does not parse; what matters is that the read does not bring the rows back.
                try
                {
                    await service.Extract(await Load(document), CancellationToken.None);
                }
                catch (System.Xml.XmlException) { }
            });
        else
            await Extract(document);

        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<IssuerCoverRegistration>().CountAsync()).Should().Be(0);
        // An inline capture was read and states nothing; no other of these can be read as a cover at all.
        if (change != "without a cover")
            (await reader.Set<IssuerCoverEvidence>().AnyAsync(row => row.ReaderVersion > 0))
                .Should()
                .BeFalse();
    }

    // One filing's cover proves its title and gives its evidence. A capture that cannot be read as a cover takes both
    // back, though the document is then stamped as read, and another filing's stay.
    [Theory]
    [InlineData("missing")]
    [InlineData("standalone")]
    [InlineData("recorded oversized")]
    [InlineData("oversized")]
    public async Task Recapture_ThatCannotBeReadAsACover_WithdrawsTheTitleProofAndTheEvidence(
        string change
    )
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        var other = await SeedCommon("OTHER", "0000000102");
        (await ProvenBy()).Should().BeEquivalentTo([document.Id, other.Id]);
        (await EvidenceDocuments()).Should().BeEquivalentTo([document.Id, other.Id]);
        var size = XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;

        await Recapture(
            document,
            change == "oversized" ? new string(' ', (int)size) : "<xbrl></xbrl>",
            changed =>
            {
                if (change == "standalone")
                    changed.XbrlType = XbrlType.StandaloneXbrl;
                changed.XbrlUncompressedSize = change == "recorded oversized" ? size : null;
                if (change != "missing")
                    return;
                changed.XbrlContent = null;
                changed.XbrlContentId = null;
            }
        );
        await Extract(document);
        await Stamp(document);

        (await ProvenBy()).Should().Equal(other.Id);
        (await Proofs()).Should().BeEquivalentTo([(other.Id, other.XbrlContentId.Value)]);
        (await EvidenceDocuments()).Should().Equal(other.Id);
        (await LatestRows()).Should().HaveCount(2).And.OnlyContain(row => row.Title == "Common");
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("malformed")]
    [InlineData("unavailable")]
    public async Task Extract_StoppedBeforeTheCoverIsRead_KeepsTheTitleProofAndTheEvidence(
        string stop
    )
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        using var source = new CancellationTokenSource();
        var files = new ScriptedFiles(_ =>
        {
            if (stop == "malformed")
                return Task.FromResult(new byte[] { 1, 2, 3 });
            if (stop == "unavailable")
                throw new IOException("The store did not answer.");
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        await using var context = Fixture.CreateDbContext();
        var loaded = await Load(document);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(context, files).Extract(loaded, source.Token)
        );

        (await ProvenBy()).Should().Equal(document.Id);
        (await Stored(document)).Registrations.Single().Title.Should().Be("Common");
    }

    // The replay of stored covers proves nothing about the latest title and takes nothing back from it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadCoverEvidence_LeavesTheTitleProofAlone(bool proven)
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await using (var context = Fixture.CreateDbContext())
        {
            await context.Set<IssuerCoverEvidence>().ExecuteDeleteAsync();
            if (!proven)
                await context
                    .Set<IssuerSecurityRegistration>()
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(row => row.FullTitleDocumentId, (Guid?)null)
                            .SetProperty(row => row.FullTitleXbrlContentId, (Guid?)null)
                    );
        }
        var loaded = await Load(document);

        await WithService(service => service.ReadCoverEvidence(loaded, CancellationToken.None));

        (await Stored(document)).Registrations.Single().Title.Should().Be("Common");
        (await ProvenBy()).Should().Equal(proven ? [document.Id] : []);

        await Change(
            document,
            stored =>
                stored.XbrlUncompressedSize =
                    XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1
        );
        loaded = await Load(document);
        await WithService(service => service.ReadCoverEvidence(loaded, CancellationToken.None));

        (await EvidenceDocuments()).Should().BeEmpty();
        (await Proofs())
            .Should()
            .BeEquivalentTo(
                proven ? [(document.Id, document.XbrlContentId.Value)] : Array.Empty<(Guid, Guid)>()
            );
    }

    // A recapture keeps the document and its accession. Until its cover is read, a version stamp from a late reader of
    // the old one must not carry the old title over; a read of its own proves the title again.
    [Theory]
    [InlineData("Common", true)]
    [InlineData("Common Units", false)]
    public async Task Recapture_StampedBeforeItIsRead_IsNotProvenByTheOldCapture(
        string title,
        bool provenOnceRead
    )
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await Recapture(document, Cover(title, null).Replace(">ACME<", ">PLAIN<"));
        await Stamp(document);

        (await ProvenBy()).Should().BeEmpty();
        (await LatestRows()).Single().Title.Should().Be("Common");

        await Extract(document);
        await Stamp(document);

        var capture = (await Load(document)).XbrlContentId.Value;
        capture.Should().NotBe(document.XbrlContentId.Value);
        (await ProvenBy()).Should().Equal(provenOnceRead ? [document.Id] : []);
        (await Proofs())
            .Should()
            .BeEquivalentTo(
                provenOnceRead ? [(document.Id, capture)] : Array.Empty<(Guid, Guid)>()
            );
        (await LatestRows()).Single().Title.Should().Be(title);
    }

    // What a reader has in memory can be behind the store or was never loaded. Neither says anything about the stored
    // capture, which still states the title.
    [Theory]
    [InlineData("content not loaded")]
    [InlineData("not captured yet")]
    [InlineData("another size")]
    [InlineData("another type")]
    [InlineData("no accession yet")]
    public async Task Extract_LoadedDocumentBehindTheStoredOne_TakesNothingBack(string stale)
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        var loaded = await Load(document);
        switch (stale)
        {
            case "content not loaded":
                loaded.XbrlContent = null;
                break;
            case "not captured yet":
                loaded.XbrlStatus = XbrlCaptureStatus.NotChecked;
                break;
            case "another size":
                loaded.XbrlUncompressedSize =
                    XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;
                break;
            case "another type":
                loaded.XbrlType = XbrlType.StandaloneXbrl;
                loaded.XbrlContent = Capture("<xbrl></xbrl>");
                break;
            case "no accession yet":
                loaded.AccessionNumber = "";
                break;
        }

        await WithService(service => service.Extract(loaded, CancellationToken.None));

        (await ProvenBy()).Should().Equal(document.Id);
        (await Stored(document)).Registrations.Single().Title.Should().Be("Common");
    }

    // Opening the old file proves that file too large, not the one that replaced it.
    [Fact]
    public async Task Extract_ReplacedCaptureProvesOversized_LeavesTheNewerProof()
    {
        var size = (int)XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1;
        var document = await SeedReport(
            Seed("PLAIN", "0000000101"),
            "0000000101-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.EightK,
            new string(' ', size)
        );
        await Change(document, stored => stored.XbrlUncompressedSize = null);
        var late = await Load(document);
        await Recapture(document, Cover("Common", null).Replace(">ACME<", ">PLAIN<"));
        await Extract(document);
        await Stamp(document);

        await WithService(service => service.Extract(late, CancellationToken.None));

        (await ProvenBy()).Should().Equal(document.Id);
        (await Stored(document)).Registrations.Single().Title.Should().Be("Common");
    }

    // The old capture was loaded before the recapture and is read after it.
    [Theory]
    [InlineData("title")]
    [InlineData("classification")]
    [InlineData("proof")]
    public async Task Extract_LateReadOfAReplacedCapture_ChangesNothing(string part)
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        var late = await Load(document);
        await Recapture(
            document,
            Cover(part == "proof" ? "Common" : "Common Units", null).Replace(">ACME<", ">PLAIN<")
        );
        await Extract(document);
        await Stamp(document);

        await WithService(service => service.Extract(late, CancellationToken.None));

        await using var reader = Fixture.CreateDbContext();
        if (part == "title")
            (await LatestRows()).Single().Title.Should().Be("Common Units");
        else if (part == "classification")
            (await reader.Set<EquitySecurity>().SingleAsync())
                .RegistrationType.Should()
                .Be(ListedSecurityType.Units);
        else
            (await ProvenBy()).Should().Equal(document.Id);
    }

    [Fact]
    public async Task Extract_LateReadOfABrokenTitle_LeavesTheNewerRow()
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await Recapture(
            document,
            Cover("Common", null)
                .Replace(">ACME<", ">PLAIN<")
                .Replace(
                    "name=\"dei:Security12bTitle\"",
                    "name=\"dei:Security12bTitle\" continuedAt=\"gone\""
                )
        );
        var late = await Load(document);
        await Recapture(document, Cover("Common", null).Replace(">ACME<", ">PLAIN<"));
        await Extract(document);
        await Stamp(document);

        await WithService(service => service.Extract(late, CancellationToken.None));

        (await ProvenBy()).Should().Equal(document.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Extract_AccessionLost_ClearsTheTitleProof(string accession)
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await Change(document, stored => stored.AccessionNumber = accession);

        await Extract(document);

        (await ProvenBy()).Should().BeEmpty();
        (await Proofs()).Should().BeEmpty();
        (await LatestRows()).Single().Title.Should().Be("Common");
    }

    // An earlier reader could keep a title's first words, so its rows stay told apart until their filing is read again,
    // which the replay does only when it is switched on.
    [Fact]
    public async Task Sweep_EvidenceOfTheFirstReader_StaysMarkedUntilItsFilingIsRead()
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await using (var context = Fixture.CreateDbContext())
            await context
                .Set<IssuerCoverEvidence>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.ReaderVersion, 1)
                        .SetProperty(row => row.AttemptVersion, 1)
                );
        await SeedClassEarnings(document, ClassA);
        await Change(document, stored => stored.DocumentType = DocumentType.TenK);

        await Sweep(allowance: new XbrlFactsExtractionOptions().CoverEvidenceReplayPerCycle);
        (await Stored(document)).ReaderVersion.Should().Be(1);

        await Extract(document);
        (await Stored(document)).ReaderVersion.Should().Be(2);
    }

    [Fact]
    public async Task Extract_TitleThatBreaksOff_ProvesNothingAndMarksItsEvidence()
    {
        var document = await SeedCommon("PLAIN", "0000000101");
        await Recapture(
            document,
            Cover("Common", null)
                .Replace(
                    "name=\"dei:Security12bTitle\"",
                    "name=\"dei:Security12bTitle\" continuedAt=\"gone\""
                )
        );

        await Extract(document);
        await Stamp(document);

        (await ProvenBy()).Should().BeEmpty();
        (await LatestRows()).Should().BeEmpty();
        (await Stored(document))
            .Registrations.Single()
            .Conflicts.Should()
            .Be(CoverFieldConflict.Title);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sweep_CaptureReplacedWhileItIsRead_LeavesTheNewerReadAlone(bool fails)
    {
        var document = await SeedRead(
            Seed("DUAL", "0000000201"),
            "0000000201-26-000001",
            new DateOnly(2026, 5, 1)
        );
        await SeedClassEarnings(document, ClassA);
        var replaced = document.XbrlContentId;
        var old = document.XbrlContent.FileContent.Bytes;
        var files = new ScriptedFiles(async file =>
        {
            if (file.Id != replaced)
                return file.FileContent.Bytes;
            await Recapture(document, Cover("Class B Common Stock", ClassB, "0000000201"));
            await Extract(document);
            return fails ? throw new IOException("The store did not answer.") : old;
        });

        await Sweep(allowance: 1, files);

        var evidence = await Stored(document);
        evidence.Registrations.Single().ClassMember.Should().Be(ClassB);
        evidence.ReaderVersion.Should().Be(CoverEvidenceWriter.ReaderVersion);
        evidence.Attempts.Should().Be(0, "the failed read was of another capture");
    }

    [Fact]
    public async Task Sweep_FilingsThatKeepArriving_DoNotStarveOlderReports()
    {
        var first = Seed("DUAL", "0000000201");
        var second = Seed("TWIN", "0000000202");
        var old = new List<Document>();
        foreach (var issuer in new[] { first, second })
        {
            for (var year = 2021; year < 2023; year++)
                old.Add(
                    await SeedRead(issuer, $"{issuer.Cik}-{year}-000001", new DateOnly(year, 5, 1))
                );
            await SeedClassEarnings(old[^1], ClassA);
        }

        for (var cycle = 0; cycle < old.Count + 2; cycle++)
        {
            foreach (var issuer in new[] { first, second })
                await SeedRead(
                    issuer,
                    $"{issuer.Cik}-26-{cycle + 2:D6}",
                    new DateOnly(2026, 5, 1).AddDays(cycle)
                );
            await Sweep(allowance: 1);
        }

        (await EvidenceDocuments()).Should().Contain(old.Select(document => document.Id));
    }

    [Fact]
    public async Task Sweep_ReportThatCannotBeLoaded_SpendsItsTriesAndHoldsUpNoOther()
    {
        var issuer = Seed("DUAL", "0000000201");
        var sound = await SeedRead(issuer, "0000000201-25-000001", new DateOnly(2025, 5, 1));
        var broken = await SeedRead(issuer, "0000000201-26-000002", new DateOnly(2026, 5, 1));
        await SeedClassEarnings(sound, ClassA);
        var failure = new FailWhenLoading(broken.Id);

        for (var cycle = 0; cycle < Document.MaxXbrlFactsAttempts + 2; cycle++)
            await Sweep(allowance: 1, interceptor: failure);

        (await Stored(sound)).ReaderVersion.Should().Be(CoverEvidenceWriter.ReaderVersion);
        var failed = await Stored(broken);
        failed.ReaderVersion.Should().Be(0);
        failed.Attempts.Should().Be(Document.MaxXbrlFactsAttempts);
        failure.Loads.Should().Be(Document.MaxXbrlFactsAttempts);
    }

    [Fact]
    public async Task Sweep_CompanyThatCannotBeAsked_HoldsUpNoOther()
    {
        var documents = new List<Document>();
        for (var i = 0; i < 3; i++)
        {
            documents.Add(
                await SeedRead(
                    Seed($"DUAL{i}", $"000000030{i}"),
                    $"000000030{i}-26-000001",
                    new DateOnly(2026, 5, 1)
                )
            );
            await SeedClassEarnings(documents[^1], ClassA);
        }
        var broken = documents.MinBy(document => document.EquityIssuerId);

        await Sweep(allowance: 5, interceptor: new FailWhenAsking(broken.EquityIssuerId));

        (await EvidenceDocuments())
            .Should()
            .BeEquivalentTo(documents.Where(d => d != broken).Select(d => d.Id));
    }

    [Fact]
    public async Task Sweep_AllowanceOfOne_AsksForNoMoreCompaniesThanItNeeds()
    {
        for (var i = 0; i < 6; i++)
        {
            var document = await SeedRead(
                Seed($"DUAL{i}", $"000000030{i}"),
                $"000000030{i}-26-000001",
                new DateOnly(2026, 5, 1)
            );
            await SeedClassEarnings(document, ClassA);
        }
        var usual = new RecordCommands();
        await Sweep(allowance: 0, interceptor: usual);
        var commands = new RecordCommands();

        await Sweep(allowance: 1, interceptor: commands);

        (await EvidenceDocuments()).Should().ContainSingle();
        var factQueries = commands
            .Texts.Where(text => text.Contains("\"FinancialFact\"") && !usual.Texts.Contains(text))
            .ToList();
        factQueries.Should().NotBeEmpty();
        factQueries
            .Should()
            .OnlyContain(
                text => !text.Contains("\"EquityIssuer\""),
                "one company is asked at a time"
            );
        factQueries.Should().HaveCountLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task Sweep_SecondWorkerDuringARead_ReadsNoReportTwice()
    {
        var documents = new List<Document>();
        for (var i = 0; i < 3; i++)
        {
            documents.Add(
                await SeedRead(
                    Seed($"DUAL{i}", $"000000030{i}"),
                    $"000000030{i}-26-000001",
                    new DateOnly(2026, 5, 1)
                )
            );
            await SeedClassEarnings(documents[^1], ClassA);
        }
        var reads = new List<Guid>();
        var hasOverlapped = false;
        var files = new ScriptedFiles(null);
        files.Read = async file =>
        {
            reads.Add(file.Id);
            if (!hasOverlapped)
            {
                hasOverlapped = true;
                await Sweep(allowance: 5, files);
            }
            return file.FileContent.Bytes;
        };

        await Sweep(allowance: 5, files);

        reads.Should().OnlyHaveUniqueItems();
        (await EvidenceDocuments())
            .Should()
            .BeEquivalentTo(documents.Select(document => document.Id));
    }

    // A filing read by the current version whose cover titles its share just "Common".
    private async Task<Document> SeedCommon(string ticker, string cik)
    {
        var document = await SeedReport(
            Seed(ticker, cik),
            $"{cik}-26-000001",
            new DateOnly(2026, 3, 1),
            DocumentType.EightK,
            Cover("Common", null, cik).Replace(">ACME<", $">{ticker}<")
        );
        await Extract(document);
        await Stamp(document);
        return document;
    }

    // What the worker records after a read, a skipped one included.
    private async Task Stamp(Document document)
    {
        await using var context = Fixture.CreateDbContext();
        await context
            .Set<Document>()
            .Where(row => row.Id == document.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(
                    row => row.XbrlFactsVersion,
                    XbrlFactExtractionService.CurrentVersion
                )
            );
    }

    private async Task Change(Document document, Action<Document> change)
    {
        await using var context = Fixture.CreateDbContext();
        change(await context.Set<Document>().SingleAsync(row => row.Id == document.Id));
        await context.SaveChangesAsync();
    }

    private async Task<List<(Guid Document, Guid Capture)>> Proofs()
    {
        await using var reader = Fixture.CreateDbContext();
        var rows = await reader
            .Set<IssuerSecurityRegistration>()
            .Where(row => row.FullTitleDocumentId != null || row.FullTitleXbrlContentId != null)
            .ToListAsync();
        return rows.Select(row => (row.FullTitleDocumentId.Value, row.FullTitleXbrlContentId.Value))
            .ToList();
    }

    private async Task<List<Guid>> ProvenBy()
    {
        await using var reader = Fixture.CreateDbContext();
        return await new IssuerSecurityRegistrationRepository(reader)
            .GetCommonTitlesReadInFull()
            .Select(row => row.FullTitleDocumentId.Value)
            .ToListAsync();
    }

    private async Task<Document> Load(Document document)
    {
        await using var context = Fixture.CreateDbContext();
        return await context
            .Set<Document>()
            .Include(d => d.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .Include(d => d.Issuer)
            .SingleAsync(d => d.Id == document.Id);
    }

    // What XbrlDocumentSetRecaptureService stores: the new capture, or none, with the old file deleted beside it.
    private async Task Recapture(Document document, string envelope, Action<Document> change = null)
    {
        await using var context = Fixture.CreateDbContext();
        var stored = await context
            .Set<Document>()
            .Include(d => d.XbrlContent)
            .SingleAsync(d => d.Id == document.Id);
        var previous = stored.XbrlContent;
        if (envelope == null)
        {
            stored.XbrlStatus = XbrlCaptureStatus.NotPresent;
            stored.XbrlType = null;
            stored.XbrlContent = null;
            stored.XbrlContentId = null;
            stored.XbrlUncompressedSize = null;
        }
        else
        {
            // Added by hand: found through the document alone, a file that has its key counts as stored.
            var capture = Capture(envelope);
            context.Add(capture);
            stored.XbrlContent = capture;
            stored.XbrlUncompressedSize = envelope.Length;
        }
        stored.XbrlFactsVersion = 0;
        change?.Invoke(stored);
        context.Remove(previous);
        await context.SaveChangesAsync();
    }

    private static File Capture(string envelope)
    {
        var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(envelope));
        return new File
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
            Size = compressed.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
        };
    }

    private sealed class ScriptedFiles(Func<File, Task<byte[]>> read) : IFileManager
    {
        public Func<File, Task<byte[]>> Read { get; set; } = read;

        public Task<byte[]> GetContent(File file) => throw new NotSupportedException();

        public Task<File> SaveFile(byte[] content, string fileName, bool protect = false) =>
            throw new NotSupportedException();

        public Task<File> SaveInternalFile(
            byte[] content,
            string name,
            string extension,
            string contentType,
            string tier = null
        ) => throw new NotSupportedException();

        public async Task<Stream> OpenRead(File file) =>
            new MemoryStream(await Read(file), writable: false);

        public void DeleteFile(File file) => throw new NotSupportedException();
    }

    private sealed class MeetAtTheFirstLook : DbCommandInterceptor
    {
        private readonly CountdownEvent _looks = new(2);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("FROM \"IssuerCoverEvidence\"") && !_looks.IsSet)
            {
                _looks.Signal();
                await Task.Run(() => _looks.Wait(TimeSpan.FromSeconds(1)), cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailWhenLoading(Guid documentId) : DbCommandInterceptor
    {
        public int Loads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            // The query that materializes the whole document, as a column its type cannot hold would fail it.
            if (
                command.CommandText.Contains("\"SourceUrl\"")
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, documentId))
            )
            {
                Loads++;
                throw new InvalidCastException("The document cannot be materialized.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailWhenAsking(Guid issuerId) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        ) =>
            command.CommandText.Contains("\"FinancialFact\"")
            && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, issuerId))
                ? throw new TimeoutException("The statement was cancelled.")
                : ValueTask.FromResult(result);
    }

    private sealed class RecordCommands : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private async Task Extract(Document document)
    {
        var loaded = await Load(document);
        try
        {
            await WithService(service => service.Extract(loaded, CancellationToken.None));
        }
        catch (FiscalCalendarEvidencePendingException)
        {
            // The cover is stored before the facts that wait for the calendar.
        }
    }

    private async Task WithService(Func<XbrlFactExtractionService, Task> act)
    {
        await using var context = Fixture.CreateDbContext();
        await act(Service(context, Files()));
    }

    private static XbrlFactExtractionService Service(
        EquiblesFinancialDbContext context,
        IFileManager files
    ) =>
        new(
            ServiceScopeSubstitute.Create(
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
                    typeof(IssuerCoverStatementRepository),
                    new IssuerCoverStatementRepository(context)
                ),
                (
                    typeof(SecTickerDirectoryObservationRepository),
                    new SecTickerDirectoryObservationRepository(context)
                )
            ),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>()
        );

    private async Task Sweep(
        int allowance,
        IFileManager files = null,
        IInterceptor interceptor = null
    )
    {
        await using var context =
            interceptor == null
                ? Fixture.CreateDbContext()
                : Fixture.CreateDbContext(options => options.AddInterceptors(interceptor));
        await using var writes = Fixture.CreateDbContext();
        await using var errors = Fixture.CreateDbContext();
        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(DocumentRepository), new DocumentRepository(context)),
                (typeof(XbrlFactExtractionService), Service(writes, files ?? Files())),
                (
                    typeof(BalanceSheetRefusalGate),
                    new BalanceSheetRefusalGate(
                        ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), writes)),
                        NullLogger<BalanceSheetRefusalGate>()
                    )
                )
            ),
            new ErrorReporter(
                ServiceScopeSubstitute.Create(
                    (typeof(ErrorManager), new ErrorManager(new ErrorRepository(errors)))
                ),
                NullLogger<ErrorReporter>()
            ),
            Options.Create(
                new XbrlFactsExtractionOptions { CoverEvidenceReplayPerCycle = allowance }
            )
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;
    }

    private static IFileManager Files()
    {
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return files;
    }

    private EquityIssuer Seed(string ticker, string cik)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Corp.",
            Cik: cik
        );
        DbContext.Add(issuer);
        return issuer;
    }

    private Task<Document> SeedRead(
        EquityIssuer issuer,
        string accession,
        DateOnly filed,
        DocumentType form = null
    ) =>
        SeedReport(
            issuer,
            accession,
            filed,
            form ?? DocumentType.TenQ,
            Cover("Class A Common Stock", ClassA, issuer.Cik),
            XbrlFactExtractionService.CurrentVersion
        );

    private async Task<Document> SeedReport(
        EquityIssuer issuer,
        string accession,
        DateOnly filed,
        DocumentType form,
        string envelope,
        int version = 0
    )
    {
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = form,
            ReportingDate = filed,
            ReportingForDate = filed.AddMonths(-1),
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = Capture(envelope),
            XbrlUncompressedSize = envelope.Length,
            XbrlFactsVersion = version,
            XbrlFactsAttemptVersion = version,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    // A stored earnings-per-share fact, on a class or for every share.
    private async Task SeedClassEarnings(Document document, string member)
    {
        var concept = await DbContext
            .Set<FinancialConcept>()
            .FirstOrDefaultAsync(c => c.Tag == "EarningsPerShareBasic");
        if (concept == null)
            DbContext.Add(
                concept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "EarningsPerShareBasic",
                }
            );
        List<ParsedXbrlDimension> dimensions =
            member == null
                ? []
                : [new() { Axis = "us-gaap:StatementClassOfStockAxis", Member = member }];
        var key = XbrlDimensionsKey.Compute(dimensions);
        if (
            member != null
            && !await DbContext.Set<FinancialDimensionSet>().AnyAsync(set => set.Key == key)
        )
            DbContext.Add(
                new FinancialDimensionSet
                {
                    Key = key,
                    Members =
                    [
                        new()
                        {
                            DimensionSetKey = key,
                            Axis = dimensions[0].Axis,
                            Member = member,
                        },
                    ],
                }
            );
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConceptId = concept.Id,
                DocumentId = document.Id,
                Unit = "USD/shares",
                Value = 1m,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2026, 1, 1),
                PeriodEnd = new DateOnly(2026, 3, 31),
                FiledDate = document.ReportingDate,
                Form = document.DocumentType,
                AccessionNumber = document.AccessionNumber,
                DimensionsKey = key,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task<IssuerCoverEvidence> Stored(Document document)
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader
            .Set<IssuerCoverEvidence>()
            .Include(row => row.Registrations.OrderBy(r => r.RowNumber))
            .Include(row => row.ShareCounts.OrderBy(r => r.RowNumber))
            .SingleAsync(row => row.DocumentId == document.Id);
    }

    private async Task<List<Guid>> EvidenceDocuments()
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader.Set<IssuerCoverEvidence>().Select(row => row.DocumentId).ToListAsync();
    }

    private async Task<List<(string Symbol, string Title, string Accession)>> LatestRows()
    {
        await using var reader = Fixture.CreateDbContext();
        var rows = await reader
            .Set<IssuerSecurityRegistration>()
            .OrderBy(row => row.TradingSymbol)
            .ToListAsync();
        return rows.Select(row => (row.TradingSymbol, row.Title, row.AccessionNumber)).ToList();
    }

    private async Task<(int Facts, int LatestRows)> FactsAndLatestRows()
    {
        await using var reader = Fixture.CreateDbContext();
        return (
            await reader.Set<FinancialFact>().CountAsync(),
            await reader.Set<IssuerSecurityRegistration>().CountAsync()
        );
    }

    // PostgreSQL gives a row a new xmin whenever it is written, so equal versions mean no write at all.
    private async Task<List<RowVersion>> RowVersions()
    {
        await using var reader = Fixture.CreateDbContext();
        var rows = await reader
            .Database.SqlQueryRaw<string>(
                """
                SELECT "Id" || ' ' || xmin AS "Value" FROM "IssuerCoverEvidence"
                UNION ALL SELECT "Id" || ' ' || xmin FROM "IssuerCoverRegistration"
                UNION ALL SELECT "Id" || ' ' || xmin FROM "IssuerCoverShareCount"
                """
            )
            .ToListAsync();
        return rows.Select(row => row.Split(' '))
            .Select(row => new RowVersion(Guid.Parse(row[0]), row[1]))
            .OrderBy(row => row.Id)
            .ToList();
    }

    private sealed record RowVersion(Guid Id, string Version);

    private static InlineXbrlParseResult ParseFixture(string name) =>
        new InlineXbrlParser().ParseEnvelope(Recorded(name));

    private static string Recorded(string name) =>
        Encoding.UTF8.GetString(
            GzipCompressor.Decompress(
                System.IO.File.ReadAllBytes(Path.Combine(["TestAssets", "Sec", .. name.Split('/')]))
            )
        );

    private static string Cover(string title, string member, string cik = "0000000101") =>
        "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2024\" xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\"><body>"
        + "<ix:header><ix:resources><xbrli:context id=\"C\"><xbrli:entity>"
        + $"<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{cik}</xbrli:identifier>"
        + (
            member == null
                ? ""
                : "<xbrli:segment><xbrldi:explicitMember dimension=\"us-gaap:StatementClassOfStockAxis\">"
                    + $"{member}</xbrldi:explicitMember></xbrli:segment>"
        )
        + "</xbrli:entity><xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate>"
        + "<xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context></ix:resources></ix:header>"
        + $"<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C\">{title}</ix:nonNumeric>"
        + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C\">ACME</ix:nonNumeric></body></html>";
}
