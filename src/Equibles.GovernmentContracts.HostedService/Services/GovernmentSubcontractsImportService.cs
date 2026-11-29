using System.Runtime.ExceptionServices;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.GovernmentContracts.Data;
using Equibles.GovernmentContracts.Data.Models;
using Equibles.GovernmentContracts.Repositories;
using Equibles.Integrations.GovernmentContracts;
using Equibles.Integrations.GovernmentContracts.Contracts;
using Equibles.Integrations.GovernmentContracts.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// Imports the subcontracts prime contractors report under federal contracts, from
/// USAspending's contract subawards download: every prime contractor and subcontractor pair of
/// a federal fiscal year, whoever the two are, with each party resolved to a listed company
/// where its identity names one (<see cref="SubcontractPartyResolver"/>).
///
/// A fiscal year is read whole and rebuilt, never followed by a cursor: reports reach
/// USAspending for months after the work they describe (a third arrive more than a month
/// late, a tenth more than a year), and the download carries no date a late report could be
/// found by. Amounts are left out: a report states one change to a subaward, negative when
/// money is taken back, so summing reports states no total.
/// </summary>
[Service]
public class GovernmentSubcontractsImportService : IImporter
{
    // The current fiscal year and the two before it stay current; an older year keeps the pairs it has.
    internal const int FiscalYearsRead = 3;

    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);

    // A download that failed, or that was refused as implausible, is asked for again sooner.
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromDays(1);

    // A fiscal year takes about two hours to generate; a request silent this long was dropped.
    internal static readonly TimeSpan MaxGeneration = TimeSpan.FromHours(24);

    // Read one at a time, up to three requests each (a party with no recipient is asked for at every level).
    internal const int ProfilesPerCycle = 1500;

    // The gap kept between two parties whatever the API's latency: USAspending drops the
    // connections of an address reading about five profiles a second, and that would fail the
    // awards lane sharing the client too. A party with no recipient costs three requests.
    internal TimeSpan ProfilePause { get; set; } = TimeSpan.FromSeconds(1);

    // A profile that still fails after the client's retries is skipped for a while; more than
    // this many one after another is an outage, and the reading stops.
    internal const int MaxProfileFailuresInARow = 3;

    // Readings saved and decided together. Reading a cycle's parties takes hours and every
    // deploy restarts the worker, so a restart loses at most this many readings and the
    // parties read before them are already linked.
    internal int ProfileBatchSize { get; set; } = 25;

    // Ownership moves, so a reading is taken again after this long.
    internal const int ProfileStalenessDays = 180;

    internal const int FailedProfileRetryDays = 7;

    private const int SaveBatchSize = 200;
    private const int PartyBatchSize = 2000;
    private const int DescriptionLength = 1000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IUsaSpendingClient _client;
    private readonly RecipientResolver _resolver;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GovernmentSubcontractsImportService> _logger;
    private readonly SubsidiaryListCapture _subsidiaryLists;

    public GovernmentSubcontractsImportService(
        IServiceScopeFactory scopeFactory,
        IUsaSpendingClient client,
        RecipientResolver resolver,
        ErrorReporter errorReporter,
        TimeProvider timeProvider,
        ILogger<GovernmentSubcontractsImportService> logger,
        SubsidiaryListCapture subsidiaryLists = null
    )
    {
        _scopeFactory = scopeFactory;
        _client = client;
        _resolver = resolver;
        _errorReporter = errorReporter;
        _timeProvider = timeProvider;
        _logger = logger;
        _subsidiaryLists = subsidiaryLists;
    }

    /// <summary>True when this cycle left work it could continue straight away: profiles still due, or a fiscal year still to request.</summary>
    public bool BacklogRemains { get; private set; }

    public async Task Import(CancellationToken cancellationToken)
    {
        BacklogRemains = false;
        var directory = await _resolver.BuildSubcontractDirectory(cancellationToken);
        if (directory.Names.Count == 0)
        {
            _logger.LogWarning(
                "Government subcontracts import skipped: the stock directory is empty"
            );
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var lists = await LoadSubsidiaryLists(now, cancellationToken);
        directory = directory with { SubsidiaryLists = lists };
        // A failing download step must not stop the parties already stored from being read and decided.
        var failure = await AdvanceDownload(now, cancellationToken);
        // Without the lists every confirmed subsidiary would read as unconfirmed for a cycle;
        // the next cycle that loads them decides every party.
        if (lists != null)
        {
            // Before another profile is read: a cycle stopped part-way must not hold back a stored reading's link.
            await DecideParties(directory, null, cancellationToken);
            await CaptureSubsidiaryLists(now, directory, lists, cancellationToken);
        }
        var outage = await ReadProfiles(now, directory, cancellationToken);
        // What was read and decided before the failure is saved; the cycle still fails so the worker backs off.
        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        if (outage != null)
            throw new HttpRequestException(
                "USAspending recipient profiles keep failing; the reading stopped for this cycle",
                outage
            );
    }

    /// <summary>
    /// Runs the download step and returns the failure that stopped it, if one did, whatever its
    /// kind: an answer that is no download or a save the database refuses must not stop the
    /// stored parties being read either. A request that keeps failing would do so every cycle
    /// for good, so one older than <see cref="MaxGeneration"/> is dropped and the fiscal year
    /// requested afresh.
    /// </summary>
    private async Task<Exception> AdvanceDownload(DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            await RequestOrReadDownload(now, cancellationToken);
            return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            using var scope = _scopeFactory.CreateScope();
            var scans =
                scope.ServiceProvider.GetRequiredService<GovernmentSubcontractScanRepository>();
            var expired = await scans
                .GetAll()
                .Where(scan =>
                    scan.PendingFileName != null && scan.RequestedAt < now - MaxGeneration
                )
                .ToListAsync(cancellationToken);
            foreach (var scan in expired)
            {
                _logger.LogWarning(
                    exception,
                    "Government subcontracts: the fiscal year {Year} download {File} could not be read for {Hours} hours; it will be requested again",
                    scan.FiscalYear,
                    scan.PendingFileName,
                    MaxGeneration.TotalHours
                );
                scan.PendingFileName = null;
                scan.PendingFileUrl = null;
            }
            if (expired.Count > 0)
                await scans.SaveChanges();
            return exception;
        }
    }

    /// <summary>
    /// One download at a time: reads the pending one once USAspending has generated it, and
    /// otherwise requests the fiscal year that has waited longest. The request is stored, so a
    /// restart picks the same download up instead of asking for it again.
    /// </summary>
    private async Task RequestOrReadDownload(DateTime now, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var scans = scope.ServiceProvider.GetRequiredService<GovernmentSubcontractScanRepository>();
        var stored = await scans.GetAll().ToListAsync(cancellationToken);

        var pending = stored
            .Where(scan => scan.PendingFileName != null)
            .OrderBy(scan => scan.RequestedAt)
            .FirstOrDefault();
        if (pending != null)
        {
            var status = await _client.GetDownloadStatus(
                pending.PendingFileName,
                cancellationToken
            );
            if (status.Status == UsaSpendingDownload.Finished)
            {
                await ImportDownload(scope, pending, status, now, cancellationToken);
                BacklogRemains = true;
            }
            else if (
                status.Status == UsaSpendingDownload.Failed
                || now - pending.RequestedAt > MaxGeneration
            )
            {
                _logger.LogWarning(
                    "Government subcontracts: the fiscal year {Year} download {File} did not finish ({Status}: {Message}); it will be requested again",
                    pending.FiscalYear,
                    pending.PendingFileName,
                    status.Status,
                    status.Message
                );
                pending.PendingFileName = null;
                pending.PendingFileUrl = null;
                await scans.SaveChanges();
            }
            return;
        }

        var today = DateOnly.FromDateTime(now);
        var currentYear = FederalFiscalYear.Of(today);
        var due = Enumerable
            .Range(0, FiscalYearsRead)
            .Select(back => currentYear - back)
            .Select(year => new
            {
                Year = year,
                Scan = stored.FirstOrDefault(scan => scan.FiscalYear == year),
            })
            .Where(candidate => IsDue(candidate.Scan, now))
            // A year never read comes first, newest first; then the year read longest ago.
            .OrderBy(candidate => candidate.Scan?.ImportedAt != null)
            .ThenBy(candidate => candidate.Scan?.ImportedAt)
            .ThenByDescending(candidate => candidate.Year)
            .FirstOrDefault();
        if (due == null)
            return;

        var end = FederalFiscalYear.End(due.Year);
        var download = await _client.RequestSubawardDownload(
            FederalFiscalYear.Start(due.Year),
            end < today ? end : today,
            cancellationToken
        );
        if (string.IsNullOrWhiteSpace(download.FileName) || download.FileName.Length > 256)
            throw new InvalidDataException(
                "USAspending answered a subaward download request without a usable file name."
            );

        var scan = due.Scan;
        if (scan == null)
        {
            scan = new GovernmentSubcontractScan { FiscalYear = due.Year };
            scans.Add(scan);
        }
        scan.PendingFileName = download.FileName;
        scan.PendingFileUrl = download.FileUrl.TruncateToFit(512);
        scan.RequestedAt = now;
        await scans.SaveChanges();
        _logger.LogInformation(
            "Government subcontracts: requested the fiscal year {Year} download {File}",
            due.Year,
            download.FileName
        );
    }

    /// <summary>
    /// A fiscal year is requested again a week after its last request was read, and a day after
    /// one that was not: reading a download is the only thing that proves the request worked.
    /// </summary>
    internal static bool IsDue(GovernmentSubcontractScan scan, DateTime now)
    {
        if (scan?.RequestedAt is not { } requestedAt)
            return true;
        var read = scan.ImportedAt >= requestedAt;
        return now - requestedAt >= (read ? RefreshInterval : RetryInterval);
    }

    private async Task ImportDownload(
        IServiceScope scope,
        GovernmentSubcontractScan scan,
        UsaSpendingDownload status,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var scans = scope.ServiceProvider.GetRequiredService<GovernmentSubcontractScanRepository>();
        var address = status.FileUrl ?? scan.PendingFileUrl;
        SubcontractSlice slice = null;
        string refusal = null;
        if (!IsUsaSpendingFile(address))
            refusal = "it names no USAspending file address";
        else
        {
            try
            {
                slice = await ReadDownload(address, scan.FiscalYear, cancellationToken);
            }
            catch (InvalidDataException exception)
            {
                // A damaged archive or a changed export; a failed transfer is not caught and is tried again next cycle.
                refusal = exception.Message;
            }
        }

        // Reports only accumulate in a fiscal year, so a download holding none, or far fewer
        // than the last one, is a broken export: reading it would delete the year's pairs.
        if (slice != null && (slice.Pairs.Count == 0 || slice.Reports < scan.ReportCount / 2))
            refusal =
                $"it holds {slice.Reports} reports where the last one held {scan.ReportCount}";
        if (slice == null || refusal != null)
        {
            // The request is dropped, so the year is asked for afresh after the retry interval.
            scan.PendingFileName = null;
            scan.PendingFileUrl = null;
            await scans.SaveChanges();
            await _errorReporter.Report(
                ErrorSource.GovernmentContractsScraper,
                "GovernmentSubcontractsImport.ImportDownload",
                new InvalidDataException(
                    $"The fiscal year {scan.FiscalYear} subaward download was refused and the stored pairs kept: {refusal}"
                ),
                $"file: {status.FileName}"
            );
            return;
        }

        var (added, removed) = await Store(scope, scan.FiscalYear, slice, cancellationToken);
        scan.PendingFileName = null;
        scan.PendingFileUrl = null;
        scan.ImportedAt = now;
        scan.ReportCount = slice.Reports;
        // One save for the pairs, the parties and the scan row: a failure leaves the year as it was, download still pending.
        await scans.SaveChanges();
        _logger.LogInformation(
            "Government subcontracts fiscal year {Year}: {Reports} reports, {Pairs} pairs ({Added} new, {Removed} gone), {Parties} parties",
            scan.FiscalYear,
            slice.Reports,
            slice.Pairs.Count,
            added,
            removed,
            slice.Parties.Count
        );
    }

    private async Task<SubcontractSlice> ReadDownload(
        string address,
        int fiscalYear,
        CancellationToken cancellationToken
    )
    {
        var path = Path.Join(Path.GetTempPath(), $"usaspending-subawards-{Guid.NewGuid():N}.zip");
        await using var file = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous
        );
        await _client.DownloadFile(address, file, cancellationToken);
        file.Position = 0;
        return SubcontractSlice.Read(UsaSpendingSubawardFile.Read(file), fiscalYear);
    }

    // The address comes from the API's answer; only a file on USAspending's own hosts is fetched.
    private static bool IsUsaSpendingFile(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (
            uri.Host.Equals("usaspending.gov", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".usaspending.gov", StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// Brings the stored fiscal year in line with the download: pairs the download no longer
    /// holds go, the rest are updated in place, and every party is recorded with what the
    /// reports say about it. Nothing is saved here; the caller saves it with the scan row.
    /// </summary>
    private static async Task<(int Added, int Removed)> Store(
        IServiceScope scope,
        int fiscalYear,
        SubcontractSlice slice,
        CancellationToken cancellationToken
    )
    {
        var parties =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractPartyRepository>();
        var known = new Dictionary<string, GovernmentSubcontractParty>(StringComparer.Ordinal);
        foreach (var ueis in slice.Parties.Keys.Chunk(PartyBatchSize))
        {
            foreach (var party in await parties.GetByUeis(ueis).ToListAsync(cancellationToken))
                known[party.Uei] = party;
        }

        foreach (var (uei, seen) in slice.Parties)
        {
            if (!known.TryGetValue(uei, out var party))
            {
                party = new GovernmentSubcontractParty { Uei = uei };
                known[uei] = party;
                parties.Add(party);
            }
            // The party is described by the fiscal year holding its newest report: an older year
            // read afterwards puts no earlier name back, and a parent only an earlier year named
            // stops counting against it.
            if (party.Name == null || seen.NameAsOf >= party.NameAsOf)
            {
                party.Name = seen.Name.Trim().TruncateToFit(512);
                party.NameAsOf = seen.NameAsOf;
                party.CountryCode = seen.CountryCode.TruncateToFit(8);
                party.ReportedParentNames = GovernmentContractsImportService.JoinParentNames(
                    seen.ParentNames.Select(name => name.Trim()).ToList()
                );
            }
        }

        var pairs = scope.ServiceProvider.GetRequiredService<GovernmentSubcontractRepository>();
        var stored = (
            await pairs.GetByFiscalYear(fiscalYear).ToListAsync(cancellationToken)
        ).ToDictionary(pair => (pair.PrimeUei, pair.SubcontractorUei));
        var added = 0;
        foreach (var (key, totals) in slice.Pairs)
        {
            if (!stored.Remove(key, out var pair))
            {
                pair = new GovernmentSubcontract
                {
                    FiscalYear = fiscalYear,
                    PrimeUei = key.Prime,
                    SubcontractorUei = key.Subcontractor,
                };
                pairs.Add(pair);
                added++;
            }
            pair.PrimeName = totals.PrimeName.Trim().TruncateToFit(512);
            pair.SubcontractorName = totals.SubcontractorName.Trim().TruncateToFit(512);
            pair.PrimeEquityIssuerId = known[key.Prime].EquityIssuerId;
            pair.SubcontractorEquityIssuerId = known[key.Subcontractor].EquityIssuerId;
            pair.ReportCount = totals.ReportCount;
            pair.FirstActionDate = totals.FirstActionDate;
            pair.LastActionDate = totals.LastActionDate;
            // A key cut short would point at no award, so one that does not fit is left out.
            pair.LatestPrimeAwardKey =
                totals.LatestPrimeAwardKey?.Length <= 128 ? totals.LatestPrimeAwardKey : null;
            pair.LatestAwardingAgency = totals.LatestAwardingAgency.TruncateToFit(256);
            pair.LatestDescription = totals.LatestDescription.TruncateToFit(DescriptionLength);
        }

        // What is left in the stored set is no longer reported: a prime contractor withdrew or corrected the report.
        foreach (var gone in stored.Values)
            pairs.Delete(gone);
        return (added, stored.Count);
    }

    /// <summary>
    /// Reads the subsidiary lists of the owners whose newest annual report was not looked at, and
    /// decides each owner's parties again as soon as its list is stored. A failure stops nothing
    /// else: SEC answers are not USAspending's, and the profiles still have to be read.
    /// </summary>
    private async Task CaptureSubsidiaryLists(
        DateTime now,
        SubcontractIssuerDirectory directory,
        Dictionary<Guid, SubsidiaryList> lists,
        CancellationToken cancellationToken
    )
    {
        if (_subsidiaryLists == null)
            return;
        List<(Guid IssuerId, Guid DocumentId)> due;
        try
        {
            due = await _subsidiaryLists.Due(now, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "Government subcontracts: the owners due a subsidiary list could not be listed"
            );
            return;
        }
        if (due.Count > SubsidiaryListCapture.OwnersPerCycle)
            BacklogRemains = true;

        var failedInARow = 0;
        foreach (var (issuerId, documentId) in due.Take(SubsidiaryListCapture.OwnersPerCycle))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var list = await _subsidiaryLists.Capture(
                    issuerId,
                    documentId,
                    now,
                    cancellationToken
                );
                failedInARow = 0;
                // A report without a list keeps the list in use until it ages out.
                if (list == null)
                    continue;
                lists[issuerId] = list;
                await DecideParties(
                    directory,
                    await OwnedBy(issuerId, cancellationToken),
                    cancellationToken
                );
            }
            // Whatever failed, a timeout or one company's odd filing: left unrecorded, the same
            // company would come first and fail again every cycle.
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "Government subcontracts: the subsidiary list of company {Issuer} could not be read; it is tried again in {Days} days",
                    issuerId,
                    SubsidiaryListCapture.FailedRetryDays
                );
                try
                {
                    await _subsidiaryLists.RecordFailure(issuerId, now, cancellationToken);
                }
                catch (Exception recording) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        recording,
                        "Government subcontracts: the failed subsidiary list of company {Issuer} could not be recorded",
                        issuerId
                    );
                }
                // One after another is SEC refusing the address, not anything about one company.
                if (++failedInARow >= MaxProfileFailuresInARow)
                    return;
            }
        }
    }

    // Null when the stored lists cannot be loaded; nothing but the decisions that read them waits on them.
    private async Task<Dictionary<Guid, SubsidiaryList>> LoadSubsidiaryLists(
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        if (_subsidiaryLists == null)
            return [];
        try
        {
            return await _subsidiaryLists.Load(now, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "Government subcontracts: the stored subsidiary lists could not be loaded"
            );
            return null;
        }
    }

    // The parties linked to a company through their owner, which its list can confirm or not.
    private async Task<List<string>> OwnedBy(Guid issuerId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var parties =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractPartyRepository>();
        return await parties
            .GetAll()
            .Where(party =>
                party.EquityIssuerId == issuerId
                && (
                    party.Match == GovernmentSubcontractPartyMatch.Parent
                    || party.Match == GovernmentSubcontractPartyMatch.ListedSubsidiary
                )
            )
            .Select(party => party.Uei)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Reads the recipient profile of the parties due one, never-read parties first. Returns
    /// the failure that stopped the reading when profiles fail one after another, which is an
    /// outage rather than anything about one party.
    /// </summary>
    private async Task<Exception> ReadProfiles(
        DateTime now,
        SubcontractIssuerDirectory directory,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var parties =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractPartyRepository>();
        var due = await parties
            .GetDueForProfile(
                now.AddDays(-ProfileStalenessDays),
                now.AddDays(-FailedProfileRetryDays)
            )
            .Take(ProfilesPerCycle + 1)
            .ToListAsync(cancellationToken);
        if (due.Count > ProfilesPerCycle)
            BacklogRemains = true;

        var failedInARow = 0;
        Exception outage = null;
        var batch = new List<string>();
        foreach (var party in due.Take(ProfilesPerCycle))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(ProfilePause, _timeProvider, cancellationToken);
            batch.Add(party.Uei);
            try
            {
                Record(
                    party,
                    await _client.GetRecipientProfileByUei(party.Uei, cancellationToken),
                    now
                );
                failedInARow = 0;
            }
            // An answer that is not a profile is that party's failure too, or it would stop every cycle at the same party.
            catch (Exception exception) when (exception is HttpRequestException or JsonException)
            {
                // Each failed party waits out the retry period, in an outage too: left due, a
                // run of parties whose profile always fails would stop every later cycle at
                // the same place and nobody after them would ever be read.
                party.ProfileFailedAt = now;
                _logger.LogWarning(
                    exception,
                    "Government subcontracts: the recipient profile of {Uei} keeps failing; it is tried again in {Days} days",
                    party.Uei,
                    FailedProfileRetryDays
                );
                if (++failedInARow > MaxProfileFailuresInARow)
                {
                    outage = exception;
                    break;
                }
            }

            if (batch.Count >= ProfileBatchSize)
                await SaveBatch();
        }

        await SaveBatch();
        return outage;

        async Task SaveBatch()
        {
            await parties.SaveChanges();
            if (batch.Count > 0)
                await DecideParties(directory, batch, cancellationToken);
            batch.Clear();
        }
    }

    /// <summary>
    /// Stores what a profile says about a party. No profile is an answer too: USAspending holds
    /// a recipient only for an entity that held a prime award.
    /// </summary>
    internal static void Record(
        GovernmentSubcontractParty party,
        UsaSpendingRecipientProfile profile,
        DateTime now
    )
    {
        party.ProfileReadAt = now;
        party.ProfileFailedAt = null;
        var owner = GovernmentContractsImportService.ChooseParent(profile);
        var itself = owner?.IsRecipientItself == true;
        party.RecipientId = profile?.RecipientId?.Length <= 64 ? profile.RecipientId : null;
        party.ProfileNames = GovernmentContractsImportService.JoinParentNames(
            new[] { profile?.Name }
                .Concat(itself ? owner.Names : [])
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        );
        party.ParentNames = itself
            ? null
            : GovernmentContractsImportService.JoinParentNames(owner?.Names);
    }

    /// <summary>
    /// Decides the parties with a reading against today's directory and copies a changed
    /// decision onto the pairs it sits on: the given parties, or every one. Every one is
    /// decided each cycle: a listing added, renamed or removed changes what a stored name
    /// resolves to without any report or profile changing.
    /// </summary>
    private async Task DecideParties(
        SubcontractIssuerDirectory directory,
        IReadOnlyCollection<string> only,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var parties =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractPartyRepository>();
        var pairs = scope.ServiceProvider.GetRequiredService<GovernmentSubcontractRepository>();

        var stored = parties.GetAll().AsNoTracking().Where(party => party.ProfileReadAt != null);
        if (only != null)
            stored = stored.Where(party => only.Contains(party.Uei));
        var read = await stored.ToListAsync(cancellationToken);
        var changed = read.Select(party => new
            {
                Party = party,
                Decision = SubcontractPartyResolver.Decide(party, directory),
            })
            .Where(decided =>
                decided.Party.EquityIssuerId != decided.Decision.IssuerId
                || decided.Party.Match != decided.Decision.Match
                || decided.Party.MatchingVersion != SubcontractPartyResolver.MatchingVersion
            )
            .Select(decided => new
            {
                decided.Party.Uei,
                Before = decided.Party.EquityIssuerId,
                decided.Decision,
            })
            .ToList();
        if (changed.Count == 0)
            return;

        foreach (var batch in changed.Chunk(SaveBatchSize))
        {
            var decisions = batch.ToDictionary(party => party.Uei, party => party.Decision);
            foreach (
                var party in await parties
                    .GetByUeis(decisions.Keys.ToList())
                    .ToListAsync(cancellationToken)
            )
            {
                party.EquityIssuerId = decisions[party.Uei].IssuerId;
                party.Match = decisions[party.Uei].Match;
                party.MatchingVersion = SubcontractPartyResolver.MatchingVersion;
            }

            var moved = batch
                .Where(party => party.Before != party.Decision.IssuerId)
                .Select(party => party.Uei)
                .ToList();
            if (moved.Count > 0)
                foreach (var pair in await pairs.GetByParties(moved).ToListAsync(cancellationToken))
                {
                    if (decisions.TryGetValue(pair.PrimeUei, out var prime))
                        pair.PrimeEquityIssuerId = prime.IssuerId;
                    if (decisions.TryGetValue(pair.SubcontractorUei, out var subcontractor))
                        pair.SubcontractorEquityIssuerId = subcontractor.IssuerId;
                }

            await parties.SaveChanges();
        }

        // Once a cycle, not once for each batch of a reading that takes hours.
        if (only == null)
            _logger.LogInformation(
                "Government subcontracts: {Changed} of {Read} parties changed the listed company they name",
                changed.Count(party => party.Before != party.Decision.IssuerId),
                read.Count
            );
    }
}
