using System.Text;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A document whose source states no publication date carries the day it was first stored. A host hides
/// its type behind <see cref="Document.FirstSeenFilter"/>, so an ordinary read never meets one, and a
/// read that asks for it by name words the date as first seen.
/// </summary>
public sealed class RagSearchToolsFirstSeenTests : IDisposable
{
    private static readonly DocumentType FirstSeenReport = new(
        "TestFirstSeenReport",
        "Test Report, First Seen",
        hiddenFromFilingLists: true,
        datedByFirstSeen: true
    );

    private readonly EquiblesFinancialDbContext _context;
    private readonly DocumentRepository _documents;
    private readonly IFileManager _files = Substitute.For<IFileManager>();

    public RagSearchToolsFirstSeenTests()
    {
        DocumentType.Register(FirstSeenReport);
        _context = TestDbContextFactory.Create(
            new SecTestModuleConfiguration(),
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new ErrorsModuleConfiguration(),
            new HidingHost()
        );
        _documents = new DocumentRepository(_context);
        _files
            .GetContent(Arg.Any<File>())
            .Returns(Encoding.UTF8.GetBytes("Annual report\nRevenue was 12 million"));
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task OrdinaryReads_NeverMeetAFirstSeenDocument()
    {
        var (filed, firstSeen) = await Seed();

        (await _documents.GetAll().Select(d => d.Id).ToListAsync()).Should().Equal(filed.Id);
        (await _documents.GetByTicker("AAPL").Select(d => d.Id).ToListAsync())
            .Should()
            .Equal(filed.Id);
        (await _documents.GetWithContent(firstSeen.Id)).Should().BeNull();
        // Search passages keep a date of their own, so its text is never queued to be cut into them.
        (await _documents.GetPendingChunkDocumentIds(archive: false).ToListAsync())
            .Should()
            .Equal(filed.Id);
    }

    [Fact]
    public async Task ListFilings_LeavesItOut_AndSaysHowToAskForIt()
    {
        var (filed, firstSeen) = await Seed();

        var result = await Sut().ListFilings("AAPL");

        result.Should().Contain(filed.Id.ToString()).And.Contain("| Filed |");
        result.Should().NotContain(firstSeen.Id.ToString()).And.NotContain("2026-03-12");
        result
            .Should()
            .Contain("1 report(s) whose source states no publication date")
            .And.Contain("documentType 'TestFirstSeenReport'");
    }

    [Fact]
    public async Task ListFilings_AskedForTheType_DatesItAsFirstSeen()
    {
        var (filed, firstSeen) = await Seed();

        var result = await Sut().ListFilings("AAPL", documentType: "TestFirstSeenReport");

        result
            .Should()
            .Contain(firstSeen.Id.ToString())
            .And.Contain("| First seen |")
            .And.Contain("2026-03-12")
            .And.Contain("the day we first stored each file");
        result.Should().NotContain("Filed").And.NotContain(filed.Id.ToString());
    }

    // Stored in the opposite order of the periods they cover: the later period was stored first.
    [Theory]
    [InlineData(null, null, "2026-06-30,2025-12-31")]
    [InlineData("2026-01-01", null, "2026-06-30")]
    [InlineData(null, "2026-01-01", "2025-12-31")]
    [InlineData("2026-12-01", null, "")]
    public async Task ListFilings_OrdersAndBoundsThemByPeriod_NeverByTheDayStored(
        string start,
        string end,
        string periods
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        _context.Add(issuer);
        Stored(issuer, FirstSeenReport, new DateOnly(2026, 12, 20), new DateOnly(2025, 12, 31));
        Stored(issuer, FirstSeenReport, new DateOnly(2026, 9, 1), new DateOnly(2026, 6, 30));
        await _context.SaveChangesAsync();

        foreach (var ticker in new[] { "AAPL", null })
        {
            var result = await Sut()
                .ListFilings(
                    ticker,
                    startDate: start == null ? null : DateTime.Parse(start),
                    endDate: end == null ? null : DateTime.Parse(end),
                    documentType: "TestFirstSeenReport"
                );

            var listed = new[] { "2025-12-31", "2026-06-30" }
                .Where(result.Contains)
                .OrderBy(period => result.IndexOf(period, StringComparison.Ordinal));
            string.Join(',', listed).Should().Be(periods);
            result
                .Contains("applied to the period covered", StringComparison.Ordinal)
                .Should()
                .Be(start != null || end != null);
        }
    }

    [Fact]
    public async Task SearchDocuments_ForTheType_PointsToTheListInsteadOfSayingNoneExist()
    {
        await Seed();

        var result = await Sut()
            .SearchDocuments("Revenue", "AAPL", documentTypes: ["TestFirstSeenReport"]);

        result
            .Should()
            .Contain("ListFilings documentType 'TestFirstSeenReport'")
            .And.NotContain("exist without them");
    }

    // Semantic mode sends such a document to exact mode, so a miss there must not send it back.
    [Fact]
    public async Task AnExactMiss_NeverSuggestsSemanticModeForOne()
    {
        var (filed, firstSeen) = await Seed();

        var missed = await Sut().SearchDocument("dividend", firstSeen.Id, searchMode: "exact");
        var ordinary = await Sut().SearchDocument("dividend", filed.Id, searchMode: "exact");

        missed.Should().Contain("ReadDocumentLines").And.NotContain("semantic");
        ordinary.Should().Contain("searchMode \"semantic\"");
    }

    [Fact]
    public async Task ReadingOne_SaysFirstSeen_NeverFiled()
    {
        var (_, firstSeen) = await Seed();

        var lines = await Text().ReadDocumentLines(firstSeen.Id, 1, 2);
        var exact = await Sut().SearchDocument("Revenue", firstSeen.Id, searchMode: "exact");
        var semantic = await Sut().SearchDocument("Revenue", firstSeen.Id);

        lines.Should().Contain("first seen 2026-03-12").And.Contain("Revenue was 12 million");
        exact.Should().Contain("first seen 2026-03-12").And.Contain("**Revenue** was 12 million");
        semantic.Should().Contain("first seen 2026-03-12").And.Contain("searchMode 'exact'");
        (lines + exact + semantic).Should().NotContain("filed");
    }

    private DocumentTextTools Text() =>
        new(
            _documents,
            new ErrorManager(new ErrorRepository(_context)),
            _files,
            Substitute.For<ILogger<DocumentTextTools>>()
        );

    // The passage index holds nothing for these documents, so a search by meaning comes back empty.
    private RagSearchTools Sut()
    {
        var index = Substitute.For<IRagManager>();
        index
            .SearchRelevantChunksByDocumentDetailed(default, default)
            .ReturnsForAnyArgs(new ChunkSearchOutcome([], false));
        return new(
            index,
            new SecDocumentService(_documents, Substitute.For<ILogger<SecDocumentService>>()),
            new EquityIssuerRepository(_context),
            _documents,
            _files,
            new ErrorManager(new ErrorRepository(_context)),
            Substitute.For<ILogger<RagSearchTools>>()
        );
    }

    private async Task<(Document Filed, Document FirstSeen)> Seed()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        _context.Add(issuer);
        var filed = Stored(issuer, DocumentType.TenK, new DateOnly(2026, 2, 2));
        var firstSeen = Stored(issuer, FirstSeenReport, new DateOnly(2026, 3, 12));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return (filed, firstSeen);
    }

    private Document Stored(
        EquityIssuer issuer,
        DocumentType type,
        DateOnly date,
        DateOnly? period = null
    )
    {
        var file = new File
        {
            Name = "report",
            Extension = "md",
            ContentType = "text/markdown",
            Size = 100,
        };
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            DocumentType = type,
            ReportingDate = date,
            ReportingForDate = period ?? new DateOnly(2025, 12, 31),
            LineCount = 2,
            Content = file,
            ContentId = file.Id,
        };
        _context.AddRange(file, document);
        return document;
    }

    private sealed class HidingHost : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) =>
            builder
                .Entity<Document>()
                .HasQueryFilter(
                    Document.FirstSeenFilter,
                    document => document.DocumentType != FirstSeenReport
                );
    }
}
