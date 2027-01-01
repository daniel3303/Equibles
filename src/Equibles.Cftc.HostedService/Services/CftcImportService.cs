using System.Globalization;
using Equibles.Cftc.Data.Models;
using Equibles.Cftc.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Cftc.Contracts;
using Equibles.Integrations.Cftc.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Cftc.HostedService.Services;

[Service]
public class CftcImportService : IImporter
{
    private const int InsertBatchSize = 1000;
    private const int EarliestCftcYear = 1986;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CftcImportService> _logger;
    private readonly ICftcClient _cftcClient;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;

    public CftcImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<CftcImportService> logger,
        ICftcClient cftcClient,
        IOptions<WorkerOptions> workerOptions,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _cftcClient = cftcClient;
        _workerOptions = workerOptions.Value;
        _errorReporter = errorReporter;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var curatedLookup = CuratedContractRegistry.Contracts.ToDictionary(
            c => c.MarketCode.Trim(),
            StringComparer.OrdinalIgnoreCase
        );

        await EnsureContractsExist(curatedLookup, cancellationToken);

        // LatestReportDate stays null until every year of the walk succeeds: it is the only sign
        // that a contract still needs its history, so stamping it after a partial walk would make
        // the next cycle start at the latest year and leave the failed one missing for good.
        var pendingBackfillIds = await LoadPendingBackfillIds(cancellationToken);
        var allYearsSucceeded = true;

        var startYear = await DetermineStartYear(pendingBackfillIds.Count > 0, cancellationToken);
        var endYear = DateTime.UtcNow.Year;

        _logger.LogInformation(
            "CFTC import: syncing years {StartYear} to {EndYear}",
            startYear,
            endYear
        );

        for (var year = startYear; year <= endYear; year++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await ImportYear(year, curatedLookup, pendingBackfillIds, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                allYearsSucceeded = false;
                _logger.LogWarning(
                    ex,
                    "Failed to download CFTC COT report for year {Year}, skipping",
                    year
                );
            }
            catch (Exception ex)
            {
                allYearsSucceeded = false;
                _logger.LogError(ex, "Error importing CFTC COT report for year {Year}", year);
                await _errorReporter.Report(
                    ErrorSource.CftcScraper,
                    "CftcImport.ImportYear",
                    ex,
                    $"year: {year}"
                );
            }
        }

        if (allYearsSucceeded && pendingBackfillIds.Count > 0)
            await UpdateContractMetadata(new HashSet<Guid>(), cancellationToken);
    }

    private async Task<HashSet<Guid>> LoadPendingBackfillIds(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var contractRepo = scope.ServiceProvider.GetRequiredService<CftcContractRepository>();
        return await contractRepo
            .GetAll()
            .Where(c => c.LatestReportDate == null)
            .Select(c => c.Id)
            .ToHashSetAsync(cancellationToken);
    }

    private async Task EnsureContractsExist(
        Dictionary<string, CuratedContract> curatedLookup,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var contractRepo = scope.ServiceProvider.GetRequiredService<CftcContractRepository>();
        var existing = await contractRepo.GetAll().ToListAsync(cancellationToken);

        var existingByCode = new Dictionary<string, CftcContract>(StringComparer.OrdinalIgnoreCase);
        foreach (var contract in existing)
            existingByCode[contract.MarketCode.Trim()] = contract;

        foreach (var curated in curatedLookup.Values)
        {
            if (existingByCode.TryGetValue(curated.MarketCode.Trim(), out var contract))
            {
                // The registry is the source of truth for what a market code IS. An earlier
                // registry revision mislabeled several codes (see CuratedContractRegistry),
                // so drifted rows must be re-synced, not preserved — the position reports
                // under the code are the CFTC's real data for that market either way.
                if (
                    contract.MarketName != curated.DisplayName
                    || contract.Category != curated.Category
                )
                {
                    _logger.LogInformation(
                        "Re-syncing CFTC contract {MarketCode}: '{OldName}' ({OldCategory}) -> '{NewName}' ({NewCategory})",
                        curated.MarketCode,
                        contract.MarketName,
                        contract.Category,
                        curated.DisplayName,
                        curated.Category
                    );
                    contract.MarketName = curated.DisplayName;
                    contract.Category = curated.Category;
                }
                continue;
            }

            contractRepo.Add(
                new CftcContract
                {
                    MarketCode = curated.MarketCode.Trim(),
                    MarketName = curated.DisplayName,
                    Category = curated.Category,
                }
            );

            _logger.LogInformation(
                "Created CFTC contract {MarketCode} ({DisplayName})",
                curated.MarketCode,
                curated.DisplayName
            );
        }

        await contractRepo.SaveChanges();
    }

    private async Task<int> DetermineStartYear(
        bool hasPendingBackfill,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var reportRepo = scope.ServiceProvider.GetRequiredService<CftcPositionReportRepository>();

        var minDate =
            _workerOptions.MinSyncDate != null
                ? DateOnly.FromDateTime(_workerOptions.MinSyncDate.Value)
                : new DateOnly(2020, 1, 1);
        var fullWalkYear = Math.Max(minDate.Year, EarliestCftcYear);

        var latestDate = await reportRepo
            .GetGlobalLatestDate()
            .FirstOrDefaultAsync(cancellationToken);

        if (latestDate == default)
            return fullWalkYear;

        // A contract whose history was never fully walked — i.e. a code newly added to the
        // curated registry — needs a full-history walk, or it would only ever accumulate
        // data from the current year's file onward. Re-walking already-imported years is
        // insert-free thanks to the (contract, date) existence check, and the walk stops
        // recurring once every year succeeds and the contract holds a report.
        return hasPendingBackfill ? fullWalkYear : latestDate.Year;
    }

    private async Task ImportYear(
        int year,
        Dictionary<string, CuratedContract> curatedLookup,
        IReadOnlySet<Guid> pendingBackfillIds,
        CancellationToken cancellationToken
    )
    {
        var records = await _cftcClient.DownloadYearlyReport(year);
        _logger.LogDebug("CFTC year {Year}: downloaded {Count} raw records", year, records.Count);

        var filtered = records
            .Where(r =>
                r.ContractMarketCode != null
                && curatedLookup.ContainsKey(r.ContractMarketCode.Trim())
            )
            .ToList();

        _logger.LogDebug(
            "CFTC year {Year}: {Count} records match curated contracts",
            year,
            filtered.Count
        );

        if (filtered.Count == 0)
            return;

        Dictionary<string, Guid> contractIdMap;
        using (var scope = _scopeFactory.CreateScope())
        {
            var contractRepo = scope.ServiceProvider.GetRequiredService<CftcContractRepository>();
            contractIdMap = await contractRepo
                .GetAll()
                .ToDictionaryAsync(
                    c => c.MarketCode,
                    c => c.Id,
                    StringComparer.OrdinalIgnoreCase,
                    cancellationToken
                );
        }

        var allDates = filtered
            .Select(r => ParseDate(r.ReportDate))
            .Where(d => d.HasValue)
            .Select(d => d.Value)
            .ToList();

        if (allDates.Count == 0)
            return;

        var minDate = allDates.Min();
        var maxDate = allDates.Max();

        var existingKeys = await LoadExistingReportKeys(minDate, maxDate, cancellationToken);

        var totalInserted = await BatchPersister.Persist<
            CftcPositionReport,
            CftcPositionReportRepository
        >(MapNewReports(), InsertBatchSize, _scopeFactory);

        if (totalInserted > 0)
        {
            await UpdateContractMetadata(pendingBackfillIds, cancellationToken);
        }

        IEnumerable<CftcPositionReport> MapNewReports()
        {
            foreach (var record in filtered)
            {
                var date = ParseDate(record.ReportDate);
                if (date == null)
                    continue;

                var code = record.ContractMarketCode.Trim();
                if (!contractIdMap.TryGetValue(code, out var contractId))
                    continue;

                if (existingKeys.Contains((contractId, date.Value)))
                    continue;

                yield return BuildPositionReport(record, contractId, date.Value);
            }
        }

        _logger.LogInformation(
            "CFTC year {Year}: imported {Count} position reports",
            year,
            totalInserted
        );
    }

    // Load the (contract, date) keys already stored within the date window so the import
    // can skip rows that would collide with existing data.
    private async Task<HashSet<(Guid, DateOnly)>> LoadExistingReportKeys(
        DateOnly minDate,
        DateOnly maxDate,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var reportRepo = scope.ServiceProvider.GetRequiredService<CftcPositionReportRepository>();
        return (
            await reportRepo
                .GetAll()
                .Where(r => r.ReportDate >= minDate && r.ReportDate <= maxDate)
                .Select(r => new { r.CftcContractId, r.ReportDate })
                .ToListAsync(cancellationToken)
        )
            .Select(r => (r.CftcContractId, r.ReportDate))
            .ToHashSet();
    }

    private async Task UpdateContractMetadata(
        IReadOnlySet<Guid> deferredContractIds,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var contractRepo = scope.ServiceProvider.GetRequiredService<CftcContractRepository>();
        var reportRepo = scope.ServiceProvider.GetRequiredService<CftcPositionReportRepository>();

        // One aggregate query yields the newest report per contract; only contracts that
        // actually hold reports come back, so there's nothing to skip.
        var latestByContract = (
            await reportRepo.GetLatestPerContract().ToListAsync(cancellationToken)
        )
            .Where(r => !deferredContractIds.Contains(r.CftcContractId))
            .ToDictionary(r => r.CftcContractId, r => r.ReportDate);

        if (latestByContract.Count == 0)
            return;

        var contractIds = latestByContract.Keys.ToList();
        var contracts = await contractRepo
            .GetAll()
            .Where(c => contractIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        var updatedAt = DateTime.UtcNow;
        foreach (var contract in contracts)
        {
            contract.LatestReportDate = latestByContract[contract.Id];
            contract.LastUpdated = updatedAt;
        }

        await contractRepo.SaveChanges();
    }

    private static CftcPositionReport BuildPositionReport(
        CftcReportRecord record,
        Guid contractId,
        DateOnly reportDate
    ) =>
        new()
        {
            CftcContractId = contractId,
            ReportDate = reportDate,
            OpenInterest = record.OpenInterest ?? 0,
            NonCommLong = record.NonCommLong ?? 0,
            NonCommShort = record.NonCommShort ?? 0,
            NonCommSpreads = record.NonCommSpreads ?? 0,
            CommLong = record.CommLong ?? 0,
            CommShort = record.CommShort ?? 0,
            TotalRptLong = record.TotalRptLong ?? 0,
            TotalRptShort = record.TotalRptShort ?? 0,
            NonRptLong = record.NonRptLong ?? 0,
            NonRptShort = record.NonRptShort ?? 0,
            ChangeOpenInterest = record.ChangeOpenInterest,
            ChangeNonCommLong = record.ChangeNonCommLong,
            ChangeNonCommShort = record.ChangeNonCommShort,
            ChangeCommLong = record.ChangeCommLong,
            ChangeCommShort = record.ChangeCommShort,
            PctNonCommLong = record.PctNonCommLong,
            PctNonCommShort = record.PctNonCommShort,
            PctCommLong = record.PctCommLong,
            PctCommShort = record.PctCommShort,
            TradersTotal = record.TradersTotal,
            TradersNonCommLong = record.TradersNonCommLong,
            TradersNonCommShort = record.TradersNonCommShort,
            TradersCommLong = record.TradersCommLong,
            TradersCommShort = record.TradersCommShort,
        };

    // CFTC report dates arrive as either ISO yyyy-MM-dd (modern feeds) or the
    // legacy two-digit yyMMdd; TryParseExact tries each in order.
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "yyMMdd"];

    private static DateOnly? ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateOnly.TryParseExact(
            value.Trim(),
            DateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : null;
    }
}
