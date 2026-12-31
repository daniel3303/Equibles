using System.Text;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Mcp;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Captures;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Sec;

public class DocumentMetadataAnnotatorTests
{
    private readonly DocumentRepository _documents = Substitute.For<DocumentRepository>([null]);
    private readonly IFileManager _files = Substitute.For<IFileManager>();

    [Fact]
    public async Task BuildContext_BatchesDistinctDocumentsOnceAndEmitsBelowDocumentLine()
    {
        var docA = MakeDocument("Alpha Corp", DocumentType.TenK);
        var docB = MakeDocument("Beta Corp", DocumentType.TenQ);
        var chunks = new List<Chunk>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Index = 0,
                StartPosition = 0,
                DocumentId = docA.Id,
                Document = docA,
                Content = "First excerpt A",
            },
            new()
            {
                Id = Guid.NewGuid(),
                Index = 1,
                StartPosition = 100,
                DocumentId = docA.Id,
                Document = docA,
                Content = "Second excerpt A",
            },
            new()
            {
                Id = Guid.NewGuid(),
                Index = 0,
                StartPosition = 0,
                DocumentId = docB.Id,
                Document = docB,
                Content = "Excerpt B",
            },
        };

        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns(
                new Dictionary<Guid, string>
                {
                    [docA.Id] = "Source reference: ref-A",
                    [docB.Id] = "   ",
                }
            );
        var rag = new RagManager(
            null,
            null,
            NullLogger<RagManager>.Instance,
            metadataAnnotator: annotator
        );

        var text = await rag.BuildContext(chunks, includeDocumentIds: true);

        await annotator
            .Received(1)
            .Annotate(
                Arg.Is<IReadOnlyList<Document>>(docs =>
                    docs.Select(d => d.Id).SequenceEqual(new[] { docA.Id, docB.Id })
                ),
                Arg.Any<CancellationToken>()
            );
        text.Should()
            .Contain($"(ID: {docA.Id})\nSource reference: ref-A\n")
            .And.NotContain("Source reference:    ");
    }

    [Fact]
    public async Task BuildContext_WithoutDocumentIds_DoesNotInvokeAnnotator()
    {
        var doc = MakeDocument("Alpha Corp", DocumentType.TenK);
        var chunks = new List<Chunk>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Index = 0,
                DocumentId = doc.Id,
                Document = doc,
                Content = "Excerpt A",
            },
        };
        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        var rag = new RagManager(
            null,
            null,
            NullLogger<RagManager>.Instance,
            metadataAnnotator: annotator
        );

        await rag.BuildContext(chunks, includeDocumentIds: false);

        await annotator.DidNotReceiveWithAnyArgs().Annotate(default, default);
    }

    [Fact]
    public async Task BuildContext_WhenAnnotatorThrows_DegradesGracefullyWithoutFailing()
    {
        var doc = MakeDocument("Alpha Corp", DocumentType.TenK);
        var chunks = new List<Chunk>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Index = 0,
                DocumentId = doc.Id,
                Document = doc,
                Content = "Excerpt A",
            },
        };
        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<Guid, string>>>(_ =>
                throw new InvalidOperationException("store unavailable")
            );
        var rag = new RagManager(
            null,
            null,
            NullLogger<RagManager>.Instance,
            metadataAnnotator: annotator
        );

        var text = await rag.BuildContext(chunks, includeDocumentIds: true);

        text.Should().Contain("Excerpt A").And.Contain($"(ID: {doc.Id})");
    }

    [Fact]
    public async Task ReadDocumentLines_EmitsAnnotationBelowHeaderAndPreservesCapture()
    {
        var doc = Store("line one", "line two", "line three");
        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [doc.Id] = "Source reference: ref-123" });
        var tools = new DocumentTextTools(
            _documents,
            new ErrorManager(null),
            _files,
            NullLogger<DocumentTextTools>.Instance,
            metadataAnnotator: annotator
        );

        using var scope = McpResultCapture.Begin();
        var text = await tools.ReadDocumentLines(doc.Id, 1, 2);

        text.Should()
            .Contain("lines 1 to 2 of 3:")
            .And.Contain("Source reference: ref-123")
            .And.Contain("line one");
        scope.Results.Should().Equal(new DocumentLinesCapture(doc.Id, DocumentType.TenQ, 1, 2, 3));
    }

    [Fact]
    public async Task SearchDocumentExact_EmitsAnnotationBelowHeaderAndPreservesCapture()
    {
        var doc = Store("alpha", "revenue grew strongly", "omega");
        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [doc.Id] = "Source reference: ref-456" });
        var tools = new RagSearchTools(
            Substitute.For<IRagManager>(),
            Substitute.For<ISecDocumentService>(),
            null,
            _documents,
            _files,
            new ErrorManager(null),
            NullLogger<RagSearchTools>.Instance,
            metadataAnnotator: annotator
        );

        using var scope = McpResultCapture.Begin();
        var text = await tools.SearchDocument("revenue", doc.Id, searchMode: "exact");

        text.Should().Contain("Source reference: ref-456").And.Contain("**revenue** grew strongly");
        scope.Results.Should().ContainSingle().Which.Should().BeOfType<DocumentExactMatchCapture>();
    }

    [Fact]
    public async Task ReadDocumentLines_AnnotatorCancellation_Propagates()
    {
        var doc = Store("line one");
        using var cts = new CancellationTokenSource();
        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<Guid, string>>>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        var tools = new DocumentTextTools(
            _documents,
            new ErrorManager(null),
            _files,
            NullLogger<DocumentTextTools>.Instance,
            metadataAnnotator: annotator
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tools.ReadDocumentLines(doc.Id, 1, 1, cts.Token)
        );
    }

    [Fact]
    public async Task SearchDocuments_MultiCompany_BatchesAnnotatorOnceAcrossAllCompanies()
    {
        await using var db = NewDb();
        var alpha = SeedUsIssuer(db, "Alpha Corp", "ALPH");
        var beta = SeedUsIssuer(db, "Beta Corp", "BETA");
        var gamma = SeedUsIssuer(db, "Gamma Corp", "GAMM");

        var docA = MakeDocumentForIssuer(alpha, DocumentType.TenK);
        var docB = MakeDocumentForIssuer(beta, DocumentType.TenQ);
        var docC = MakeDocumentForIssuer(gamma, DocumentType.TenK);

        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns(
                new Dictionary<Guid, string>
                {
                    [docA.Id] = "Event ID: evt-A",
                    [docB.Id] = "Event ID: evt-B",
                    [docC.Id] = "Event ID: evt-C",
                }
            );
        var realRag = new RagManager(
            null,
            null,
            NullLogger<RagManager>.Instance,
            metadataAnnotator: annotator
        );
        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margins",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                Arg.Any<int>(),
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new List<CompanySearchResult>
                {
                    new("ALPH", [MakeChunk(docA, "Alpha margin expansion")]),
                    new("BETA", [MakeChunk(docB, "Beta margin commentary")]),
                    new("GAMM", [MakeChunk(docC, "Gamma margin outlook")]),
                }
            );
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<Guid, string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                realRag.BuildContext(
                    call.ArgAt<List<Chunk>>(0),
                    call.ArgAt<bool>(1),
                    call.ArgAt<int>(2),
                    call.ArgAt<bool>(3),
                    call.ArgAt<string>(4),
                    call.ArgAt<IReadOnlyDictionary<Guid, string>>(5),
                    call.ArgAt<CancellationToken>(6)
                )
            );

        var tools = new RagSearchTools(
            rag,
            Substitute.For<ISecDocumentService>(),
            new EquityIssuerRepository(db),
            new DocumentRepository(db),
            _files,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<RagSearchTools>.Instance,
            metadataAnnotator: annotator
        );

        var text = await tools.SearchDocuments(
            "margins",
            maxResults: 6,
            tickers: ["ALPH", "BETA", "GAMM"]
        );

        await annotator
            .Received(1)
            .Annotate(
                Arg.Is<IReadOnlyList<Document>>(docs =>
                    docs.Select(d => d.Id).SequenceEqual(new[] { docA.Id, docB.Id, docC.Id })
                ),
                Arg.Any<CancellationToken>()
            );
        text.Should()
            .Contain($"(ID: {docA.Id})\nEvent ID: evt-A\n")
            .And.Contain($"(ID: {docB.Id})\nEvent ID: evt-B\n")
            .And.Contain($"(ID: {docC.Id})\nEvent ID: evt-C\n");
    }

    [Fact]
    public async Task SearchDocuments_MultiCompany_WhenAnnotatorThrows_DegradesOnceWithoutRetryingPerCompany()
    {
        await using var db = NewDb();
        var alpha = SeedUsIssuer(db, "Alpha Corp", "ALPH");
        var beta = SeedUsIssuer(db, "Beta Corp", "BETA");
        var docA = MakeDocumentForIssuer(alpha, DocumentType.TenK);
        var docB = MakeDocumentForIssuer(beta, DocumentType.TenQ);

        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<Guid, string>>>(_ =>
                throw new InvalidOperationException("store unavailable")
            );
        var realRag = new RagManager(
            null,
            null,
            NullLogger<RagManager>.Instance,
            metadataAnnotator: annotator
        );
        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margins",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                Arg.Any<int>(),
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new List<CompanySearchResult>
                {
                    new("ALPH", [MakeChunk(docA, "Alpha margin expansion")]),
                    new("BETA", [MakeChunk(docB, "Beta margin commentary")]),
                }
            );
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<Guid, string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                realRag.BuildContext(
                    call.ArgAt<List<Chunk>>(0),
                    call.ArgAt<bool>(1),
                    call.ArgAt<int>(2),
                    call.ArgAt<bool>(3),
                    call.ArgAt<string>(4),
                    call.ArgAt<IReadOnlyDictionary<Guid, string>>(5),
                    call.ArgAt<CancellationToken>(6)
                )
            );

        var tools = new RagSearchTools(
            rag,
            Substitute.For<ISecDocumentService>(),
            new EquityIssuerRepository(db),
            new DocumentRepository(db),
            _files,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<RagSearchTools>.Instance,
            metadataAnnotator: annotator
        );

        var text = await tools.SearchDocuments("margins", maxResults: 4, tickers: ["ALPH", "BETA"]);

        await annotator
            .Received(1)
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>());
        text.Should().Contain("Alpha margin expansion").And.Contain("Beta margin commentary");
    }

    [Fact]
    public async Task SearchDocuments_MultiCompany_WhenAnnotatorCancels_PropagatesCancellation()
    {
        await using var db = NewDb();
        var alpha = SeedUsIssuer(db, "Alpha Corp", "ALPH");
        var docA = MakeDocumentForIssuer(alpha, DocumentType.TenK);
        using var cts = new CancellationTokenSource();

        var annotator = Substitute.For<IDocumentMetadataAnnotator>();
        annotator
            .Annotate(Arg.Any<IReadOnlyList<Document>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<Guid, string>>>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margins",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                Arg.Any<int>(),
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new List<CompanySearchResult>
                {
                    new("ALPH", [MakeChunk(docA, "Alpha margin expansion")]),
                }
            );

        var tools = new RagSearchTools(
            rag,
            Substitute.For<ISecDocumentService>(),
            new EquityIssuerRepository(db),
            new DocumentRepository(db),
            _files,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<RagSearchTools>.Instance,
            metadataAnnotator: annotator
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tools.SearchDocuments(
                "margins",
                maxResults: 4,
                tickers: ["ALPH"],
                cancellationToken: cts.Token
            )
        );
    }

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

    private static EquityIssuer SeedUsIssuer(
        EquiblesFinancialDbContext db,
        string name,
        string ticker
    )
    {
        var issuer = new EquityIssuer { Name = name };
        var security = new EquitySecurity { Issuer = issuer };
        var listing = new EquityListing
        {
            Security = security,
            Ticker = ticker,
            MarketIdentifierCode = "XNAS",
            MarketCountryCode = "US",
            Active = true,
            IsDirectoryListed = true,
        };
        security.Listings.Add(listing);
        issuer.Securities.Add(security);
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = listing };
        db.Set<EquityIssuer>().Add(issuer);
        db.SaveChanges();
        return issuer;
    }

    private static Document MakeDocumentForIssuer(EquityIssuer issuer, DocumentType type) =>
        new()
        {
            Id = Guid.NewGuid(),
            Issuer = issuer,
            DocumentType = type,
            ReportingDate = new DateOnly(2026, 11, 1),
        };

    private static Chunk MakeChunk(Document doc, string content) =>
        new()
        {
            Id = Guid.NewGuid(),
            Index = 0,
            StartPosition = 0,
            DocumentId = doc.Id,
            Document = doc,
            Content = content,
        };

    private static Document MakeDocument(string companyName, DocumentType type) =>
        new()
        {
            Id = Guid.NewGuid(),
            Issuer = new EquityIssuer { Name = companyName },
            DocumentType = type,
            ReportingDate = new DateOnly(2026, 11, 1),
        };

    private Document Store(params string[] lines)
    {
        var document = MakeDocument("Example Corp", DocumentType.TenQ);
        document.Content = new File();
        _documents
            .GetWithContentIncludingFirstSeen(document.Id, Arg.Any<CancellationToken>())
            .Returns(document);
        _files
            .GetContent(document.Content)
            .Returns(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return document;
    }
}
