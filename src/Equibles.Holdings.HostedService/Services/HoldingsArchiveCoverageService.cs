using System.Globalization;
using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>Reconciles source positions independently of successful import markers.</summary>
[Service]
public class HoldingsArchiveCoverageService(
    HoldingsImportService importer,
    HoldingsDataSetClient dataSets,
    ProcessedDataSetRepository processed,
    InstitutionalHolderRepository holders,
    InstitutionalHoldingRepository holdings,
    HoldingsImportFailureRepository failures,
    HoldingsCusipRescanRepository rescans,
    HoldingsRealtimeReplaySignal signal,
    ILogger<HoldingsArchiveCoverageService> logger
)
{
    // The daily backstop, a little under the bulk cycle; the worker wakes when a skipped audit falls due.
    internal static readonly TimeSpan AuditInterval = TimeSpan.FromHours(20);

    // Returns when a skipped audit falls due, or null once it ran or had nothing to audit.
    public async Task<DateTime?> AuditLatest(
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var names = await processed
            .GetAll()
            .Select(row => row.FileName)
            .ToListAsync(cancellationToken);
        var latest = names
            .Select(name => new
            {
                Name = name,
                End = Holdings13FRealtimeWorker.ParseDataSetEndDate(name),
            })
            .Where(row => row.End != null)
            .OrderByDescending(row => row.End)
            .FirstOrDefault();
        if (latest == null || latest.End < minReportDate)
            return null;
        if (await rescans.IsReplayBatchUnread(DateTime.UtcNow, cancellationToken))
        {
            logger.LogInformation(
                "13F source coverage waits for what a CUSIP replay batch converted"
            );
            return null;
        }
        if (await CurrentUntil(cancellationToken) is { } due)
        {
            logger.LogInformation(
                "13F source coverage unchanged since its last audit; next audit due {Due:u}",
                due
            );
            return due;
        }
        var queued = await processed.QueueCoverageAudit(cancellationToken) != 0;
        using var archive = await dataSets.DownloadDataSet(latest.Name, cancellationToken);
        if (!await Audit(archive, minReportDate, cancellationToken))
        {
            // The marker shows on every issuer, for as long as the batch would keep the audit waiting.
            if (queued)
                await processed.WithdrawCoverageAudit(cancellationToken);
            return null;
        }
        await processed.CompleteCoverageAudit(cancellationToken);
        return null;
    }

    // The audit compares the newest archive with every filer's stored book, so between data set
    // imports, rescans and interrupted audits a rerun only repeats its last answer.
    internal async Task<DateTime?> CurrentUntil(CancellationToken cancellationToken)
    {
        var audited = await processed
            .GetByFileName(ProcessedDataSet.CoverageAuditedFileName)
            .Select(row => (DateTime?)row.CreationTime)
            .SingleOrDefaultAsync(cancellationToken);
        if (audited is not { } at || at < DateTime.UtcNow - AuditInterval)
            return null;
        // A data set import, a replay or rescan marker, or an audit interrupted since then.
        if (await processed.GetAll().AnyAsync(row => row.CreationTime > at, cancellationToken))
            return null;
        if (
            await rescans
                .GetAll()
                .AnyAsync(row => row.CompletedAt == null || row.CompletedAt > at, cancellationToken)
        )
            return null;
        return at + AuditInterval;
    }

    // Returns false, having judged nothing, when a replay batch began before the numbers were read.
    internal async Task<bool> Audit(
        ZipArchive archive,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var context = await importer.ReadCoverageContext(archive, minReportDate, cancellationToken);
        // Asked again once the numbers are mapped: one the batch converted has no scan to queue its
        // filings yet, and each would be recorded as missing and withheld for every issuer.
        if (await rescans.IsReplayBatchUnread(DateTime.UtcNow, cancellationToken))
            return false;
        var dated = context
            .Submissions.Values.Where(row =>
                TryParseDateOnly(row.PeriodOfReport, out var date)
                && date <= DateOnly.FromDateTime(DateTime.UtcNow)
                && date.Month % 3 == 0
                && date.Day == DateTime.DaysInMonth(date.Year, date.Month)
            )
            .ToList();
        if (dated.Count == 0)
            throw new InvalidDataException(
                "The source archive has no completed 13F reporting quarter to audit."
            );
        var reportDate = dated.Max(row =>
        {
            TryParseDateOnly(row.PeriodOfReport, out var date);
            return date;
        });
        var selected = dated
            .Where(row =>
            {
                TryParseDateOnly(row.PeriodOfReport, out var date);
                return date == reportDate;
            })
            .ToDictionary(row => row.AccessionNumber);
        var latestFilings = selected
            .Values.GroupBy(row => row.Cik)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(row =>
                        {
                            TryParseDateOnly(row.FilingDate, out var date);
                            return new { FilingDate = date, row.AccessionNumber };
                        })
                        .OrderBy(row => row.FilingDate)
                        .ThenBy(row => row.AccessionNumber, StringComparer.Ordinal)
                        .Last()
            );
        var allCiks = selected.Values.Select(row => row.Cik).Distinct().ToList();
        var holderIds = (await holders.GetByCiks(allCiks, cancellationToken)).ToDictionary(
            row => row.Cik,
            row => row.Id
        );
        var pending = await failures
            .GetAll()
            .Where(row => row.ResolvedAt == null)
            .Select(row => row.AccessionNumber)
            .ToHashSetAsync(cancellationToken);
        var applied = await LateCoverage.Load(
            holdings,
            selected.Keys,
            importer.EnforcesLatePositions,
            cancellationToken
        );
        var additions = await ReadAdditionKeys(context, selected, cancellationToken);
        var expected = new Dictionary<PositionKey, HashSet<string>>();
        var expectedShares = new Dictionary<PositionKey, decimal?>();
        string accession = null;
        var checkedFilings = 0;
        var missingFilings = 0;
        var laterFilings = 0;
        var ambiguousFilings = 0;

        async Task Check()
        {
            if (
                accession == null
                || expected.Count == 0
                || !selected.TryGetValue(accession, out var submission)
            )
                return;
            holderIds.TryGetValue(submission.Cik, out var holderId);
            var stored = await holdings
                .GetAll()
                .Where(row =>
                    row.InstitutionalHolderId == holderId
                    && row.ReportDate == reportDate
                    && row.FilingType == FilingType.Form13F
                )
                .Select(row => new
                {
                    row.Id,
                    row.EquityIssuerId,
                    row.Cusip,
                    row.ShareType,
                    row.OptionType,
                    row.FilingDate,
                    row.AccessionNumber,
                    row.Shares,
                })
                .ToListAsync(cancellationToken);
            // A later restatement may legitimately remove a source position. Its own import
            // and recovery record own that newer book; never reintroduce an old position here.
            var latest = latestFilings[submission.Cik];
            var later =
                stored.Any(row =>
                    row.FilingDate > latest.FilingDate
                    || (
                        row.FilingDate == latest.FilingDate
                        && string.CompareOrdinal(row.AccessionNumber, latest.AccessionNumber) > 0
                    )
                )
                || await holdings
                    .GetFilingsByHolder(new InstitutionalHolder { Id = holderId }, reportDate)
                    .AnyAsync(
                        row =>
                            row.FilingType == FilingType.Form13F
                            && (
                                row.FilingDate > latest.FilingDate
                                || (
                                    row.FilingDate == latest.FilingDate
                                    && string.Compare(row.AccessionNumber, latest.AccessionNumber)
                                        > 0
                                )
                            ),
                        cancellationToken
                    );
            if (later)
            {
                laterFilings++;
                return;
            }
            checkedFilings++;
            var actual = stored.ToLookup(row =>
                (row.EquityIssuerId, row.Cusip?.ToUpperInvariant(), row.ShareType, row.OptionType)
            );
            var matched = new HashSet<Guid>();
            var complete = true;
            var ambiguous = false;
            foreach (var (key, cusips) in expected)
            {
                // NEW HOLDINGS replaces overlapping persistence keys, but leaves the rest of
                // the base book intact. Do not demand the overwritten CUSIP from an older key.
                if (
                    additions.TryGetValue((submission.Cik, key), out var addition)
                    && HoldingsImportService.CompareByFilingDateThenAccession(addition, submission)
                        > 0
                )
                    continue;
                // The importer merges source CUSIPs at this exact listing/share/option key.
                // A stored representative must belong to that source group. Its display label
                // may have been retained by replay; multiple observations stay a refusal.
                var matches = cusips
                    .SelectMany(cusip => actual[(key.Issuer, cusip, key.Shares, key.Option)])
                    .ToList();
                var decisions = applied[accession]
                    .Where(p =>
                        key.ListedTicker == null
                        && key.Shares == ShareType.Shares
                        && key.Option == null
                        && p.Issuer == key.Issuer
                        && p.Report == reportDate
                    )
                    .ToList();
                if (decisions.Count > 0)
                {
                    if (
                        !cusips.SetEquals(decisions.Select(p => p.Cusip))
                        || expectedShares[key] != decisions.Sum(p => (decimal)p.Raw)
                    )
                        complete = false;
                    var active = decisions.Where(p => !p.Superseded).ToList();
                    var published = active.Sum(p => p.Published);
                    if (published == 0)
                    {
                        if (matches.Any(h => h.AccessionNumber == accession))
                            complete = false;
                        continue;
                    }
                    if (
                        matches.Count == 1
                        && (
                            matches[0].Shares != published
                            || !active.Any(p => p.Stored == matches[0].Cusip)
                        )
                    )
                        complete = false;
                }
                if (matches.Count > 1 || (matches.Count == 1 && !matched.Add(matches[0].Id)))
                    ambiguous = true;
                if (matches.Count != 1)
                    complete = false;
                else if (matches[0].AccessionNumber != accession)
                    // A later filing rollup cannot certify that its positions replaced the old
                    // book. Preserve source-side quantity repairs, but require current provenance.
                    complete = false;
                else if (
                    decisions.Count == 0
                    && cusips.Count > 1
                    && matches[0].Shares != expectedShares[key]
                )
                    // Presence of just one source leg does not prove that the importer combined
                    // the group. Unknown or altered counts remain pending for investigation.
                    complete = false;
            }
            // Replaying a group that now resolves two retained securities to one key could
            // combine their shares. Identity repair must precede any ordinary recovery.
            if (ambiguous)
            {
                ambiguousFilings++;
                return;
            }
            if (complete)
                return;
            missingFilings++;
            if (!pending.Add(accession))
                return;
            if (!TryParseDateOnly(submission.FilingDate, out var filed))
                throw new InvalidDataException(
                    "A source filing with missing positions has no filing date."
                );
            await failures.Record(
                accession,
                submission.Cik,
                filed,
                reportDate,
                HoldingsImportFailureReason.MissingSourcePosition,
                cancellationToken
            );
        }

        var infoTable = FindEntry(archive, "INFOTABLE.tsv");
        await foreach (var row in context.TsvParser.ParseEntry(infoTable))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = GetValue(row, "ACCESSION_NUMBER");
            if (next != accession)
            {
                await Check();
                expected.Clear();
                expectedShares.Clear();
                accession = next;
            }
            if (!selected.ContainsKey(next))
                continue;
            var cusip = GetValue(row, "CUSIP");
            if (!context.CusipMapping.TryGetValue(cusip, out var target))
                continue;
            var key = Key(target, row);
            if (!expected.TryGetValue(key, out var cusips))
            {
                expected[key] = cusips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                expectedShares[key] = 0;
            }
            cusips.Add(cusip.ToUpperInvariant());
            expectedShares[key] = long.TryParse(
                GetValue(row, "SSHPRNAMT"),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var shares
            )
                ? expectedShares[key] + shares
                : null;
        }
        await Check();
        if (missingFilings > 0)
            signal.RequestReplay();
        logger.LogInformation(
            "13F source coverage for {ReportDate}: checked {Checked} filings, {Missing} with missing or stale tracked positions queued; {Later} have newer filings",
            reportDate,
            checkedFilings,
            missingFilings,
            laterFilings
        );
        if (ambiguousFilings > 0)
            throw new InvalidDataException(
                $"13F source coverage remains incomplete: {ambiguousFilings} filing(s) have "
                    + "ambiguous retained security identities and require identity reconciliation before replay."
            );
        return true;
    }

    private readonly record struct PositionKey(
        Guid Issuer,
        string ListedTicker,
        ShareType Shares,
        OptionType? Option
    );

    private static PositionKey Key(CusipTarget target, Dictionary<string, string> row) =>
        new(
            target.CommonStockId,
            target.ListedTicker,
            ParseShareType(GetValue(row, "SSHPRNAMTTYPE")),
            ParseOptionType(GetValue(row, "PUTCALL"))
        );

    private static async Task<
        Dictionary<(string Cik, PositionKey Position), SubmissionRow>
    > ReadAdditionKeys(
        ImportContext context,
        Dictionary<string, SubmissionRow> selected,
        CancellationToken cancellationToken
    )
    {
        var additions = selected
            .Where(pair => HoldingsImportService.IsNewHoldingsAmendment(pair.Key, context))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var latest = new Dictionary<(string Cik, PositionKey Position), SubmissionRow>();
        if (additions.Count == 0)
            return latest;
        // Retain only additive-amendment keys, rather than buffering the whole quarterly corpus.
        await foreach (
            var row in context.TsvParser.ParseEntry(FindEntry(context.Archive, "INFOTABLE.tsv"))
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !additions.TryGetValue(GetValue(row, "ACCESSION_NUMBER"), out var submission)
                || !context.CusipMapping.TryGetValue(GetValue(row, "CUSIP"), out var target)
            )
                continue;
            var key = (submission.Cik, Key(target, row));
            if (
                !latest.TryGetValue(key, out var previous)
                || HoldingsImportService.CompareByFilingDateThenAccession(submission, previous) > 0
            )
                latest[key] = submission;
        }
        return latest;
    }
}
