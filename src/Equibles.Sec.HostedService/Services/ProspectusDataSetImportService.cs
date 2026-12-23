using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Imports the fee tables of SEC's prospectus data sets, oldest archive first. A filing's rows are
/// replaced whole, so an archive read again, or a quarter that repeats its months, adds nothing.
/// </summary>
[Service]
public class ProspectusDataSetImportService
{
    // Raise to re-import every archive in the window after a parser change.
    internal const int ParserVersion = 1;

    // A prospectus in use holds no information older than 16 months (Securities Act section 10(a)(3)).
    internal const int HistoryMonths = 16;

    private const int InsertBatchSize = 1000;

    internal static readonly TimeSpan FailureRetryDelay = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ProspectusDataSetImportService> _logger;

    public ProspectusDataSetImportService(
        IServiceScopeFactory scopeFactory,
        ISecEdgarClient secEdgarClient,
        ErrorReporter errorReporter,
        TimeProvider timeProvider,
        ILogger<ProspectusDataSetImportService> logger
    )
    {
        _scopeFactory = scopeFactory;
        _secEdgarClient = secEdgarClient;
        _errorReporter = errorReporter;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Imports up to <paramref name="maxDataSets"/> due archives and returns true when more remain.
    /// An archive that fails is recorded and waits <see cref="FailureRetryDelay"/>, so it never
    /// blocks later ones.
    /// </summary>
    public async Task<bool> ImportPending(int maxDataSets, CancellationToken cancellationToken)
    {
        string html;
        await using (
            var catalogStream = await _secEdgarClient.DownloadStream(
                ProspectusDataSetCatalog.PageUrl
            )
        )
        using (var reader = new StreamReader(catalogStream, Encoding.UTF8))
            html = await reader.ReadToEndAsync(cancellationToken);
        var catalog = ProspectusDataSetCatalog.Parse(html);

        Dictionary<string, ProspectusDataSetImport> ledger;
        using (var scope = _scopeFactory.CreateScope())
        {
            ledger = await scope
                .ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
                .Set<ProspectusDataSetImport>()
                .AsNoTracking()
                .ToDictionaryAsync(row => row.FileName, cancellationToken);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var oldest = DateOnly.FromDateTime(now).AddMonths(-HistoryMonths);
        var due = catalog
            .Where(link => link.PeriodEnd >= oldest)
            .Where(link =>
                !ledger.TryGetValue(link.FileName, out var row)
                || row.ParserVersion < ParserVersion
                    && (row.LastFailureAt == null || row.LastFailureAt < now - FailureRetryDelay)
            )
            .ToList();

        foreach (var link in due.Take(maxDataSets))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ImportDataSet(link, cancellationToken);
            }
            catch (Exception exception)
                when (exception is InvalidDataException
                    || exception
                        is HttpRequestException
                        {
                            StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone,
                        }
                )
            {
                _logger.LogError(
                    exception,
                    "Prospectus data set {File} is unreadable or missing; retrying after {Delay}",
                    link.FileName,
                    FailureRetryDelay
                );
                await RecordFailure(link, exception.Message, cancellationToken);
                await _errorReporter.Report(
                    ErrorSource.ProspectusDataSets,
                    "ProspectusDataSet.Unreadable",
                    $"Prospectus data set {link.FileName}: {exception.Message}",
                    null
                );
            }
        }

        return due.Count > maxDataSets;
    }

    private async Task RecordFailure(
        ProspectusDataSetLink link,
        string message,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var row = await LedgerRow(dbContext, link, cancellationToken);
        row.LastFailureAt = _timeProvider.GetUtcNow().UtcDateTime;
        row.LastFailure = message.TruncateToFit(1024);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static async Task<ProspectusDataSetImport> LedgerRow(
        EquiblesFinancialDbContext dbContext,
        ProspectusDataSetLink link,
        CancellationToken cancellationToken
    )
    {
        var row = await dbContext
            .Set<ProspectusDataSetImport>()
            .SingleOrDefaultAsync(row => row.FileName == link.FileName, cancellationToken);
        if (row != null)
            return row;
        row = new ProspectusDataSetImport
        {
            FileName = link.FileName,
            PeriodStart = link.PeriodStart,
            PeriodEnd = link.PeriodEnd,
        };
        dbContext.Add(row);
        return row;
    }

    private async Task ImportDataSet(
        ProspectusDataSetLink link,
        CancellationToken cancellationToken
    )
    {
        var parsed = await Download(link, cancellationToken);
        if (parsed.UnknownForms.Count > 0)
            _logger.LogWarning(
                "Prospectus data set {File}: left out {Count} filings of unknown forms {Forms}",
                link.FileName,
                parsed.UnknownForms.Count,
                string.Join(", ", parsed.UnknownForms.Distinct())
            );

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            dbContext.ChangeTracker.Clear();
            await using var transaction = await dbContext.Database.BeginTransactionAsync(
                cancellationToken
            );

            var fees = await Attributable(dbContext, parsed.Fees, cancellationToken);
            var unattributed = parsed.UnattributedCount + parsed.Fees.Count - fees.Count;

            await dbContext
                .Set<FundClassFee>()
                .Where(fee => parsed.AccessionNumbers.Contains(fee.AccessionNumber))
                .ExecuteDeleteAsync(cancellationToken);
            foreach (var batch in fees.Chunk(InsertBatchSize))
            {
                dbContext.AddRange(batch.Select(fee => ToEntity(fee, link)));
                await dbContext.SaveChangesAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
            await MarkConflictingFilings(
                dbContext,
                fees.Select(fee => fee.ClassId).Distinct().ToList(),
                cancellationToken
            );

            var ledger = await LedgerRow(dbContext, link, cancellationToken);
            ledger.ParserVersion = ParserVersion;
            ledger.FeeCount = fees.Count;
            ledger.ProposalCount = parsed.ProposalCount;
            ledger.UnattributedCount = unattributed;
            ledger.ImportedAt = _timeProvider.GetUtcNow().UtcDateTime;
            ledger.LastFailureAt = null;
            ledger.LastFailure = null;
            await dbContext.SaveChangesAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            _logger.LogInformation(
                "Prospectus data set {File}: stored {Fees} fee tables; left out {Proposals} proposals and {Unattributed} fee tables without a proven class",
                link.FileName,
                fees.Count,
                parsed.ProposalCount,
                unattributed
            );
        });
    }

    // A zip is read from its end, so the archive goes to a temporary file, not to memory: a
    // consolidated year is several times the size of a quarter.
    private async Task<ProspectusDataSetData> Download(
        ProspectusDataSetLink link,
        CancellationToken cancellationToken
    )
    {
        await using var file = new FileStream(
            Path.Join(Path.GetTempPath(), $"prospectus-data-set-{Guid.NewGuid():N}.zip"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous
        );
        await using (var download = await _secEdgarClient.DownloadStream(link.Url))
            await download.CopyToAsync(file, cancellationToken);
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        return ProspectusDataSetParser.Parse(archive);
    }

    // A class no header of this archive lists is accepted only under the series already stored for it.
    private static async Task<List<ProspectusFeeData>> Attributable(
        EquiblesFinancialDbContext dbContext,
        List<ProspectusFeeData> fees,
        CancellationToken cancellationToken
    )
    {
        var unproven = fees.Where(fee => !fee.IsSeriesProven)
            .Select(fee => fee.ClassId)
            .Distinct()
            .ToList();
        if (unproven.Count == 0)
            return fees;
        var stored = (
            await dbContext
                .Set<FundClassFee>()
                .Where(fee => unproven.Contains(fee.ClassId))
                .Select(fee => new { fee.ClassId, fee.SeriesId })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(fee => fee.ClassId, fee => fee.SeriesId);
        return fees.Where(fee =>
                fee.IsSeriesProven || stored[fee.ClassId].SequenceEqual([fee.SeriesId])
            )
            .ToList();
    }

    // Two filings of one day under one prospectus date that state different totals leave no way to
    // tell which is in use; a filing of a later day replaces the earlier one instead.
    private static async Task MarkConflictingFilings(
        EquiblesFinancialDbContext dbContext,
        List<string> classIds,
        CancellationToken cancellationToken
    )
    {
        var comparable = dbContext
            .Set<FundClassFee>()
            .Where(fee =>
                fee.SetAside == null || fee.SetAside == FundClassFeeSetAside.ConflictingFilings
            );
        var conflicting = comparable.Where(fee =>
            classIds.Contains(fee.ClassId)
            && comparable.Any(other =>
                other.ClassId == fee.ClassId
                && other.FilingDate == fee.FilingDate
                && other.ProspectusDate == fee.ProspectusDate
                && (
                    other.TotalExpenses != fee.TotalExpenses || other.NetExpenses != fee.NetExpenses
                )
            )
        );
        var conflictingIds = await conflicting.Select(fee => fee.Id).ToListAsync(cancellationToken);
        await comparable
            .Where(fee =>
                classIds.Contains(fee.ClassId)
                && fee.SetAside == FundClassFeeSetAside.ConflictingFilings
                && !conflictingIds.Contains(fee.Id)
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(fee => fee.SetAside, (FundClassFeeSetAside?)null),
                cancellationToken
            );
        await comparable
            .Where(fee => conflictingIds.Contains(fee.Id))
            .ExecuteUpdateAsync(
                setters =>
                    setters.SetProperty(
                        fee => fee.SetAside,
                        FundClassFeeSetAside.ConflictingFilings
                    ),
                cancellationToken
            );
    }

    private static FundClassFee ToEntity(ProspectusFeeData data, ProspectusDataSetLink link) =>
        new()
        {
            ClassId = data.ClassId,
            SeriesId = data.SeriesId,
            ClassName = data.ClassName.TruncateToFit(256),
            RegistrantCik = CikNormalizer.Canonicalize(data.Cik),
            AccessionNumber = data.AccessionNumber,
            FormType = data.FormType,
            FilingDate = data.FilingDate,
            ProspectusDate = data.ProspectusDate,
            EffectiveDate = data.EffectiveDate,
            ManagementFee = data.ManagementFee,
            DistributionFee = data.DistributionFee,
            NonPlanDistributionFee = data.NonPlanDistributionFee,
            OtherExpenses = data.OtherExpenses,
            AcquiredFundFees = data.AcquiredFundFees,
            TotalExpenses = data.TotalExpenses,
            FeeWaiver = data.FeeWaiver,
            NetExpenses = data.NetExpenses,
            WaiverEndDate = data.WaiverEndDate,
            FiledDecimals = data.FiledDecimals,
            SetAside =
                data.HasConflictingValues ? FundClassFeeSetAside.ConflictingValues
                : ProspectusFeeScale.IsImplausible(data) ? FundClassFeeSetAside.ImplausibleScale
                : null,
            DataSetFileName = link.FileName,
        };
}
