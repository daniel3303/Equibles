using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Errors.BusinessLogic;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Sec;

// The three answers that print document text: search excerpts, keyword blocks and exact lines.
public class DocumentTableOpeningsTests
{
    private static readonly string[] Lines =
    [
        "| | Nine Months Ended | |",
        "| --- | --- | --- |",
        "| | 2031 | 2030 |",
        "| Revenue | 300 | 270 |",
        "| Cost of sales | 40 | 35 |",
        "| Gross profit | 260 | 235 |",
        "| Research | 20 | 15 |",
        "| Selling | 25 | 24 |",
    ];

    private readonly DocumentRepository _documents = Substitute.For<DocumentRepository>([null]);
    private readonly IFileManager _files = Substitute.For<IFileManager>();

    [Fact]
    public async Task BuildContext_ExcerptsInsideATable_PrintOpeningRowsOnceFromOneRead()
    {
        var document = Store(Lines);

        var context = await Rag()
            .BuildContext([Chunk(document, 0, 5, Lines[4]), Chunk(document, 1, 8, Lines[7])]);

        var header = context.IndexOf(
            "     1 │ | | Nine Months Ended | |",
            StringComparison.Ordinal
        );
        header.Should().BeInRange(1, context.IndexOf(Lines[4], StringComparison.Ordinal));
        context
            .LastIndexOf("Nine Months Ended", StringComparison.Ordinal)
            .Should()
            .BeLessThan(header + 40);
        context.Should().Contain("Its opening rows are printed above.");
        await _files.Received(1).GetContent(Arg.Any<File>());
    }

    [Fact]
    public async Task BuildContext_ExcerptOfProse_DoesNotReadTheDocument()
    {
        var document = Store("Revenue grew.");

        await Rag().BuildContext([Chunk(document, 0, 1, "Revenue grew.")]);

        await _files.DidNotReceive().GetContent(Arg.Any<File>());
    }

    [Fact]
    public async Task BuildContext_DocumentTextCannotBeRead_KeepsTheExcerpt()
    {
        var document = Store(Lines);
        _files.GetContent(Arg.Any<File>()).ThrowsAsync(new IOException("store away"));

        var context = await Rag().BuildContext([Chunk(document, 0, 5, Lines[4])]);

        context.Should().Contain(Lines[4]).And.NotContain("Starts inside");
    }

    [Fact]
    public async Task BuildContext_MoreDocumentsThanItReads_SaysTheOpeningWasNotLookedUp()
    {
        var chunks = Enumerable
            .Range(0, 26)
            .Select(_ => Chunk(Store(Lines), 0, 5, Lines[4]))
            .ToList();

        var context = await Rag().BuildContext(chunks);

        context.Split("its opening rows were not looked up").Should().HaveCount(2);
        context.Split("Starts inside the table").Should().HaveCount(26);
    }

    [Fact]
    public void AppendMatchBlocks_BlockStartsInsideATable_PrintsItsOpeningRowsFirst()
    {
        var result = new StringBuilder();

        DocumentKeywordScan.AppendMatchBlocks(result, Lines, [6], "Research", new Document(), null);

        var text = result.ToString();
        text.Should().Contain("     3 │ | | 2031 | 2030 |").And.Contain("[lines 4–5 left out]");
        text.IndexOf("     3 │", StringComparison.Ordinal)
            .Should()
            .BeLessThan(text.IndexOf("     6 │", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(1, false)]
    public async Task ReadDocumentLines_NamesTheTableOnlyWhenTheRangeStartsInsideIt(
        int startLine,
        bool named
    )
    {
        var document = Store(Lines);
        var sut = new DocumentTextTools(
            _documents,
            new ErrorManager(null),
            _files,
            NullLogger<DocumentTextTools>.Instance
        );

        var output = await sut.ReadDocumentLines(document.Id, startLine, 7);

        output
            .Contains("_Line 6 is inside the table that begins on line 1; start there")
            .Should()
            .Be(named);
        output.Split(" │ ").Should().HaveCount(7 - startLine + 2);
    }

    private RagManager Rag() =>
        new(null, null, NullLogger<RagManager>.Instance, null, _documents, _files);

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
        _documents.GetWithContent(document.Id, Arg.Any<CancellationToken>()).Returns(document);
        _documents
            .GetWithContentIncludingFirstSeen(document.Id, Arg.Any<CancellationToken>())
            .Returns(document);
        _files
            .GetContent(document.Content)
            .Returns(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return document;
    }

    private static Chunk Chunk(Document document, int index, int startLine, string content) =>
        new()
        {
            Document = document,
            DocumentId = document.Id,
            Index = index,
            StartPosition = index,
            StartLineNumber = startLine,
            Content = content,
        };
}
