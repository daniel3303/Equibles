using Equibles.CommonStocks.Data;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

public class ChunkRepositoryScopedFallbackQueryTests
{
    [Fact]
    public void BuildScopedFallbackQuery_TranslatesBoundedTickerAndFilingFilters()
    {
        using var context = NewContext();
        var repository = new ChunkRepository(context);
        var documentId = Guid.NewGuid();

        var sql = repository
            .BuildScopedFallbackQuery(
                "capital expenditure guidance",
                25,
                "tsm",
                documentId,
                [DocumentType.TenK, DocumentType.TwentyF],
                new DateOnly(2024, 1, 1),
                new DateOnly(2026, 12, 31)
            )
            .ToQueryString();

        sql.Should().Contain("to_tsvector");
        sql.Should().Contain("websearch_to_tsquery");
        sql.Should().Contain("@normalizedTicker='TSM'");
        sql.Should().Contain("\"Ticker\" = @normalizedTicker");
        sql.Should().Contain("@documentId");
        sql.Should().Contain("\"DocumentId\" = @documentId");
        sql.Should().Contain("\"ReportingDate\"");
        sql.Should().Contain("LIMIT");
    }

    [Fact]
    public void BuildScopedFallbackQuery_TickerWithDateWindow_PushesReportingDateIntoDocumentSubquery()
    {
        using var context = NewContext();
        var repository = new ChunkRepository(context);

        var sql = repository
            .BuildScopedFallbackQuery(
                "capital expenditure guidance",
                25,
                ticker: "AAPL",
                startDate: new DateOnly(2024, 1, 1),
                endDate: new DateOnly(2025, 12, 31)
            )
            .ToQueryString();

        sql.Should().Contain("@windowStart");
        sql.Should().Contain("@windowEnd");
        // The date window must filter inside the Document subquery (before the outer to_tsvector
        // predicate) so PostgreSQL reduces DocumentIds before parsing chunk content.
        var subqueryStart = sql.IndexOf("EXISTS (", StringComparison.Ordinal);
        var tsVectorPos = sql.IndexOf("to_tsvector", StringComparison.Ordinal);
        var startDatePos = sql.IndexOf("@windowStart", subqueryStart, StringComparison.Ordinal);
        var endDatePos = sql.IndexOf("@windowEnd", subqueryStart, StringComparison.Ordinal);
        subqueryStart.Should().BePositive();
        startDatePos.Should().BeGreaterThan(subqueryStart).And.BeLessThan(tsVectorPos);
        endDatePos.Should().BeGreaterThan(subqueryStart).And.BeLessThan(tsVectorPos);
    }

    [Fact]
    public void BuildScopedFallbackQuery_DocumentIdOnlyWithDateWindow_AppliesOuterReportingDateFilters()
    {
        using var context = NewContext();
        var repository = new ChunkRepository(context);
        var documentId = Guid.NewGuid();

        var sql = repository
            .BuildScopedFallbackQuery(
                "2026 guidance",
                5,
                documentId: documentId,
                startDate: new DateOnly(2024, 1, 1),
                endDate: new DateOnly(2025, 12, 31)
            )
            .ToQueryString();

        sql.Should().Contain("\"DocumentId\" = @documentId");
        sql.Should().Contain("@windowStart");
        sql.Should().Contain("@windowEnd");
        sql.Should().Contain("\"ReportingDate\" >= @windowStart");
        sql.Should().Contain("\"ReportingDate\" <= @windowEnd");
        sql.Should().NotContain("\"Ticker\" =");
    }

    // A document-scoped degrade must narrow on DocumentId ALONE. The MCP SearchDocument tool
    // passes no ticker, so a translation that still demanded one would either throw or, worse,
    // widen the tsvector scan to the whole corpus - the unbounded work this fallback replaces.
    [Fact]
    public void BuildScopedFallbackQuery_DocumentScoped_TranslatesWithoutATickerPredicate()
    {
        using var context = NewContext();
        var repository = new ChunkRepository(context);
        var documentId = Guid.NewGuid();

        var sql = repository
            .BuildScopedFallbackQuery("2026 guidance", 5, documentId: documentId)
            .ToQueryString();

        sql.Should().Contain("to_tsvector");
        sql.Should().Contain("websearch_to_tsquery");
        sql.Should().Contain("@documentId");
        sql.Should().Contain("\"DocumentId\" = @documentId");
        // Ticker is still SELECTed as a column; what must be absent is a ticker PREDICATE.
        sql.Should().NotContain("\"Ticker\" =");
        sql.Should().NotContain("@normalizedTicker");
        sql.Should().Contain("LIMIT");
    }

    // The scope IS the safety argument, so an unscoped call is refused rather than served: a
    // corpus-wide tsvector build is the same unbounded work the BM25 budget already failed on.
    [Fact]
    public void BuildScopedFallbackQuery_RefusesAnUnscopedCall()
    {
        using var context = NewContext();
        var repository = new ChunkRepository(context);

        var refusal = Assert.Throws<ArgumentException>(() =>
            repository.BuildScopedFallbackQuery("2026 guidance", 5)
        );

        refusal.Message.Should().Contain("ticker or a document id");
    }

    [Fact]
    public async Task HybridSearchScopedFallback_LinkedDeadlineExpires_ThrowsChunkSearchTimeoutExceptionAndRestoresTimeout()
    {
        using var context = NewContext();
        context.Database.SetCommandTimeout(42);
        int? observedTimeout = null;
        var repository = new StubExecutionChunkRepository(
            context,
            TimeSpan.FromMilliseconds(25),
            async (_, ct) =>
            {
                observedTimeout = context.Database.GetCommandTimeout();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            }
        );

        var exception = await Assert.ThrowsAsync<ChunkSearchTimeoutException>(() =>
            repository.HybridSearchScopedFallback("guidance", 5, ticker: "AAPL")
        );

        exception.Message.Should().Be("Scoped full-text fallback search timed out.");
        observedTimeout.Should().Be(5);
        context.Database.GetCommandTimeout().Should().Be(42);
    }

    [Fact]
    public async Task HybridSearchScopedFallback_CallerCancellation_PropagatesRawOperationCanceledExceptionAndRestoresTimeout()
    {
        using var context = NewContext();
        context.Database.SetCommandTimeout(42);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var repository = new StubExecutionChunkRepository(
            context,
            TimeSpan.FromSeconds(3),
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new List<Chunk>());
            }
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.HybridSearchScopedFallback(
                "guidance",
                5,
                ticker: "AAPL",
                cancellationToken: cts.Token
            )
        );

        context.Database.GetCommandTimeout().Should().Be(42);
    }

    [Fact]
    public async Task HybridSearchScopedFallback_StatementTimeout_ThrowsChunkSearchTimeoutExceptionAndRestoresTimeout()
    {
        using var context = NewContext();
        context.Database.SetCommandTimeout(42);
        var repository = new StubExecutionChunkRepository(
            context,
            TimeSpan.FromSeconds(3),
            (_, _) => Task.FromException<List<Chunk>>(new TimeoutException("command timed out"))
        );

        var exception = await Assert.ThrowsAsync<ChunkSearchTimeoutException>(() =>
            repository.HybridSearchScopedFallback("guidance", 5, ticker: "AAPL")
        );

        exception.Message.Should().Be("Scoped full-text fallback search timed out.");
        context.Database.GetCommandTimeout().Should().Be(42);
    }

    private sealed class StubExecutionChunkRepository(
        EquiblesFinancialDbContext dbContext,
        TimeSpan deadline,
        Func<IQueryable<Chunk>, CancellationToken, Task<List<Chunk>>> execute
    ) : ChunkRepository(dbContext, deadline)
    {
        protected override Task<List<Chunk>> ExecuteScopedFallbackQuery(
            IQueryable<Chunk> query,
            CancellationToken cancellationToken
        ) => execute(query, cancellationToken);
    }

    private static EquiblesFinancialDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only", o => o.UseVector())
            .EnableServiceProviderCaching(false)
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
            }
        );
    }
}
