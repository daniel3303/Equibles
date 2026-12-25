using System.Globalization;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.Mcp.Server;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A search inside one document splits, reads and ranks text in memory as the BM25 index does.
/// Both are asked here about the same recorded passages, so a version of the index extension that
/// splits or scores text differently fails these tests.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class OneDocumentSearchIndexParityTests : ParadeDbMcpTestBase
{
    // Plain words, figures and the signs people type in and around them. A bare number below 14 is
    // left out: the index also reads one as a row's place in the table.
    private static readonly string[] Questions =
    [
        "goodwill impairment",
        "Goodwill impairment goodwill",
        "impairment impairment Impairment",
        "comparable restaurant sales",
        "U.S. comparable restaurant sales",
        "US comparable restaurant sales",
        "restaurant-level operating margin",
        "Restaurant-level operating margin, Outback",
        "restaurant level operating margin",
        "non-GAAP measures",
        "Non-GAAP financial measures; reconciliation",
        "adjusted diluted earnings per share",
        "what was the effective income tax rate?",
        "How did the company explain higher labor costs?",
        "explain the main drivers of commodity inflation in 2026",
        "foreign currency forward contracts",
        "franchise revenues, royalties and fees",
        "company-owned restaurants Brazil",
        "system-wide sales Brazil",
        "forward-looking statements",
        "“forward-looking statements”",
        "‘guidance’ or outlook…",
        "guidance!",
        "Q4 2025 results",
        "thirteen weeks ended December 28, 2025",
        "$185M capital expenditures",
        "4.5% commodity inflation",
        "2.5%",
        "0.70",
        "1,450 restaurants",
        "Fleming’s Prime Steakhouse",
        "Fleming's Prime Steakhouse",
        "Carrabba’s Italian Grill–Bonefish",
        "Hong Kong/China",
        "17-20 franchised restaurants",
        "www.bloominbrands.com",
        "cash and debt",
        "debt, less cash=net debt",
        "SG&A expenses",
        "S&P 500 restaurant",
        "R&D",
        "revenue&&growth",
        "year-over-year traffic",
        "wine/beer sales",
        "#1 steakhouse",
        "10-K",
        "BLMN",
        "blmn total revenues",
        "EightK outlook",
        "income",
        "the",
        "the loss of the company",
        "loss from continuing operations and discontinued operations",
        "weighted average shares outstanding",
        "Umsatzerlöse Brazil",
        "売上高",
        "supercalifragilistic",
        "supercalifragilistic restaurants",
    ];

    public OneDocumentSearchIndexParityTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task IndexWords_RecordedPassagesInFiveLanguages_AreTheWordsOfTheIndex()
    {
        string[] texts =
        [
            .. Recorded<string[]>("bloomin-brands-8k.json"),
            .. Recorded<Dictionary<string, string>>("four-languages.json").Values,
            "İstanbul Σίσυφος GROẞ Ünïcödé 👍 ☀ ☎ → iPhone® 10½ m² №5 เงินปันผล",
            "AT&T's 10-K: 1,234.56 year-over-year segment:cloud us-gaap_Revenue x.y_z",
        ];
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();

        foreach (var text in texts)
        {
            await using var split = new NpgsqlCommand(
                "SELECT @text::pdb.unicode_words::text[]",
                connection
            );
            split.Parameters.AddWithValue("text", text);

            IndexWords.Of(text).ToList().Should().Equal((string[])await split.ExecuteScalarAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rank_RecordedFiling_FindsAndOrdersAsTheIndex(bool everyWord)
    {
        var document = await SeedFiling();
        var passages = DbContext.Set<Chunk>().OrderBy(chunk => chunk.Index).ToList();
        var counts = CountsOf(passages);
        var index = new ChunkRepository(DbContext);

        foreach (var question in Questions)
        {
            var query = PlainQuery.Read(question);
            query.Should().NotBeNull("\"{0}\" is read in memory", question);
            var scores = PassageRanking
                .Rank(passages, query, counts)
                .Where(passage => passage.HoldsAll || !everyWord)
                .ToDictionary(passage => passage.Passage.Index, passage => passage.Score);
            var found = await index.HybridSearch(
                question,
                maxResults: 100,
                documentId: document.Id,
                conjunctive: everyWord
            );

            var byIndex = found.Select(chunk => chunk.Index).ToList();
            byIndex.Should().BeEquivalentTo(scores.Keys, "both read \"{0}\"", question);
            // The index scores in single precision, so equal scores here may differ there.
            byIndex
                .Zip(byIndex.Skip(1))
                .Should()
                .OnlyContain(
                    pair => scores[pair.Second] <= scores[pair.First] + 0.0001,
                    "both rank \"{0}\"",
                    question
                );
        }
    }

    // What the index makes of three signs people type between words, and what they mean by them.
    [Theory]
    [InlineData(
        "Adjustments: goodwill impairment",
        "impairment",
        "Adjustments goodwill impairment"
    )]
    [InlineData("goodwill impairment:", "goodwill", "goodwill impairment")]
    [InlineData("income - margin", "income NOT margin", "income margin")]
    [InlineData("Steakhouse & Grill", "supercalifragilistic", "Steakhouse Grill")]
    public async Task Search_SignBetweenWords_ReadAsMeantInsteadOfAsSyntax(
        string question,
        string readByTheIndex,
        string meant
    )
    {
        var document = await SeedFiling();
        var counts = CountsOf(DbContext.Set<Chunk>().ToList());
        var index = new ChunkRepository(DbContext);
        async Task<List<int>> Indexed(string text) =>
            [
                .. (await index.HybridSearch(text, 100, documentId: document.Id))
                    .Select(chunk => chunk.Index)
                    .Order(),
            ];

        var results = await HybridChunkSearcherFactory
            .Bm25Only(DbContext, counts)
            .Search(question, 100, documentId: document.Id);

        results.Select(chunk => chunk.Index).Order().Should().Equal(await Indexed(meant));
        (await Indexed(question)).Should().Equal(await Indexed(readByTheIndex));
        (await Indexed(meant)).Should().NotEqual(await Indexed(readByTheIndex));
    }

    [Fact]
    public async Task Search_AsTheMcpServerRegistersIt_RanksInMemory()
    {
        var document = await SeedFiling();
        await using var server = new McpServerFixture(Fixture);

        await FindsWhatOnlyMemoryDoes(server.Services, document);
    }

    [Fact]
    public async Task Search_AsTheWebAppRegistersIt_RanksInMemory()
    {
        var document = await SeedFiling();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:DefaultConnection"] = Fixture.ConnectionString;
        Equibles.Web.Program.ConfigureServices(builder);
        await using var host = builder.Build();

        await FindsWhatOnlyMemoryDoes(host.Services, document);
    }

    // A sign standing alone keeps the index from finding anything, so an answer shows that the host
    // registered a word list and that the list shipped here can be read.
    private static async Task FindsWhatOnlyMemoryDoes(IServiceProvider services, Document document)
    {
        await using var scope = services.CreateAsyncScope();
        var searcher = scope.ServiceProvider.GetRequiredService<HybridChunkSearcher>();
        Task<List<Chunk>> Search() =>
            searcher.Search("Steakhouse & Grill", 5, documentId: document.Id);

        // A new host builds its data model within the first read, whose time limit may then pass.
        await Search();

        (await Search()).Should().NotBeEmpty();
    }

    // The index weighs a word by the passages it holds: in this test the filing's own.
    private static PassageWordCounts CountsOf(List<Chunk> passages)
    {
        var words = passages.Select(chunk => IndexWords.Of(chunk.Content).ToList()).ToList();
        var counts = new StringBuilder("// The filing's own passages\n").Append(
            CultureInfo.InvariantCulture,
            $"""
            passages {passages.Count}
            words {words.Average(passage => passage.Count)}
            unlisted {Math.Log(1 + (passages.Count + 0.5) / 0.5)}

            """
        );
        foreach (
            var (word, with) in words.SelectMany(passage => passage.Distinct()).CountBy(w => w)
        )
            counts.Append(CultureInfo.InvariantCulture, $"{with} {word}\n");
        return PassageWordCounts.Read(new StringReader(counts.ToString()));
    }

    private async Task<Document> SeedFiling()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BLMN",
            Name: "Bloomin' Brands, Inc.",
            Cik: "1546417"
        );
        var fileContent = new FileContent { Bytes = "placeholder"u8.ToArray() };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = fileContent.Bytes.Length,
            FileContent = fileContent,
        };
        fileContent.FileId = file.Id;
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = new DateOnly(2026, 2, 25),
            ReportingForDate = new DateOnly(2026, 2, 25),
            LineCount = 1,
        };
        DbContext.AddRange(stock, file, document);
        DbContext.AddRange(
            Recorded<string[]>("bloomin-brands-8k.json")
                .Select(
                    (text, index) =>
                        new Chunk
                        {
                            Document = document,
                            DocumentId = document.Id,
                            Index = index,
                            StartPosition = index,
                            EndPosition = index + text.Length,
                            StartLineNumber = index + 1,
                            Content = text,
                            DocumentType = document.DocumentType,
                            Ticker = stock.Presentation.Listing.Ticker,
                            ReportingDate = document.ReportingDate.ToDateTime(
                                TimeOnly.MinValue,
                                DateTimeKind.Utc
                            ),
                        }
                )
        );
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static T Recorded<T>(string file) =>
        JsonSerializer.Deserialize<T>(
            System.IO.File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "Passages", file)
            )
        );
}
