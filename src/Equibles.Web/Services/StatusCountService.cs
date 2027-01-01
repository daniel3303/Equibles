using System.Diagnostics;
using Equibles.Cboe.Data.Models;
using Equibles.Cftc.Data.Models;
using Equibles.CommonStocks.Data.Models;
using Equibles.Congress.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Fred.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Web.Services;

/// <summary>
/// The status page's figures. An operator opens that page when the database is struggling, so it must
/// never scan a table: on PostgreSQL each row count is the planner's own estimate, not a COUNT(*).
/// An estimate covers every stored row, including rows a query filter hides, so a figure that has to be
/// exact belongs to <see cref="DataCountService"/>.
/// </summary>
[Service]
public class StatusCountService
{
    // The most unseen errors ever counted, which keeps that exact read to a bounded index range.
    public const int UnseenErrorLimit = 1000;

    // A database that answers nothing costs the page this long in total, not one timeout per tile.
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(6);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly DataCountService _dataCountService;
    private readonly ErrorRepository _errorRepository;
    private readonly ILogger<StatusCountService> _logger;

    public StatusCountService(
        EquiblesFinancialDbContext dbContext,
        DataCountService dataCountService,
        ErrorRepository errorRepository,
        ILogger<StatusCountService> logger
    )
    {
        _dbContext = dbContext;
        _dataCountService = dataCountService;
        _errorRepository = errorRepository;
        _logger = logger;
    }

    /// <summary>Fills every count on the page; one that cannot be read stays null, shown as unknown.</summary>
    public async Task ReadInto(SystemStatusViewModel status, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();

        status.UnseenErrorCount = await Read<int?>(
            "unseen errors",
            async token =>
                await _errorRepository.GetUnseen().Take(UnseenErrorLimit).CountAsync(token)
        );
        status.TotalErrorCount = await Rows<Error>(() => _errorRepository.GetAll().CountAsync());
        status.StockCount = await Rows<EquityIssuer>(_dataCountService.GetStockCount);
        status.DocumentCount = await Rows<Document>(_dataCountService.GetDocumentCount);
        status.InsiderTransactionCount = await Rows<InsiderTransaction>(
            _dataCountService.GetInsiderTransactionCount
        );
        status.CongressionalTradeCount = await Rows<CongressionalTrade>(
            _dataCountService.GetCongressionalTradeCount
        );
        status.InstitutionalHoldingCount = await Rows<InstitutionalHolding>(
            _dataCountService.GetInstitutionalHoldingCount
        );
        status.FailToDeliverCount = await Rows<FailToDeliver>(
            _dataCountService.GetFailToDeliverCount
        );
        status.FredObservationCount = await Rows<FredObservation>(
            _dataCountService.GetFredObservationCount
        );
        status.DailyStockPriceCount = await Rows<EquityDailyStockPrice>(
            _dataCountService.GetDailyStockPriceCount
        );
        status.CftcPositionReportCount = await Rows<CftcPositionReport>(
            _dataCountService.GetCftcPositionReportCount
        );
        status.CboePutCallRatioCount = await Rows<CboePutCallRatio>(
            _dataCountService.GetCboePutCallRatioCount
        );
        status.CboeVixDailyCount = await Rows<CboeVixDaily>(_dataCountService.GetCboeVixDailyCount);

        Task<long?> Rows<T>(Func<Task<int>> exactCount)
            where T : class =>
            Read(typeof(T).Name, token => ReadRowCount(typeof(T), exactCount, token));

        async Task<T> Read<T>(string name, Func<CancellationToken, Task<T>> read)
        {
            var left = TotalTimeout - elapsed.Elapsed;
            if (left <= TimeSpan.Zero)
                return default;
            var timeout = left < BoundedRead.DefaultTimeout ? left : BoundedRead.DefaultTimeout;
            return await BoundedRead.OrDefault(name, read, timeout, _logger, cancellationToken);
        }
    }

    private async Task<long?> ReadRowCount(
        Type entity,
        Func<Task<int>> exactCount,
        CancellationToken cancellationToken
    )
    {
        // Only PostgreSQL keeps these statistics; the in-memory test provider has none and counts.
        if (!_dbContext.Database.IsNpgsql())
            return await exactCount();

        var mapping = _dbContext.Model.FindEntityType(entity);
        var table = _dbContext
            .GetService<ISqlGenerationHelper>()
            .DelimitIdentifier(mapping.GetTableName(), mapping.GetSchema());

        // A partitioned table holds no rows itself, so its leaf partitions are summed. A table never
        // analyzed reads -1, or 0 when it was only created, and neither says it is empty.
        return await _dbContext
            .Database.SqlQuery<long?>(
                $"""
                SELECT nullif(sum(greatest(stored.reltuples, 0)::float8), 0)::bigint AS "Value"
                FROM (SELECT to_regclass({table})::oid AS oid) AS named
                LEFT JOIN LATERAL pg_partition_tree(named.oid) AS leaf ON leaf.isleaf
                JOIN pg_class AS stored ON stored.oid = coalesce(leaf.relid::oid, named.oid)
                """
            )
            .SingleAsync(cancellationToken);
    }
}
