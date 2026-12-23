using Equibles.Congress.Data.Models;
using Equibles.Congress.HostedService.Models;
using Equibles.Congress.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Congress.HostedService.Services;

/// <summary>
/// Ingests congressional annual financial disclosures from both chambers and
/// rolls each electronically-filed report into a
/// <see cref="CongressionalAnnualDisclosure"/> with its net-worth band
/// (Σ asset minimums − Σ liability maximums through Σ asset maximums −
/// Σ liability minimums). Idempotent: a report already stored under the same
/// source id is skipped, and a later-filed report (amendment) replaces the
/// member-year row in place.
/// </summary>
[Service]
public class CongressionalAnnualDisclosureSyncService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CongressionalAnnualDisclosureSyncService> _logger;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;
    private readonly CongressionalFilingLedger _filingLedger;
    private readonly ICongressMemberIdentityService _memberIdentityService;

    // Electronic filing of congressional disclosures dates to the STOCK Act.
    private const int EarliestCoverageYear = 2012;

    // Without an explicit MinSyncDate, re-sync the last few coverage years:
    // annual reports for year Y arrive throughout Y+1 (extensions push many to
    // late Y+1) and amendments trail in afterwards.
    private const int DefaultCoverageYearsBack = 2;

    // Raise this whenever the schedule parsers start extracting a field their
    // stored rows do not carry; already-ingested filings then re-download and
    // re-parse so the new field is populated for history too, instead of only
    // appearing on filings submitted from now on.
    //   1 — asset type, income type and the income bracket (GH-7347).
    private const int AnnualParserVersion = 1;

    // Filings re-parsed per 24h cycle after a version bump. The clients fetch
    // at 5 requests/second, so this is a runaway guard rather than a politeness
    // limit: a normal backfill of the whole archive still drains in a few days.
    private const int ReprocessPerCycleLimit = 1_000;

    public CongressionalAnnualDisclosureSyncService(
        IServiceScopeFactory scopeFactory,
        IOptions<WorkerOptions> workerOptions,
        ILogger<CongressionalAnnualDisclosureSyncService> logger,
        ErrorReporter errorReporter,
        CongressionalFilingLedger filingLedger,
        ICongressMemberIdentityService memberIdentityService
    )
    {
        _scopeFactory = scopeFactory;
        _workerOptions = workerOptions.Value;
        _logger = logger;
        _errorReporter = errorReporter;
        _filingLedger = filingLedger;
        _memberIdentityService = memberIdentityService;
    }

    public async Task SyncAll(CancellationToken ct)
    {
        await _memberIdentityService.ReconcileMembers(ct);

        var currentYear = DateTime.UtcNow.Year;
        var fromYear = Math.Max(
            _workerOptions.MinSyncDate?.Year ?? currentYear - DefaultCoverageYearsBack,
            EarliestCoverageYear
        );

        _logger.LogInformation(
            "Starting congressional annual disclosure sync for coverage years {From}-{To}",
            fromYear,
            currentYear
        );

        var houseProcessedIds = await _filingLedger.GetProcessedSourceIds(
            CongressionalFilingKind.HouseAnnualReport,
            ct,
            AnnualParserVersion,
            ReprocessPerCycleLimit
        );
        var senateProcessedIds = await _filingLedger.GetProcessedSourceIds(
            CongressionalFilingKind.SenateAnnualReport,
            ct,
            AnnualParserVersion,
            ReprocessPerCycleLimit
        );

        var houseResult = await FetchReports(
            "House",
            "CongressAnnual.SyncHouse",
            async sp =>
            {
                var client = sp.GetRequiredService<HouseAnnualReportClient>();
                var fetched = new AnnualReportFetchResult();
                for (var year = fromYear; year <= currentYear; year++)
                {
                    var yearResult = await client.GetAnnualReports(year, houseProcessedIds, ct);
                    fetched.Reports.AddRange(yearResult.Reports);
                    fetched.ProcessedFilings.AddRange(yearResult.ProcessedFilings);
                }
                return fetched;
            },
            ct
        );

        // Senate reports are searched by submitted date; reports covering year
        // Y are filed from Y+1 onwards, and any late amendment of an older
        // year inside the window still updates that year.
        var senateResult = await FetchReports(
            "Senate",
            "CongressAnnual.SyncSenate",
            sp =>
                sp.GetRequiredService<SenateAnnualReportClient>()
                    .GetAnnualReports(
                        new DateOnly(fromYear + 1, 1, 1),
                        DateOnly.FromDateTime(DateTime.UtcNow),
                        senateProcessedIds,
                        ct
                    ),
            ct
        );

        var reports = houseResult.Reports.Concat(senateResult.Reports).ToList();

        IReadOnlySet<string> unpersistedReportIds = new HashSet<string>();
        if (reports.Count == 0)
            _logger.LogInformation("No congressional annual disclosure reports found");
        else
            unpersistedReportIds = await ProcessReports(reports, ct);

        // Only after the reports are committed: a failed persist above throws
        // before this point, so unrecorded filings re-fetch next cycle instead
        // of being lost. Reports that were parsed but not stored (the
        // member-not-found guard) stay unrecorded so they keep retrying.
        await _filingLedger.RecordProcessed(
            CongressionalFilingKind.HouseAnnualReport,
            houseResult
                .ProcessedFilings.Where(f => !unpersistedReportIds.Contains(f.SourceId))
                .ToList(),
            ct,
            AnnualParserVersion
        );
        await _filingLedger.RecordProcessed(
            CongressionalFilingKind.SenateAnnualReport,
            senateResult
                .ProcessedFilings.Where(f => !unpersistedReportIds.Contains(f.SourceId))
                .ToList(),
            ct,
            AnnualParserVersion
        );
    }

    private async Task<AnnualReportFetchResult> FetchReports(
        string sourceLabel,
        string errorContext,
        Func<IServiceProvider, Task<AnnualReportFetchResult>> fetch,
        CancellationToken ct
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        try
        {
            return await fetch(scope.ServiceProvider);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SenateAccessDeniedException denial)
        {
            await SenateAccessGate.Record(
                denial,
                _errorReporter,
                _logger,
                "Senate annual report fetch",
                scope.ServiceProvider.GetService<ErrorRepository>(),
                ct
            );
            return new AnnualReportFetchResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch {Source} annual disclosure data", sourceLabel);
            await _errorReporter.Report(ErrorSource.CongressScraper, errorContext, ex);
            return new AnnualReportFetchResult();
        }
    }

    // Returns the source report ids that were parsed but not stored (the
    // member-not-found guard) so the caller leaves their filings unrecorded.
    private async Task<IReadOnlySet<string>> ProcessReports(
        List<AnnualDisclosureReport> reports,
        CancellationToken ct
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var memberIdentityService =
            scope.ServiceProvider.GetRequiredService<ICongressMemberIdentityService>();
        var disclosureRepository =
            scope.ServiceProvider.GetRequiredService<CongressionalAnnualDisclosureRepository>();

        var latest = SelectLatestReports(reports);
        var members = await memberIdentityService.UpsertMembers(
            latest
                .Select(report => new CongressMemberObservation(
                    report.MemberName,
                    report.Position,
                    report.StateDistrict,
                    report.FiledDate
                ))
                .ToList(),
            ct
        );

        var unpersistedReportIds = new HashSet<string>();
        int added = 0,
            replaced = 0,
            unchanged = 0;

        foreach (var report in latest)
        {
            ct.ThrowIfCancellationRequested();

            var memberName = DisclosureParsingHelper.NormalizeMemberName(report.MemberName);
            if (!members.TryGetValue(memberName, out var member))
            {
                _logger.LogWarning("Congress member not found after upsert: {Name}", memberName);
                if (report.ReportId != null)
                    unpersistedReportIds.Add(report.ReportId);
                continue;
            }

            var existing = await disclosureRepository
                .GetAll()
                .FirstOrDefaultAsync(
                    d => d.CongressMemberId == member.Id && d.Year == report.Year,
                    ct
                );

            if (existing == null)
            {
                dbContext.Add(BuildDisclosure(report, member));
                added++;
            }
            else if (ShouldReplace(existing, report))
            {
                ReplaceDisclosure(existing, report, dbContext);
                replaced++;
            }
            else
            {
                unchanged++;
            }
        }

        await dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Congressional annual disclosure sync stored {Added} new and {Replaced} amended reports ({Unchanged} unchanged)",
            added,
            replaced,
            unchanged
        );

        return unpersistedReportIds;
    }

    /// <summary>
    /// The seat to record for a member this cycle. Redistricting moves a member
    /// between districts, so the most recently filed report that states one
    /// wins; reports that state none (every Senate filing) are ignored rather
    /// than treated as "no seat".
    /// </summary>
    internal static string SelectStateDistrict(IEnumerable<AnnualDisclosureReport> reports) =>
        reports
            .Where(r => !string.IsNullOrWhiteSpace(r.StateDistrict))
            .OrderBy(r => r.FiledDate)
            .LastOrDefault()
            ?.StateDistrict.Trim();

    /// <summary>
    /// One report per member and year: the latest filed wins, and an amendment beats the
    /// original on a same-day refiling. Reviewed aliases group by BioGuide identity before
    /// persistence; unresolved names retain position in their exact key so no identity is
    /// inferred from a similar name.
    /// </summary>
    internal static List<AnnualDisclosureReport> SelectLatestReports(
        IEnumerable<AnnualDisclosureReport> reports
    ) =>
        reports
            .GroupBy(r => (IdentityKey: SelectAnnualIdentityKey(r), r.Year))
            .Select(g => g.OrderBy(r => r.FiledDate).ThenBy(r => r.IsAmendment).Last())
            .ToList();

    private static string SelectAnnualIdentityKey(AnnualDisclosureReport report)
    {
        var normalizedName = DisclosureParsingHelper.NormalizeMemberName(report.MemberName);
        var identity = CongressMemberIdentityCatalog.Resolve(normalizedName);
        return identity != null
            ? $"bioguide:{identity.BioguideId}"
            : $"name:{normalizedName}|position:{report.Position}";
    }

    /// <summary>
    /// Amendments replace the stored report in place: a different source
    /// report filed on a later date (or an amendment refiled the same day)
    /// wins. Re-encountering the stored report id rebuilds it in place rather
    /// than skipping it — a filing only comes back round when the ledger
    /// deliberately de-listed it, and that rebuild is the whole mechanism by
    /// which a parser-version bump lands its new fields on rows an older
    /// parser wrote. Rebuilding is idempotent, so a replay costs a row
    /// rewrite and changes nothing else.
    /// </summary>
    internal static bool ShouldReplace(
        CongressionalAnnualDisclosure existing,
        AnnualDisclosureReport incoming
    )
    {
        if (incoming.ReportId == existing.ReportId)
            return true;
        if (incoming.FiledDate != existing.FiledDate)
            return incoming.FiledDate > existing.FiledDate;
        return incoming.IsAmendment;
    }

    /// <summary>
    /// The net-worth band: minimum = Σ asset range minimums − Σ liability
    /// range maximums; maximum = Σ asset range maximums − Σ liability range
    /// minimums. Never a point estimate. A bracket with no ceiling counts at
    /// its floor and leaves its side open: an asset the maximum, a liability
    /// the minimum.
    /// </summary>
    internal static NetWorthBand ComputeNetWorthBand(IReadOnlyList<AnnualDisclosureLineItem> lines)
    {
        long assetMinimums = 0,
            assetMaximums = 0,
            liabilityMinimums = 0,
            liabilityMaximums = 0;
        bool openEndedAsset = false,
            openEndedLiability = false;

        foreach (var line in lines)
        {
            if (line.Kind == CongressionalDisclosureLineKind.Asset)
            {
                assetMinimums += line.RangeMinimum;
                assetMaximums += line.RangeMaximum;
                openEndedAsset |= line.RangeOpenEnded;
            }
            else
            {
                liabilityMinimums += line.RangeMinimum;
                liabilityMaximums += line.RangeMaximum;
                openEndedLiability |= line.RangeOpenEnded;
            }
        }

        return new NetWorthBand(
            assetMinimums - liabilityMaximums,
            assetMaximums - liabilityMinimums,
            MinimumOpenEnded: openEndedLiability,
            MaximumOpenEnded: openEndedAsset
        );
    }

    internal readonly record struct NetWorthBand(
        long Minimum,
        long Maximum,
        bool MinimumOpenEnded,
        bool MaximumOpenEnded
    );

    private static CongressionalAnnualDisclosure BuildDisclosure(
        AnnualDisclosureReport report,
        CongressMember member
    )
    {
        var band = ComputeNetWorthBand(report.Lines);
        return new CongressionalAnnualDisclosure
        {
            CongressMemberId = member.Id,
            Year = report.Year,
            FiledDate = report.FiledDate,
            ReportId = report.ReportId,
            NetWorthMinimum = band.Minimum,
            NetWorthMaximum = band.Maximum,
            NetWorthMinimumOpenEnded = band.MinimumOpenEnded,
            NetWorthMaximumOpenEnded = band.MaximumOpenEnded,
            Lines = report.Lines.Select(BuildLine).ToList(),
        };
    }

    private static void ReplaceDisclosure(
        CongressionalAnnualDisclosure existing,
        AnnualDisclosureReport report,
        EquiblesFinancialDbContext dbContext
    )
    {
        var band = ComputeNetWorthBand(report.Lines);
        existing.FiledDate = report.FiledDate;
        existing.ReportId = report.ReportId;
        existing.NetWorthMinimum = band.Minimum;
        existing.NetWorthMaximum = band.Maximum;
        existing.NetWorthMinimumOpenEnded = band.MinimumOpenEnded;
        existing.NetWorthMaximumOpenEnded = band.MaximumOpenEnded;

        dbContext.RemoveRange(existing.Lines);
        existing.Lines = report
            .Lines.Select(l =>
            {
                var line = BuildLine(l);
                line.CongressionalAnnualDisclosureId = existing.Id;
                return line;
            })
            .ToList();
    }

    private static CongressionalDisclosureLine BuildLine(AnnualDisclosureLineItem item) =>
        new()
        {
            Kind = item.Kind,
            Description = item.Description,
            RangeMinimum = item.RangeMinimum,
            RangeMaximum = item.RangeMaximum,
            RangeOpenEnded = item.RangeOpenEnded,
            AssetType = item.AssetType,
            IncomeType = item.IncomeType,
            IncomeMinimum = item.IncomeMinimum,
            IncomeMaximum = item.IncomeMaximum,
            IncomeOpenEnded = item.IncomeOpenEnded,
        };
}
