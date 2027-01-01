using System.Reflection;
using System.Text;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.BusinessLogic.Search.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Contracts;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using NSubstitute;

namespace Equibles.UnitTests.Mcp;

public class RagSearchToolsCancellationTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    [Fact]
    public async Task SearchDocuments_MarketWide_PropagatesCancellationTokenToRagManager()
    {
        await using var db = NewDb();
        var rag = Substitute.For<IRagManager>();
        var chunk = new Chunk { Id = Guid.NewGuid(), Content = "match" };
        rag.SearchRelevantChunksDetailed(
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<IReadOnlyCollection<DocumentType>>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<SearchMatch>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChunkSearchOutcome([chunk], false));
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns("context");
        var tools = NewTools(db, rag: rag);
        using var cts = new CancellationTokenSource();

        await tools.SearchDocuments("revenue", cancellationToken: cts.Token);

        await rag.Received(1)
            .SearchRelevantChunksDetailed(
                "revenue",
                5,
                null,
                null,
                null,
                null,
                0,
                true,
                SearchMatch.Ranked,
                cts.Token
            );
        await rag.Received(1)
            .BuildContext(Arg.Any<List<Chunk>>(), true, 0, true, "revenue", cts.Token);
    }

    [Fact]
    public async Task SearchDocuments_TickerScoped_PropagatesCancellationToken()
    {
        await using var db = NewDb();
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple Inc.",
                Cik: "0000320193"
            )
        );
        await db.SaveChangesAsync();
        var rag = Substitute.For<IRagManager>();
        var chunk = new Chunk { Id = Guid.NewGuid(), Content = "match" };
        rag.SearchRelevantChunksByCompanyDetailed(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<IReadOnlyCollection<DocumentType>>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<bool>(),
                Arg.Any<SearchMatch>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChunkSearchOutcome([chunk], false));
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns("context");
        var tools = NewTools(db, rag: rag);
        using var cts = new CancellationTokenSource();

        await tools.SearchDocuments("revenue", ticker: "AAPL", cancellationToken: cts.Token);

        await rag.Received(1)
            .SearchRelevantChunksByCompanyDetailed(
                "revenue",
                "AAPL",
                5,
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                cts.Token
            );
        await rag.Received(1)
            .BuildContext(Arg.Any<List<Chunk>>(), true, 0, true, "revenue", cts.Token);
    }

    [Fact]
    public async Task SearchDocument_SemanticAndExact_PropagateCancellationToken()
    {
        await using var db = NewDb();
        var documentId = Guid.NewGuid();
        var rag = Substitute.For<IRagManager>();
        var chunk = new Chunk
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId,
            Content = "match",
        };
        rag.SearchRelevantChunksByDocumentDetailed(
                Arg.Any<string>(),
                documentId,
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChunkSearchOutcome([chunk], false));
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns("context");
        var docRepo = Substitute.For<DocumentRepository>(db);
        var doc = new Document
        {
            Id = documentId,
            Issuer = new EquityIssuer { Name = "Apple Inc." },
            DocumentType = DocumentType.TenK,
            ReportingDate = new DateOnly(2025, 1, 1),
            Content = new Equibles.Media.Data.Models.File(),
        };
        docRepo
            .GetWithContentIncludingFirstSeen(documentId, Arg.Any<CancellationToken>())
            .Returns(doc);
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(doc.Content).Returns(Encoding.UTF8.GetBytes("revenue grew 10%"));
        var tools = NewTools(db, rag: rag, docRepo: docRepo, fileManager: fileManager);
        using var cts = new CancellationTokenSource();

        await tools.SearchDocument("revenue", documentId, cancellationToken: cts.Token);
        await tools.SearchDocument(
            "revenue",
            documentId,
            searchMode: "exact",
            cancellationToken: cts.Token
        );

        await rag.Received(1)
            .SearchRelevantChunksByDocumentDetailed("revenue", documentId, 5, true, cts.Token);
        await rag.Received(1)
            .BuildContext(Arg.Any<List<Chunk>>(), true, 0, true, "revenue", cts.Token);
        await docRepo.Received(1).GetWithContentIncludingFirstSeen(documentId, cts.Token);
    }

    [Fact]
    public async Task ListFilings_PropagatesCancellationTokenToDocumentServiceAndListingSource()
    {
        await using var db = NewDb();
        var venueIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HBFG",
            Name: "Happy Belly Food Group Inc.",
            MarketCountryCode: "CA",
            MarketIdentifierCode: "XCNQ",
            IdentityState: EquityIdentityState.Verified
        );
        db.Add(venueIssuer);
        await db.SaveChangesAsync();

        var docService = Substitute.For<ISecDocumentService>();
        docService
            .CountDocuments(
                Arg.Any<string>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DocumentType>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(0);
        docService
            .GetRecentDocuments(
                Arg.Any<string>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<DocumentType>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new List<SecDocumentInfo>());
        var listingSource = Substitute.For<IListingFilingSource>();
        listingSource
            .CoversListing(Arg.Any<EquityListing>(), Arg.Any<CancellationToken>())
            .Returns(true);
        listingSource
            .Read(Arg.Any<ListingFilingQuery>(), Arg.Any<CancellationToken>())
            .Returns("listed");
        var tools = NewTools(db, docService: docService, listingSource: listingSource);
        using var cts = new CancellationTokenSource();

        await tools.ListFilings(cancellationToken: cts.Token);
        await tools.ListFilings("XCNQ:HBFG", cancellationToken: cts.Token);

        await docService.Received(1).CountDocuments(null, null, null, null, null, false, cts.Token);
        await docService
            .Received(1)
            .GetRecentDocuments(null, null, null, 10, 1, null, null, false, cts.Token);
        await listingSource.Received(1).CoversListing(Arg.Any<EquityListing>(), cts.Token);
        await listingSource.Received(1).Read(Arg.Any<ListingFilingQuery>(), cts.Token);
    }

    [Theory]
    [InlineData(nameof(RagSearchTools.SearchDocuments))]
    [InlineData(nameof(RagSearchTools.SearchDocument))]
    [InlineData(nameof(RagSearchTools.ListFilings))]
    public void McpToolSchema_OmitsCancellationTokenParameter(string methodName)
    {
        var method = typeof(RagSearchTools).GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Instance
        );
        method.Should().NotBeNull();

        var tool = McpServerTool.Create(method!, _ => null);
        var schema = tool.ProtocolTool.InputSchema.GetRawText();

        schema.Should().NotContain("cancellationToken");
    }

    private static RagSearchTools NewTools(
        EquiblesFinancialDbContext db,
        IRagManager rag = null,
        ISecDocumentService docService = null,
        DocumentRepository docRepo = null,
        IFileManager fileManager = null,
        IListingFilingSource listingSource = null
    ) =>
        new(
            rag ?? Substitute.For<IRagManager>(),
            docService ?? Substitute.For<ISecDocumentService>(),
            new EquityIssuerRepository(db),
            docRepo ?? new DocumentRepository(db),
            fileManager ?? Substitute.For<IFileManager>(),
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<RagSearchTools>.Instance,
            listingFilingSource: listingSource
        );
}
