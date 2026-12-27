using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.Repositories;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.BusinessLogic.Tokenization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The funds a filing declares and their parts of its text, from the save through chunking and a later replacement of
/// the text, against real Postgres.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DocumentFundSectionsTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture),
        IDisposable
{
    private const string Header = """
        <SEC-HEADER>
        <SERIES>
        <SERIES-ID>S000000001
        <SERIES-NAME>Growth Fund
        <CLASS-CONTRACT>
        <CLASS-CONTRACT-ID>C000000001
        <CLASS-CONTRACT-NAME>Class A
        <CLASS-CONTRACT-TICKER-SYMBOL>GRWAX
        </CLASS-CONTRACT>
        </SERIES>
        <SERIES>
        <SERIES-ID>S000000002
        <SERIES-NAME>Value Fund
        </SERIES>
        </SEC-HEADER>
        """;

    private static readonly string Report =
        "Growth Fund\n\n"
        + string.Concat(Enumerable.Repeat("Alpha was the largest position of the year.\n\n", 300))
        + "Value Fund\n\n"
        + string.Concat(Enumerable.Repeat("Beta was the largest position of the year.\n\n", 300))
        + "Notes to Financial Statements\n\nBoth funds are open-end.\n";

    private readonly string _storageRoot = Path.Combine(
        Path.GetTempPath(),
        $"equibles-fund-sections-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_storageRoot))
            Directory.Delete(_storageRoot, recursive: true);
    }

    [Fact]
    public async Task Chunking_FilingForSeveralFunds_StoresTheirPartsAndLeavesTheChunksAsTheyWere()
    {
        var issuer = await SeedIssuer();
        var plain = await SaveAndChunk(issuer, Report, submission: null);
        var filed = await SaveAndChunk(issuer, Report, Header);

        await using var verify = Fixture.CreateDbContext();
        var fund = await verify
            .Set<DocumentFundSeries>()
            .SingleAsync(row => row.SeriesId == "S000000001");
        fund.DocumentId.Should().Be(filed);
        fund.Name.Should().Be("Growth Fund");
        fund.ClassIds.Should().Equal("C000000001");
        fund.ClassNames.Should().Equal("Class A");
        fund.ClassTickers.Should().Equal("GRWAX");
        (await Sections(filed))
            .Should()
            .Equal(
                ("S000000001", 0, Report.IndexOf("Value Fund", StringComparison.Ordinal)),
                (
                    "S000000002",
                    Report.IndexOf("Value Fund", StringComparison.Ordinal),
                    Report.IndexOf("Notes to", StringComparison.Ordinal)
                )
            );

        (await Sections(plain)).Should().BeEmpty();
        (await Chunks(filed)).Should().HaveCountGreaterThan(1).And.Equal(await Chunks(plain));
    }

    [Fact]
    public async Task ReplaceContent_FilingForSeveralFunds_DropsTheirPartsUntilTheNewTextIsChunked()
    {
        var id = await SaveAndChunk(await SeedIssuer(), Report, Header);
        const string corrected = "Cover\n\nValue Fund\n\nGamma\n";

        DbContext.ChangeTracker.Clear();
        await Persistence()
            .ReplaceContent(
                await new DocumentRepository(DbContext).Get(id),
                Encoding.UTF8.GetBytes(corrected)
            );
        (await Sections(id)).Should().BeEmpty();

        await Chunk(id);

        (await Sections(id))
            .Should()
            .Equal(
                (
                    "S000000002",
                    corrected.IndexOf("Value", StringComparison.Ordinal),
                    corrected.Length
                )
            );
    }

    // A text can be cut again without being replaced.
    [Fact]
    public async Task Chunking_SameTextAgain_KeepsOneSetOfParts()
    {
        var id = await SaveAndChunk(await SeedIssuer(), Report, Header);
        var before = await Sections(id);

        DbContext.ChangeTracker.Clear();
        await Persistence().ResetChunks(await new DocumentRepository(DbContext).Get(id));
        await Chunk(id);

        (await Sections(id)).Should().HaveCount(2).And.Equal(before);
    }

    [Fact]
    public async Task Chunking_HeaderWithMissingSiblingSeriesId_RefusesIncompleteDeclaration()
    {
        const string incompleteHeader = """
            <SEC-HEADER>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth Fund
            </SERIES>
            <SERIES>
            <SERIES-NAME>Value Fund
            </SERIES>
            </SEC-HEADER>
            """;

        var id = await SaveAndChunk(await SeedIssuer(), Report, incompleteHeader);

        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<DocumentFundSeries>().AnyAsync(row => row.DocumentId == id))
            .Should()
            .BeFalse();
        (await Sections(id)).Should().BeEmpty();
    }

    private async Task<Guid> SaveAndChunk(EquityIssuer issuer, string text, string submission)
    {
        var known = await DbContext.Set<Document>().Select(document => document.Id).ToListAsync();
        await Persistence()
            .SaveDocument(
                issuer,
                Encoding.UTF8.GetBytes(text),
                "report.txt",
                DocumentType.NCsr,
                new DateOnly(2026, 11, 6),
                new DateOnly(2026, 8, 31),
                "https://example.test/filing",
                accessionNumber: null,
                items: null,
                xbrl: null,
                asFiledHtml: null,
                XbrlCaptureStatus.NotChecked,
                acceptedAt: null,
                asFiledPdf: null,
                submission,
                skipAccessionUnderAnyIssuer: false,
                CancellationToken.None
            );
        var id = await DbContext
            .Set<Document>()
            .Where(document => !known.Contains(document.Id))
            .Select(document => document.Id)
            .SingleAsync();
        await Chunk(id);
        return id;
    }

    private async Task Chunk(Guid id)
    {
        DbContext.ChangeTracker.Clear();
        var processor = new DocumentProcessor(
            new ChunkRepository(DbContext),
            new EmbeddingRepository(DbContext),
            Substitute.For<IEmbeddingClient>(),
            new ChunkingStrategy(new TokenCounter()),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            Files(),
            Substitute.For<ILogger<DocumentProcessor>>()
        );
        await processor.ProcessDocument(await new DocumentRepository(DbContext).Get(id));
    }

    private async Task<List<(string SeriesId, int Start, int End)>> Sections(Guid id)
    {
        await using var verify = Fixture.CreateDbContext();
        var sections = await verify
            .Set<DocumentFundSection>()
            .Where(section => section.DocumentId == id)
            .OrderBy(section => section.StartPosition)
            .ToListAsync();
        return sections
            .Select(section => (section.SeriesId, section.StartPosition, section.EndPosition))
            .ToList();
    }

    private async Task<List<(int Start, int End, string Content)>> Chunks(Guid id)
    {
        await using var verify = Fixture.CreateDbContext();
        var chunks = await verify
            .Set<Chunk>()
            .Where(chunk => chunk.DocumentId == id)
            .OrderBy(chunk => chunk.Index)
            .ToListAsync();
        return chunks
            .Select(chunk => (chunk.StartPosition, chunk.EndPosition, chunk.Content))
            .ToList();
    }

    private async Task<EquityIssuer> SeedIssuer()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "GRWAX",
            Name: "Example Funds",
            Cik: "0001234567"
        );
        await using (var seed = Fixture.CreateDbContext())
        {
            seed.Add(issuer);
            await seed.SaveChangesAsync();
        }
        return await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == issuer.Id);
    }

    private IFileManager Files() =>
        FileManagerTestFactory.Create(
            new FileRepository(DbContext),
            new FileStorageOptions { Enabled = true, RootPath = _storageRoot },
            new PendingBlobDeletionRepository(DbContext)
        );

    private DocumentPersistenceService Persistence() =>
        new(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            Files(),
            new DocumentImageService(
                new DocumentImageRepository(DbContext),
                new FileRepository(DbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>()
        );
}
