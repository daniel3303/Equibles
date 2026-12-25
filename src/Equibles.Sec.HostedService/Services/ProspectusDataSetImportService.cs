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

    internal const int DefaultMaxCatalogBytes = 5 * 1024 * 1024;

    // A consolidated annual archive is several times a 60 MB quarter; cap far above a full year.
    internal const long DefaultMaxArchiveBytes = 512L * 1024 * 1024;

    internal static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan FailureRetryDelay = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ProspectusDataSetImportService> _logger;

    internal TimeSpan DownloadTimeout { get; init; } = DefaultDownloadTimeout;
    internal int MaxCatalogBytes { get; init; } = DefaultMaxCatalogBytes;
    internal long MaxArchiveBytes { get; init; } = DefaultMaxArchiveBytes;
    internal string TempDirectory { get; init; } = Path.GetTempPath();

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
        var html = await ReadCatalog(cancellationToken);
        var catalog = ProspectusDataSetCatalog.Parse(html);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var oldest = DateOnly.FromDateTime(now).AddMonths(-HistoryMonths);
        var inWindow = catalog.Where(link => link.PeriodEnd >= oldest).ToList();
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var processed = 0;

        while (processed < maxDataSets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = await NextDue(inWindow, attempted, now, cancellationToken);
            if (link == null)
                return false;

            attempted.Add(link.FileName);
            processed++;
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

        return await NextDue(inWindow, attempted, now, cancellationToken) != null;
    }

    private async Task<ProspectusDataSetLink> NextDue(
        List<ProspectusDataSetLink> inWindow,
        HashSet<string> attempted,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        Dictionary<string, ProspectusDataSetImport> ledger;
        using (var scope = _scopeFactory.CreateScope())
        {
            ledger = await scope
                .ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
                .Set<ProspectusDataSetImport>()
                .AsNoTracking()
                .ToDictionaryAsync(row => row.FileName, cancellationToken);
        }

        var retryBefore = now - FailureRetryDelay;
        return inWindow.FirstOrDefault(link => IsDue(link, attempted, ledger, retryBefore));
    }

    private static bool IsDue(
        ProspectusDataSetLink link,
        HashSet<string> attempted,
        Dictionary<string, ProspectusDataSetImport> ledger,
        DateTime retryBefore
    )
    {
        if (attempted.Contains(link.FileName))
            return false;
        if (!ledger.TryGetValue(link.FileName, out var row))
            return true;
        if (row.ParserVersion >= ParserVersion)
            return false;
        return row.LastFailureAt == null || row.LastFailureAt < retryBefore;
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

            // An earlier archive that recovered after a newer one already ran can supply the series
            // proof that the newer archive lacked, so any later archive with unattributed rows is
            // queued again.
            if (fees.Count > 0)
            {
                await dbContext
                    .Set<ProspectusDataSetImport>()
                    .Where(row =>
                        row.FileName != link.FileName
                        && row.ParserVersion >= ParserVersion
                        && row.UnattributedCount > 0
                    )
                    .Where(row =>
                        row.PeriodEnd > link.PeriodEnd
                        || row.PeriodEnd == link.PeriodEnd && row.PeriodStart < link.PeriodStart
                    )
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.ParserVersion, 0),
                        cancellationToken
                    );
            }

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

    private async Task<string> ReadCatalog(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DownloadTimeout);
        try
        {
            await using var catalogStream = await _secEdgarClient
                .DownloadStream(ProspectusDataSetCatalog.PageUrl)
                .WaitAsync(deadline.Token);
            using var memory = new MemoryStream();
            await CopyBounded(
                catalogStream,
                memory,
                MaxCatalogBytes,
                "The SEC prospectus catalogue",
                deadline.Token
            );
            memory.Position = 0;
            using var reader = new StreamReader(memory, Encoding.UTF8);
            return await reader.ReadToEndAsync(deadline.Token);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Reading the SEC prospectus catalogue timed out after {DownloadTimeout}.",
                exception
            );
        }
    }

    // A zip is read from its end, so the archive goes to a temporary file, not to memory: a
    // consolidated year is several times the size of a quarter.
    private async Task<ProspectusDataSetData> Download(
        ProspectusDataSetLink link,
        CancellationToken cancellationToken
    )
    {
        var tempPath = Path.Join(TempDirectory, $"prospectus-data-set-{Guid.NewGuid():N}.zip");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DownloadTimeout);
        try
        {
            await using var file = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                81920,
                FileOptions.Asynchronous
            );
            await using (
                var download = await _secEdgarClient
                    .DownloadStream(link.Url)
                    .WaitAsync(deadline.Token)
            )
            {
                await CopyBounded(
                    download,
                    file,
                    MaxArchiveBytes,
                    $"Prospectus data set {link.FileName}",
                    deadline.Token
                );
            }
            file.Position = 0;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            return ProspectusDataSetParser.Parse(archive);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Downloading prospectus data set {link.FileName} timed out after {DownloadTimeout}.",
                exception
            );
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(
                    cleanup,
                    "Could not delete temporary prospectus archive {Path}",
                    tempPath
                );
            }
        }
    }

    private static async Task CopyBounded(
        Stream source,
        Stream destination,
        long maxBytes,
        string label,
        CancellationToken cancellationToken
    )
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source
                .ReadAsync(buffer, cancellationToken)
                .AsTask()
                .WaitAsync(cancellationToken);
            if (read == 0)
                return;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException(
                    $"{label} exceeds the {maxBytes}-byte download limit."
                );
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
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
    // tell which is in use once both have taken effect; an earlier-effective one stays valid until
    // the later-effective one's day arrives, and a filing of a later day replaces the earlier one.
    private static async Task MarkConflictingFilings(
        EquiblesFinancialDbContext dbContext,
        List<string> classIds,
        CancellationToken cancellationToken
    )
    {
        var editable = dbContext
            .Set<FundClassFee>()
            .Where(fee =>
                fee.SetAside == null || fee.SetAside == FundClassFeeSetAside.ConflictingFilings
            );
        var comparable =
            from fee in editable
            let prospectusOrFiling = fee.ProspectusDate ?? fee.FilingDate
            let baseDate = prospectusOrFiling > fee.FilingDate ? prospectusOrFiling : fee.FilingDate
            let effectiveOrBase = fee.EffectiveDate ?? baseDate
            select new
            {
                Fee = fee,
                ActiveFrom = effectiveOrBase > baseDate ? effectiveOrBase : baseDate,
            };
        var conflictingIds = await comparable
            .Where(row => classIds.Contains(row.Fee.ClassId))
            .Where(row =>
                comparable
                    .Where(other =>
                        other.Fee.Id != row.Fee.Id
                        && other.Fee.ClassId == row.Fee.ClassId
                        && other.ActiveFrom <= row.ActiveFrom
                    )
                    .Where(other =>
                        other.Fee.FilingDate == row.Fee.FilingDate
                        && other.Fee.ProspectusDate == row.Fee.ProspectusDate
                    )
                    .Any(other =>
                        other.Fee.TotalExpenses != row.Fee.TotalExpenses
                        || other.Fee.NetExpenses != row.Fee.NetExpenses
                    )
            )
            .Select(row => row.Fee.Id)
            .ToListAsync(cancellationToken);
        await editable
            .Where(fee =>
                classIds.Contains(fee.ClassId)
                && fee.SetAside == FundClassFeeSetAside.ConflictingFilings
                && !conflictingIds.Contains(fee.Id)
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(fee => fee.SetAside, (FundClassFeeSetAside?)null),
                cancellationToken
            );
        await editable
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
