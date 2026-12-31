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
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Mcp;

public class RagSearchToolsMultiCompanyTests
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

    private static EquityIssuer SeedUsIssuer(
        EquiblesFinancialDbContext db,
        string name,
        params string[] tickers
    )
    {
        var issuer = new EquityIssuer { Name = name };
        var security = new EquitySecurity { Issuer = issuer };
        EquityListing primary = null;
        foreach (var ticker in tickers)
        {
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
            primary ??= listing;
        }
        issuer.Securities.Add(security);
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = primary };
        db.Set<EquityIssuer>().Add(issuer);
        db.SaveChanges();
        return issuer;
    }

    private static RagSearchTools NewTools(
        EquiblesFinancialDbContext db,
        IRagManager rag = null,
        ISecDocumentService docService = null
    ) =>
        new(
            rag ?? Substitute.For<IRagManager>(),
            docService ?? Substitute.For<ISecDocumentService>(),
            new EquityIssuerRepository(db),
            new DocumentRepository(db),
            Substitute.For<IFileManager>(),
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<RagSearchTools>.Instance
        );

    [Fact]
    public async Task SearchDocuments_TickersWithTicker_ReturnsConflictError()
    {
        await using var db = NewDb();
        var tools = NewTools(db);

        var result = await tools.SearchDocuments("margin", ticker: "AAPL", tickers: ["MSFT"]);

        result.Should().Be("ticker and tickers cannot be combined.");
    }

    [Fact]
    public async Task SearchDocuments_TickersWithExcludeTickers_ReturnsConflictError()
    {
        await using var db = NewDb();
        var tools = NewTools(db);

        var result = await tools.SearchDocuments(
            "margin",
            excludeTickers: ["AAPL"],
            tickers: ["MSFT"]
        );

        result.Should().Be("tickers and excludeTickers cannot be combined.");
    }

    [Fact]
    public async Task SearchDocuments_TickersOverLimit_RefusesWithoutCutting()
    {
        await using var db = NewDb();
        var rag = Substitute.For<IRagManager>();
        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments(
            "margin",
            tickers: ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K"]
        );

        result.Should().Contain("At most 10 tickers");
        await rag.DidNotReceiveWithAnyArgs()
            .SearchRelevantChunksDetailed(default, default, default, default, default, default);
        await rag.DidNotReceiveWithAnyArgs()
            .SearchRelevantChunksByCompaniesDetailed(default, default, default);
    }

    [Fact]
    public async Task SearchDocuments_TickersContainingOnlyBlanks_ErrorsAndNeverWidensMarketWide()
    {
        await using var db = NewDb();
        var rag = Substitute.For<IRagManager>();
        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments("margin", tickers: [" ", ""]);

        result.Should().Be("tickers cannot contain blank entries.");
        await rag.DidNotReceiveWithAnyArgs()
            .SearchRelevantChunksDetailed(default, default, default, default, default, default);
    }

    [Fact]
    public async Task SearchDocuments_TickersDeduplicatesAliasesByIssuerAndReportsEveryOutcome()
    {
        await using var db = NewDb();
        SeedUsIssuer(db, "Alphabet Inc.", "GOOG", "GOOGL");
        SeedUsIssuer(db, "Advanced Micro Devices", "AMD");
        SeedUsIssuer(db, "Intel Corporation", "INTC");

        var rag = Substitute.For<IRagManager>();
        var googChunk = new Chunk { Id = Guid.NewGuid(), Content = "Alphabet AI capex" };
        rag.SearchRelevantChunksByCompaniesDetailed(
                "AI capex",
                Arg.Is<IReadOnlyList<CompanySearchTarget>>(t =>
                    t.Select(x => x.Ticker).SequenceEqual(new[] { "GOOG", "AMD", "INTC" })
                ),
                2,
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
                    new("GOOG", [googChunk]),
                    new("AMD", []),
                    new("INTC", [], Incomplete: true, TimedOut: true),
                }
            );
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                true,
                0,
                true,
                "AI capex",
                Arg.Any<CancellationToken>()
            )
            .Returns(
                "Relevant financial document excerpts:\n\n## Alphabet Inc. (GOOG)\nCapex text\n"
            );

        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments(
            "AI capex",
            maxResults: 6,
            tickers: ["GOOG", "GOOGL", "AMD", "INTC", "ZZZZ"]
        );

        result.Should().Contain("Alphabet Inc. (GOOG)");
        result.Should().Contain("- GOOG: 1 excerpt(s)");
        result.Should().Contain("- AMD: no matching excerpts");
        result.Should().Contain("- INTC: not searched or timed out");
        result.Should().Contain("- GOOGL: same issuer as GOOG (searched once)");
        result.Should().Contain("**Not found:**").And.Contain("- ZZZZ:");
    }

    [Fact]
    public async Task SearchDocuments_AllTickersUnknown_ReturnsErrorWithoutSearching()
    {
        await using var db = NewDb();
        var rag = Substitute.For<IRagManager>();
        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments("margin", tickers: ["ZZZZ", "YYYY"]);

        result.Should().Contain("ZZZZ").And.Contain("YYYY");
        await rag.DidNotReceiveWithAnyArgs()
            .SearchRelevantChunksByCompaniesDetailed(default, default, default);
    }

    [Fact]
    public async Task SearchDocuments_AllCompaniesTimedOut_ReturnsTimeoutFault()
    {
        await using var db = NewDb();
        SeedUsIssuer(db, "Apple Inc.", "AAPL");
        SeedUsIssuer(db, "Microsoft Corp.", "MSFT");
        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                Arg.Any<int>(),
                Arg.Any<IReadOnlyCollection<DocumentType>>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<bool>(),
                Arg.Any<SearchMatch>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new List<CompanySearchResult>
                {
                    new("AAPL", [], Incomplete: true, TimedOut: true),
                    new("MSFT", [], Incomplete: true, TimedOut: true),
                }
            );
        var tools = NewTools(db, rag);

        var act = () => tools.SearchDocuments("margin", tickers: ["AAPL", "MSFT"]);

        await act.Should().ThrowAsync<McpToolFaultException>();
    }

    [Fact]
    public async Task SearchDocuments_DefaultSplitOvershoot_TrimsRoundRobinToMaxResultsAndReportsTrimmedCounts()
    {
        await using var db = NewDb();
        var symbols = Enumerable.Range(1, 10).Select(i => $"T{i:00}").ToArray();
        foreach (var symbol in symbols)
            SeedUsIssuer(db, $"Company {symbol}", symbol);

        var rag = Substitute.For<IRagManager>();
        var results = symbols
            .Select(symbol => new CompanySearchResult(
                symbol,
                Enumerable
                    .Range(1, 3)
                    .Select(rank => new Chunk
                    {
                        Id = Guid.NewGuid(),
                        Content = $"{symbol} hit {rank}",
                    })
                    .ToList()
            ))
            .ToList();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margin",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                3,
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(results);
        var renderedCounts = new List<int>();
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                true,
                0,
                true,
                "margin",
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var chunks = call.Arg<List<Chunk>>();
                renderedCounts.Add(chunks.Count);
                return "Relevant financial document excerpts:\n\n"
                    + string.Join("\n", chunks.Select(c => c.Content))
                    + "\n";
            });

        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments("margin", maxResults: 25, tickers: symbols);

        renderedCounts.Sum().Should().Be(25);
        renderedCounts.Should().Equal(3, 3, 3, 3, 3, 2, 2, 2, 2, 2);
        result.Should().Contain("up to 3 excerpt(s) per company, capped at 25 total");
        result.Should().Contain("- T01: 3 excerpt(s)");
        result.Should().Contain("- T06: 2 of 3 excerpt(s) (trimmed by total limit)");
        result.Should().Contain("T06 hit 1").And.Contain("T06 hit 2").And.NotContain("T06 hit 3");
    }

    [Fact]
    public async Task SearchDocuments_ExplicitPerCompanyLimit_CapsTotalAtMaxOfMaxResultsAndCompanyCount()
    {
        await using var db = NewDb();
        SeedUsIssuer(db, "Alpha Inc.", "AAA");
        SeedUsIssuer(db, "Beta Inc.", "BBB");
        SeedUsIssuer(db, "Gamma Inc.", "CCC");

        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margin",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                5,
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new[] { "AAA", "BBB", "CCC" }
                    .Select(symbol => new CompanySearchResult(
                        symbol,
                        Enumerable
                            .Range(1, 5)
                            .Select(rank => new Chunk
                            {
                                Id = Guid.NewGuid(),
                                Content = $"{symbol}-{rank}",
                            })
                            .ToList()
                    ))
                    .ToList()
            );
        var renderedCounts = new List<int>();
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                true,
                0,
                true,
                "margin",
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var chunks = call.Arg<List<Chunk>>();
                renderedCounts.Add(chunks.Count);
                return "Relevant financial document excerpts:\n\n"
                    + string.Join("\n", chunks.Select(c => c.Content))
                    + "\n";
            });

        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments(
            "margin",
            maxResults: 5,
            maxResultsPerCompany: 5,
            tickers: ["AAA", "BBB", "CCC"]
        );

        renderedCounts.Sum().Should().Be(5);
        renderedCounts.Should().Equal(2, 2, 1);
        result.Should().Contain("- AAA: 2 of 5 excerpt(s) (trimmed by total limit)");
        result.Should().Contain("- CCC: 1 of 5 excerpt(s) (trimmed by total limit)");
    }

    [Fact]
    public async Task SearchDocuments_ExplicitPerCompanyLimitWithMoreCompaniesThanMaxResults_KeepsOnePerCompanyMinimum()
    {
        await using var db = NewDb();
        var symbols = Enumerable.Range(1, 10).Select(i => $"S{i:00}").ToArray();
        foreach (var symbol in symbols)
            SeedUsIssuer(db, $"Stock {symbol}", symbol);

        var rag = Substitute.For<IRagManager>();
        rag.SearchRelevantChunksByCompaniesDetailed(
                "margin",
                Arg.Any<IReadOnlyList<CompanySearchTarget>>(),
                5,
                null,
                null,
                null,
                true,
                SearchMatch.Ranked,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                symbols
                    .Select(symbol => new CompanySearchResult(
                        symbol,
                        Enumerable
                            .Range(1, 5)
                            .Select(rank => new Chunk
                            {
                                Id = Guid.NewGuid(),
                                Content = $"{symbol}-{rank}",
                            })
                            .ToList()
                    ))
                    .ToList()
            );
        var renderedCounts = new List<int>();
        rag.BuildContext(
                Arg.Any<List<Chunk>>(),
                true,
                0,
                true,
                "margin",
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var chunks = call.Arg<List<Chunk>>();
                renderedCounts.Add(chunks.Count);
                return "Relevant financial document excerpts:\n\n"
                    + string.Join("\n", chunks.Select(c => c.Content))
                    + "\n";
            });

        var tools = NewTools(db, rag);

        var result = await tools.SearchDocuments(
            "margin",
            maxResults: 5,
            maxResultsPerCompany: 5,
            tickers: symbols
        );

        renderedCounts.Sum().Should().Be(10);
        renderedCounts.Should().AllSatisfy(count => count.Should().Be(1));
        result
            .Should()
            .Contain("capped at 10 total — 1 per company minimum")
            .And.Contain("- S10: 1 of 5 excerpt(s) (trimmed by total limit)");
    }
}
