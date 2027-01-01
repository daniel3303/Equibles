using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Errors.BusinessLogic;
using Equibles.Mcp;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Captures;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Sec;

// ReadDocumentLines and exact-mode SearchDocument hand a host the line spans their answers printed, and
// nothing when an answer printed no document lines of its own.
public class DocumentTextCaptureTests
{
    private const string SemanticExcerpt = "a passage found by semantic search";

    private readonly DocumentRepository _documents = Substitute.For<DocumentRepository>([null]);
    private readonly IFileManager _files = Substitute.For<IFileManager>();
    private readonly IRagManager _rag = Substitute.For<IRagManager>();

    [Theory]
    [InlineData(2, 4, 2, 4)]
    [InlineData(5, 5, 5, 5)]
    [InlineData(-3, 99, 1, 6)]
    public async Task ReadDocumentLines_RangeInDocument_RecordsTheLinesReturned(
        int startLine,
        int endLine,
        int expectedStart,
        int expectedEnd
    )
    {
        var document = Store("one", "two", "three", "four", "five", "six");

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, startLine, endLine);

        scope
            .Results.Should()
            .Equal(
                new DocumentLinesCapture(
                    document.Id,
                    DocumentType.TenQ,
                    expectedStart,
                    expectedEnd,
                    6
                )
            );
        text.Should().Contain($"lines {expectedStart} to {expectedEnd} of 6:");
    }

    [Fact]
    public async Task ReadDocumentLines_RangeOverTheReadLimit_RecordsTheCutRange()
    {
        var document = Store(Enumerable.Range(1, 2500).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, 101, 2400);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 101, 2100, 2500));
        text.Should()
            .Contain("line 2100")
            .And.NotContain("line 2101")
            .And.Contain("continue with startLine=2101");
    }

    [Fact]
    public async Task ReadDocumentLines_DocumentIdOnly_DefaultsToFirst200LinesWithContinuation()
    {
        var document = Store(Enumerable.Range(1, 350).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 1, 200, 350));
        text.Should()
            .Contain("lines 1 to 200 of 350:")
            .And.Contain("line 1")
            .And.Contain("line 200")
            .And.NotContain("line 201")
            .And.Contain("continue with startLine=201");
    }

    [Fact]
    public async Task ReadDocumentLines_OmittedEndLineReachingEndOfDocument_OmitsContinuationNote()
    {
        var document = Store(Enumerable.Range(1, 120).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 1, 120, 120));
        text.Should().Contain("lines 1 to 120 of 120:").And.NotContain("continue with startLine=");
    }

    [Fact]
    public async Task ReadDocumentLines_StartLineOnly_Reads200LinesFromStartLine()
    {
        var document = Store(Enumerable.Range(1, 500).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, startLine: 201);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 201, 400, 500));
        text.Should()
            .Contain("lines 201 to 400 of 500:")
            .And.Contain("line 201")
            .And.Contain("line 400")
            .And.NotContain("line 401")
            .And.Contain("continue with startLine=401");
    }

    [Fact]
    public async Task ReadDocumentLines_EndLineOnly_StartsAtLineOneWithoutContinuation()
    {
        var document = Store(Enumerable.Range(1, 500).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, endLine: 25);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 1, 25, 500));
        text.Should().Contain("lines 1 to 25 of 500:").And.NotContain("continue with startLine=");
    }

    [Fact]
    public async Task ReadDocumentLines_NonPositiveStartLineWithOmittedEnd_ClampsToOne()
    {
        var document = Store(Enumerable.Range(1, 250).Select(i => $"line {i}").ToArray());

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, startLine: 0);

        scope
            .Results.Should()
            .Equal(new DocumentLinesCapture(document.Id, DocumentType.TenQ, 1, 200, 250));
        text.Should().Contain("lines 1 to 200 of 250:").And.Contain("continue with startLine=201");
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(10)]
    public async Task ReadDocumentLines_StartLineBeyondEndWithOmittedEnd_ReturnsOutOfRangeWithoutOverflow(
        int startLine
    )
    {
        var document = Store("one", "two", "three");

        using var scope = McpResultCapture.Begin();
        var text = await TextTools().ReadDocumentLines(document.Id, startLine: startLine);

        text.Should().Contain("is beyond the end of the document (3 lines).");
        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public void ReadDocumentLines_Signature_MarksStartLineAndEndLineOptional()
    {
        var parameters = typeof(DocumentTextTools)
            .GetMethod(nameof(DocumentTextTools.ReadDocumentLines))!
            .GetParameters();

        parameters.Should().HaveCount(4);
        parameters[0].IsOptional.Should().BeFalse();
        parameters[1].IsOptional.Should().BeTrue();
        parameters[1].DefaultValue.Should().Be(1);
        parameters[2].IsOptional.Should().BeTrue();
        parameters[2].DefaultValue.Should().BeNull();
        parameters[3].ParameterType.Should().Be(typeof(CancellationToken));
        parameters[3].IsOptional.Should().BeTrue();
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(4, 9)]
    [InlineData(-5, 0)]
    public async Task ReadDocumentLines_InvalidRange_RecordsNothing(int startLine, int endLine)
    {
        var document = Store("one", "two", "three");

        using var scope = McpResultCapture.Begin();
        await TextTools().ReadDocumentLines(document.Id, startLine, endLine);

        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadDocumentLines_MissingDocumentOrContent_RecordsNothing()
    {
        var withoutContent = Store("one");
        withoutContent.Content = null;
        var withoutBytes = Store("one");
        _files.GetContent(withoutBytes.Content).Returns((byte[])null);

        using var scope = McpResultCapture.Begin();
        foreach (var id in new[] { Guid.NewGuid(), withoutContent.Id, withoutBytes.Id })
        {
            var text = await TextTools().ReadDocumentLines(id, 1, 1);
            text.Should().StartWith($"Document {id} ");
        }

        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchDocument_ExactSingleMatch_RecordsItsBlock()
    {
        var document = Store("alpha", "beta", "Revenue grew", "gamma", "delta");

        var capture = await CaptureExact(document, "revenue");

        capture.DocumentId.Should().Be(document.Id);
        capture.DocumentType.Should().Be(DocumentType.TenQ);
        capture.Blocks.Should().Equal(new DocumentExactMatchSpan(2, 4, 3));
        capture.TotalMatches.Should().Be(1);
    }

    [Fact]
    public async Task SearchDocument_ExactAdjacentMatches_RecordsOneMergedBlock()
    {
        var document = Store("alpha", "revenue a", "revenue b", "beta", "revenue c", "gamma");

        var capture = await CaptureExact(document, "revenue");

        capture.Blocks.Should().Equal(new DocumentExactMatchSpan(1, 6, 2));
        capture.TotalMatches.Should().Be(3);
    }

    // The first and last blocks sit on the document's edges, where one context line does not exist.
    [Fact]
    public async Task SearchDocument_ExactSeparateMatches_RecordsEachBlockInDocumentOrder()
    {
        var document = Store("revenue a", "b", "c", "d", "revenue e", "f", "g", "h", "revenue i");

        var capture = await CaptureExact(document, "revenue");

        capture
            .Blocks.Should()
            .Equal(
                new DocumentExactMatchSpan(1, 2, 1),
                new DocumentExactMatchSpan(4, 6, 5),
                new DocumentExactMatchSpan(8, 9, 9)
            );
        capture.TotalMatches.Should().Be(3);
    }

    [Fact]
    public async Task SearchDocument_ExactMoreMatchesThanAsked_RecordsShownBlocksAndTheFullCount()
    {
        var document = Store("revenue a", "b", "c", "d", "revenue e", "f", "g", "h", "revenue i");

        var capture = await CaptureExact(document, "revenue", maxResults: 2);

        capture
            .Blocks.Should()
            .Equal(new DocumentExactMatchSpan(1, 2, 1), new DocumentExactMatchSpan(4, 6, 5));
        capture.TotalMatches.Should().Be(3);
    }

    [Theory]
    [InlineData("goodwill", "exact", "No matches found", false)]
    [InlineData("goodwill impairment", "exact", "No matches found", true)]
    [InlineData("revenue", "semantic", SemanticExcerpt, true)]
    [InlineData("revenue", "fuzzy", "Unknown searchMode", false)]
    public async Task SearchDocument_NoExactMatchShown_RecordsNothing(
        string query,
        string searchMode,
        string expectedStart,
        bool showsSemanticExcerpt
    )
    {
        var document = Store("alpha", "revenue grew", "beta");
        StubSemanticSearch(document);

        using var scope = McpResultCapture.Begin();
        var text = await SearchTools().SearchDocument(query, document.Id, searchMode: searchMode);

        text.Should().StartWith(expectedStart);
        text.Contains(SemanticExcerpt).Should().Be(showsSemanticExcerpt);
        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchDocument_ExactMissingDocument_RecordsNothing()
    {
        var id = Guid.NewGuid();

        using var scope = McpResultCapture.Begin();
        var text = await SearchTools().SearchDocument("revenue", id, searchMode: "exact");

        text.Should().Be($"Document {id} not found.");
        scope.Results.Should().BeEmpty();
    }

    private async Task<DocumentExactMatchCapture> CaptureExact(
        Document document,
        string query,
        int maxResults = 5
    )
    {
        using var scope = McpResultCapture.Begin();
        await SearchTools().SearchDocument(query, document.Id, maxResults, searchMode: "exact");
        return scope
            .Results.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<DocumentExactMatchCapture>()
            .Subject;
    }

    private DocumentTextTools TextTools() =>
        new(_documents, new ErrorManager(null), _files, NullLogger<DocumentTextTools>.Instance);

    private RagSearchTools SearchTools() =>
        new(
            _rag,
            Substitute.For<ISecDocumentService>(),
            null,
            _documents,
            _files,
            new ErrorManager(null),
            NullLogger<RagSearchTools>.Instance
        );

    private void StubSemanticSearch(Document document)
    {
        var chunk = new Chunk { Document = document, DocumentId = document.Id };
        _rag.SearchRelevantChunksByDocumentDetailed(
                Arg.Any<string>(),
                document.Id,
                Arg.Any<int>(),
                Arg.Any<bool>()
            )
            .Returns(new ChunkSearchOutcome([chunk], false));
        _rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<bool>(),
                Arg.Any<string>()
            )
            .Returns(SemanticExcerpt);
    }

    private Document Store(params string[] lines)
    {
        var document = new Document
        {
            Id = Guid.NewGuid(),
            Issuer = new EquityIssuer { Name = "Example Corp" },
            DocumentType = DocumentType.TenQ,
            ReportingDate = new DateOnly(2031, 8, 1),
            Content = new File(),
        };
        _documents
            .GetWithContentIncludingFirstSeen(document.Id, Arg.Any<CancellationToken>())
            .Returns(document);
        _files
            .GetContent(document.Content)
            .Returns(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return document;
    }
}
