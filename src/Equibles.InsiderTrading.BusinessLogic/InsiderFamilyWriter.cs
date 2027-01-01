using System.Text;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.BusinessLogic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Finds an original ownership report with its amendments, reconciles them
/// (<see cref="InsiderFamilyReconciliation"/>) and stages the difference to the stored rows on the
/// shared context. Ingest and the re-read both work through it, so a family ends the same whatever
/// order its filings arrived in. The caller prices the added rows and saves.
/// </summary>
internal sealed class InsiderFamilyWriter
{
    private readonly InsiderTransactionRepository _transactionRepository;
    private readonly InsiderFilingRepository _filingRepository;
    private readonly IFileManager _fileManager;
    private readonly ILogger _logger;

    public InsiderFamilyWriter(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager,
        ILogger logger
    )
    {
        _transactionRepository = transactionRepository;
        _filingRepository = filingRepository;
        _fileManager = fileManager;
        _logger = logger;
    }

    /// <summary>
    /// The owners and issuers that have any amendment, when a pass over every filing read them once:
    /// all others are families of one. Null asks the database for each.
    /// </summary>
    public IReadOnlySet<(Guid OwnerId, Guid IssuerId)> OwnersWithAmendments { get; init; }

    /// <summary>
    /// The family of <paramref name="seed"/>, every filing of it read: an original with its amendments,
    /// or the amendments of one that is not known. Where an amendment's trades show that it names the
    /// wrong original, both originals' families come back, as both change.
    /// </summary>
    /// <param name="arriving">The seed is being ingested, so the database does not hold it yet.</param>
    /// <param name="renumber">See <see cref="InsiderFamilyMember.FromStored"/>.</param>
    public async Task<List<InsiderFilingFamily>> FindFamilies(
        InsiderFamilyMember seed,
        bool arriving,
        bool renumber
    )
    {
        // Nothing was judged, so a claim already stored stays.
        var alone = new List<InsiderFilingFamily>
        {
            new(seed.IsAmendment ? null : seed.AccessionNumber, [seed], [], IsJudged: false),
        };
        if (seed.Form == InsiderOwnershipForm.Unknown)
            return alone;
        if (
            seed.IsAmendment
            && seed.OriginalFilingDate == null
            && seed.Stored.All(row => row.SupersededAccessionNumber == null)
        )
            return alone;
        if (
            !seed.IsAmendment
            && OwnersWithAmendments != null
            && !OwnersWithAmendments.Contains((seed.OwnerId, seed.IssuerId))
        )
            return alone;
        var amendments = await LoadAmendments(seed);
        if (seed.IsAmendment)
        {
            var known = amendments.Find(header => header.AccessionNumber == seed.AccessionNumber);
            amendments.Remove(known);
            amendments.Add(Header.Of(seed) with { Claim = known?.Claim });
        }
        else if (amendments.Count == 0)
        {
            return alone;
        }
        return await new FamilySearch(this, seed, arriving, renumber, amendments).Run();
    }

    // How long before the date an amendment names the original it really amends may have been filed.
    private const int MisnamedOriginalDays = 60;

    /// <summary>
    /// Pairs one owner's amendments with their originals, each from the date it states on every
    /// reading, never from where an earlier reading put it: a pairing that was the only one possible
    /// can stop being so when another filing arrives. Together come back the filings that share an
    /// original now or did when they were stored, as all of those change, whichever one was asked for.
    /// </summary>
    private sealed class FamilySearch(
        InsiderFamilyWriter writer,
        InsiderFamilyMember seed,
        bool arriving,
        bool renumber,
        List<Header> amendments
    )
    {
        private readonly Dictionary<string, InsiderFamilyMember> _read = new()
        {
            [seed.AccessionNumber] = seed,
        };
        private readonly Dictionary<string, List<Header>> _originals = [];
        private readonly Dictionary<string, Assignment> _assigned = [];
        private readonly Dictionary<string, List<string>> _families = [];
        private readonly Queue<Header> _amendmentsToVisit = new();
        private readonly Queue<string> _originalsToVisit = new();
        private readonly HashSet<string> _visited = [];

        // The original an amendment belongs to, null while none can be told, and the one whose date it
        // names when that is another.
        private sealed record Assignment(string Original, string NamedOriginal = null);

        public async Task<List<InsiderFilingFamily>> Run()
        {
            if (seed.IsAmendment)
                Visit(amendments.Single(header => header.AccessionNumber == seed.AccessionNumber));
            else
                Visit(seed.AccessionNumber);
            while (_amendmentsToVisit.Count + _originalsToVisit.Count > 0)
            {
                while (_originalsToVisit.TryDequeue(out var original))
                    await FollowOriginal(original);
                while (_amendmentsToVisit.TryDequeue(out var amendment))
                    await FollowAmendment(amendment);
            }

            var families = new List<InsiderFilingFamily>();
            foreach (var (family, accessions) in _families)
            {
                var members = new List<InsiderFamilyMember>();
                foreach (var accession in accessions)
                    if (await Read(accession) is { } member)
                        members.Add(member);
                if (members.Count > 0)
                    families.Add(
                        new InsiderFilingFamily(
                            family.StartsWith(UnknownOriginal) ? null : family,
                            members,
                            accessions
                                .Where(accession =>
                                    _assigned.GetValueOrDefault(accession)?.NamedOriginal != null
                                )
                                .Select(accession => new InsiderFamilyRedirect(
                                    accession,
                                    _assigned[accession].NamedOriginal,
                                    family
                                ))
                                .ToList()
                        )
                    );
            }
            return families;
        }

        private const char UnknownOriginal = '?';

        private void Visit(Header amendment)
        {
            if (_visited.Add(amendment.AccessionNumber))
                _amendmentsToVisit.Enqueue(amendment);
        }

        private void Visit(string original)
        {
            if (_visited.Add(original))
                _originalsToVisit.Enqueue(original);
        }

        private List<string> Family(string key)
        {
            if (!_families.TryGetValue(key, out var accessions))
                _families[key] = accessions = [];
            return accessions;
        }

        private async Task FollowOriginal(string accession)
        {
            Family(accession).Add(accession);
            // One stored without rows gives no filing date, so every amendment may be its own.
            var filed = (await Read(accession))?.FilingDate;
            foreach (var amendment in amendments)
            {
                if (amendment.Claim == accession)
                {
                    Visit(amendment);
                    continue;
                }
                if (filed != null && !CanAmend(amendment, filed.Value))
                    continue;
                var original = (await Assign(amendment)).Original;
                // An original that arrives can change the pairing of an amendment it never joins: end the
                // only one possible, or be the filing of the date named, whose trades point elsewhere.
                if (
                    original == accession
                    || (
                        arriving && accession == seed.AccessionNumber && original != amendment.Claim
                    )
                )
                    Visit(amendment);
            }
        }

        private async Task FollowAmendment(Header amendment)
        {
            var original = (await Assign(amendment)).Original;
            if (amendment.Claim != null && amendment.Claim != original)
                Visit(amendment.Claim);
            if (original != null)
            {
                Family(original).Add(amendment.AccessionNumber);
                Visit(original);
                return;
            }
            // The amendments of one unknown original are reconciled among themselves.
            Family(
                    FormattableString.Invariant(
                        $"{UnknownOriginal}{amendment.OriginalFilingDate:yyyy-MM-dd}"
                    )
                )
                .Add(amendment.AccessionNumber);
            foreach (
                var other in amendments.Where(header =>
                    header.OriginalFilingDate == amendment.OriginalFilingDate
                )
            )
                if ((await Assign(other)).Original == null)
                    Visit(other);
        }

        // No filing amends one filed after it, nor one filed long before the date it names.
        private static bool CanAmend(Header amendment, DateOnly originalFiled) =>
            amendment.OriginalFilingDate is { } date
            && originalFiled <= amendment.FilingDate
            && originalFiled >= date.AddDays(-MisnamedOriginalDays);

        private async Task<InsiderFamilyMember> Read(string accession)
        {
            if (!_read.TryGetValue(accession, out var member))
                _read[accession] = member = await writer.LoadMember(accession, renumber);
            return member;
        }

        private async Task<Assignment> Assign(Header amendment)
        {
            if (!_assigned.TryGetValue(amendment.AccessionNumber, out var assignment))
                _assigned[amendment.AccessionNumber] = assignment = await Judge(amendment);
            return assignment;
        }

        private async Task<Assignment> Judge(Header amendment)
        {
            if (amendment.OriginalFilingDate is not { } date)
                return new Assignment(amendment.Claim);
            var named = await OriginalByDate(amendment);
            if (named == null || await IsTakenByALaterDate(amendment, named, date))
                return new Assignment(null);
            return await OriginalByTrades(amendment, named) is { } right
                ? new Assignment(right, named.AccessionNumber)
                : new Assignment(named.AccessionNumber);
        }

        // The trades outrank the date: an amendment that restates none of the named original's trades
        // belongs to the one other original of the owner that accounts for every one of them. With
        // none or several, the date decides.
        private async Task<string> OriginalByTrades(Header amendment, Header named)
        {
            if (
                await Read(amendment.AccessionNumber) is not { } amended
                || await Read(named.AccessionNumber) is not { } wrong
            )
                return null;
            var filing = amended.ToFiling();
            if (
                InsiderFamilyReconciliation.CoverageOf(filing, wrong.ToFiling())
                != InsiderTradeCoverage.None
            )
                return null;
            string right = null;
            foreach (
                var header in (await OriginalsFor(amendment)).Where(header =>
                    header.AccessionNumber != named.AccessionNumber
                )
            )
            {
                if (
                    await Read(header.AccessionNumber) is not { } candidate
                    || InsiderFamilyReconciliation.CoverageOf(filing, candidate.ToFiling())
                        != InsiderTradeCoverage.Every
                )
                    continue;
                if (right != null)
                    return null;
                right = header.AccessionNumber;
            }
            return right;
        }

        // An original indexed some days after the date its amendment states pairs with one such date:
        // an amendment of a neighbouring filing can fall in the same window and keeps waiting for its
        // own. One already stored as its amendment stays.
        private async Task<bool> IsTakenByALaterDate(Header amendment, Header named, DateOnly date)
        {
            if (named.FilingDate == date || amendment.Claim == named.AccessionNumber)
                return false;
            foreach (
                var rival in amendments.Where(rival =>
                    rival.OriginalFilingDate > date
                    && rival.OriginalFilingDate <= named.FilingDate
                    && rival.FilingDate >= named.FilingDate
                    // An amendment that reports no row takes an original from none that does.
                    && (rival.HasRows || !amendment.HasRows)
                )
            )
                if ((await OriginalByDate(rival))?.AccessionNumber == named.AccessionNumber)
                    return true;
            return false;
        }

        // The one original filed on the stated date, or within the days EDGAR may index it late. Where
        // several fit, the one it was stored as amending stays; else none does: a visible duplicate
        // beats deleting a sibling's rows.
        private async Task<Header> OriginalByDate(Header amendment)
        {
            var date = amendment.OriginalFilingDate.Value;
            var windowEnd = date.AddDays(InsiderAmendmentPairing.OriginalDateShiftToleranceDays);
            var inWindow = new List<Header>();
            foreach (var header in await OriginalsFor(amendment))
                if (header.FilingDate >= date && header.FilingDate <= windowEnd)
                    inWindow.Add(
                        header with
                        {
                            HasRows = header.HasRows || await ReportsRows(header),
                        }
                    );

            // The amendments of one original state one date, so the claim of one speaks for all.
            var claims = amendments
                .Where(header => header.Claim != null && header.OriginalFilingDate == date)
                .OrderByDescending(header => header.AccessionNumber == amendment.AccessionNumber)
                .ThenBy(header => header.Claim, StringComparer.Ordinal)
                .Select(header => header.Claim)
                .ToList();
            // A filing that reports no row is the original only where none that does fits.
            foreach (var withRows in new[] { true, false })
            {
                var pool = inWindow.Where(header => header.HasRows == withRows).ToList();
                var exact = pool.Where(header => header.FilingDate == date).ToList();
                if (exact.Count > 0)
                    pool = exact;
                if (pool.Count == 1)
                    return pool[0];
                if (pool.Count == 0)
                    continue;
                var claimed = claims
                    .Select(claim => pool.Find(header => header.AccessionNumber == claim))
                    .FirstOrDefault(header => header != null);
                if (claimed == null)
                    writer._logger.LogWarning(
                        "Amendment {AccessionNumber} of an original dated {OriginalDate:yyyy-MM-dd} matches {Count} candidate originals ({Accessions}); pairing none to avoid deleting a sibling filing",
                        amendment.AccessionNumber,
                        date,
                        pool.Count,
                        string.Join(", ", pool.Select(header => header.AccessionNumber))
                    );
                return claimed;
            }

            // No stored original has that date. One stored without rows keeps the amendments that
            // claimed it, since nothing else tells its date; any other claim is this one's own.
            foreach (var claim in claims)
            {
                var member = await Read(claim);
                if (member == null)
                    return new Header(claim, date, null, null, false);
                if (claim == amendment.Claim && member.FilingDate <= amendment.FilingDate)
                    return Header.Of(member);
            }
            return null;
        }

        // An original whose every row was replaced is stored as a marker, yet its document reports rows.
        private async Task<bool> ReportsRows(Header header) =>
            (await Read(header.AccessionNumber))?.Source.Count > 0;

        private async Task<List<Header>> OriginalsFor(Header amendment)
        {
            if (_originals.TryGetValue(amendment.AccessionNumber, out var originals))
                return originals;
            originals = await writer.LoadOriginals(
                seed,
                amendment.OriginalFilingDate.Value.AddDays(-MisnamedOriginalDays),
                amendment.FilingDate
            );
            if (
                !seed.IsAmendment
                && CanAmend(amendment, seed.FilingDate)
                && originals.All(header => header.AccessionNumber != seed.AccessionNumber)
            )
                originals.Add(Header.Of(seed));
            return _originals[amendment.AccessionNumber] = originals;
        }
    }

    private async Task<List<Header>> LoadOriginals(
        InsiderFamilyMember seed,
        DateOnly from,
        DateOnly to
    )
    {
        var (ownerId, issuerId, form) = (seed.OwnerId, seed.IssuerId, seed.Form);
        var rows = await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == ownerId
                && t.EquityIssuerId == issuerId
                && t.FilingForm == form
                && !t.IsAmendment
                && t.AccessionNumber != null
                && t.FilingDate >= from
                && t.FilingDate <= to
            )
            .Select(t => new
            {
                t.AccessionNumber,
                t.FilingDate,
                t.TransactionCode,
                t.RepeatOfAccessionNumber,
            })
            .Distinct()
            .ToListAsync();

        // A Form the owner submitted twice is one original. Every trade of the second submission
        // names the first as its anchor, so the amendment supersedes the anchor, the copy readers
        // count; the marked copy stays hidden.
        var accessions = rows.Select(row => row.AccessionNumber).ToHashSet();
        var resubmissions = rows.Where(row =>
                row.TransactionCode != TransactionCode.Holding
                && row.TransactionCode != TransactionCode.IngestMarker
            )
            .GroupBy(row => row.AccessionNumber)
            .Where(trades =>
                trades.All(row =>
                    row.RepeatOfAccessionNumber != null
                    && row.RepeatOfAccessionNumber != trades.Key
                    && accessions.Contains(row.RepeatOfAccessionNumber)
                )
            )
            .Select(trades => trades.Key)
            .ToHashSet();
        return rows.Where(row => !resubmissions.Contains(row.AccessionNumber))
            .GroupBy(row => row.AccessionNumber)
            .Select(filing => new Header(
                filing.Key,
                filing.Min(row => row.FilingDate),
                null,
                null,
                filing.Any(row => row.TransactionCode != TransactionCode.IngestMarker)
            ))
            .ToList();
    }

    private async Task<List<Header>> LoadAmendments(InsiderFamilyMember seed)
    {
        var (ownerId, issuerId, form) = (seed.OwnerId, seed.IssuerId, seed.Form);
        var rows = await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == ownerId
                && t.EquityIssuerId == issuerId
                && t.FilingForm == form
                && t.IsAmendment
                && t.AccessionNumber != null
            )
            .Select(t => new
            {
                t.AccessionNumber,
                t.FilingDate,
                t.OriginalFilingDate,
                t.SupersededAccessionNumber,
                IsMarker = t.TransactionCode == TransactionCode.IngestMarker,
                IsStale = t.ParserVersion < InsiderTransaction.CurrentParserVersion,
            })
            .Distinct()
            .ToListAsync();
        // Before form families were stored a claim could cross them; a proven one counts as none.
        var claimed = rows.Select(row => row.SupersededAccessionNumber)
            .Where(claim => claim != null)
            .Distinct()
            .ToList();
        var ofAnotherForm =
            claimed.Count == 0
                ? []
                : await _filingRepository
                    .GetAll()
                    .Where(filing =>
                        claimed.Contains(filing.AccessionNumber)
                        && filing.FilingForm != InsiderOwnershipForm.Unknown
                        && filing.FilingForm != form
                    )
                    .Select(filing => filing.AccessionNumber)
                    .ToHashSetAsync();
        var headers = new List<Header>();
        foreach (var filing in rows.GroupBy(row => row.AccessionNumber))
        {
            var first = filing.First();
            var originalDate = filing
                .Select(row => row.OriginalFilingDate)
                .FirstOrDefault(date => date != null);
            // Before version 17 a date written with a time zone was stored as none.
            if (originalDate == null && filing.Any(row => row.IsStale))
            {
                var root = await ReadDocument(filing.Key);
                if (root != null)
                    originalDate = InsiderFilingParser.ParseDateOfOriginalSubmission(root);
            }
            headers.Add(
                new Header(
                    filing.Key,
                    first.FilingDate,
                    originalDate,
                    filing
                        .Select(row => row.SupersededAccessionNumber)
                        .FirstOrDefault(claim => claim != null && !ofAnotherForm.Contains(claim)),
                    filing.Any(row => !row.IsMarker)
                )
            );
        }
        return headers;
    }

    public async Task<InsiderFamilyMember> LoadMember(string accession, bool renumber)
    {
        var stored = await _transactionRepository
            .GetByAccessionNumber(accession)
            .IgnoreQueryFilters()
            .OrderBy(row => row.TransactionOrder)
            .ToListAsync();
        return stored.Count == 0
            ? null
            : InsiderFamilyMember.FromStored(
                stored,
                await ReadDocument(accession),
                renumber,
                _logger
            );
    }

    /// <summary>The stored ownership document, or null when none is stored or it is unreadable.</summary>
    public async Task<XElement> ReadDocument(string accession)
    {
        var filing = await _filingRepository
            .GetByAccessionNumber(accession)
            .Include(f => f.Content)
                .ThenInclude(content => content.FileContent)
            .FirstOrDefaultAsync();
        if (
            filing
            is not { CaptureStatus: InsiderFilingCaptureStatus.Captured, ContentId: not null }
        )
            return null;
        try
        {
            var raw = GzipCompressor.Decompress(await _fileManager.GetContent(filing.Content));
            return InsiderFilingParser.TryGetOwnershipRoot(Encoding.UTF8.GetString(raw));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not read the stored ownership XML of {AccessionNumber}",
                accession
            );
            return null;
        }
    }

    /// <summary>
    /// Stages the rows the filings of <paramref name="families"/> end with: restored and incoming rows are added at
    /// their source position, replaced ones deleted, and a filing left without rows keeps one ingest
    /// marker, so it stays known. Amendments claim their original.
    /// </summary>
    /// <param name="families">What <see cref="FindFamilies"/> returned.</param>
    /// <param name="foreign">
    /// Filings whose rows go, because the issuer they report on is not in the directory.
    /// </param>
    public InsiderFamilyChange Apply(
        IReadOnlyCollection<InsiderFilingFamily> families,
        IReadOnlyCollection<InsiderFamilyMember> foreign = null
    )
    {
        foreign ??= [];
        var members = families
            .SelectMany(family => family.Members)
            .Concat(foreign)
            .OrderBy(member => member.IsAmendment)
            .ThenBy(member => member.FilingDate)
            .ThenBy(member => member.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var change = new InsiderFamilyChange
        {
            Members = members,
            Redirects = families.SelectMany(family => family.Redirects).ToList(),
            Before = members.SelectMany(member => member.Before).ToList(),
        };
        var stored = change.Before.ToDictionary(row => row.Id);
        foreach (var family in families)
            ApplyFamily(family, members.Where(family.Members.Contains).ToList(), stored, change);
        foreach (var member in foreign)
        {
            change.Removed.AddRange(member.Before.Where(row => row.IsReported));
            _transactionRepository.Delete(member.Stored);
            change.After[member] = [];
        }
        return change;
    }

    private void ApplyFamily(
        InsiderFilingFamily family,
        List<InsiderFamilyMember> ordered,
        Dictionary<Guid, InsiderStoredRow> stored,
        InsiderFamilyChange change
    )
    {
        var reconciliation = InsiderFamilyReconciliation.Reconcile(
            ordered.Select(member => member.ToFiling())
        );
        change.Reconciliations.Add(reconciliation);
        var original = family.Original;
        var kept = reconciliation.Kept.ToHashSet();
        var accessions = ordered.Select(member => member.AccessionNumber).ToHashSet();
        foreach (var member in ordered)
        {
            var rows = new List<InsiderTransaction>(member.Retained);
            foreach (var source in member.Source.Where(kept.Contains))
            {
                var row = member.FromDocument
                    ? member.StoredBySource.GetValueOrDefault(source)
                    : source;
                if (row == null)
                {
                    row = source;
                    _transactionRepository.Add(row);
                    change.Added.Add(row);
                }
                else if (member.FromDocument && row.TransactionOrder != source.TransactionOrder)
                {
                    row.TransactionOrder = source.TransactionOrder;
                    change.Renumbered.Add(row);
                }
                MarkUnresolved(row, reconciliation.Unresolved.Contains(source));
                if (member.IsAmendment && family.IsJudged)
                    row.SupersededAccessionNumber = original;
                rows.Add(row);
            }

            var gone = member.Stored.Except(rows).ToList();
            change.Removed.AddRange(
                gone.Select(row => stored[row.Id]).Where(row => row.IsReported)
            );
            if (
                rows.Count == 0
                && !member.FromDocument
                && member.Stored.All(row => row.TransactionCode == TransactionCode.IngestMarker)
            )
            {
                // Nothing was read, so the marker stays as it is for the re-read.
                rows.AddRange(gone);
                gone.Clear();
            }
            else if (rows.Count == 0)
            {
                var marker =
                    gone.Where(row => row.TransactionCode == TransactionCode.IngestMarker)
                        .Concat(gone.OrderBy(row => row.TransactionOrder))
                        .FirstOrDefault()
                    ?? AddMarker(member);
                ConvertToIngestMarker(marker, member);
                gone.Remove(marker);
                rows.Add(marker);
            }
            _transactionRepository.Delete(gone);
            change.After[member] = rows;
        }

        // An unresolved row names another filing of its own family as the one it may repeat. Trade
        // lists leave every repeat out; position reads leave out this kind, which no repeat between
        // separate filings can look like.
        void MarkUnresolved(InsiderTransaction row, bool unresolved)
        {
            if (unresolved)
                row.RepeatOfAccessionNumber = original ?? ordered[0].AccessionNumber;
            else if (
                row.RepeatOfAccessionNumber != null
                && accessions.Contains(row.RepeatOfAccessionNumber)
            )
                row.RepeatOfAccessionNumber = null;
        }
    }

    private InsiderTransaction AddMarker(InsiderFamilyMember member)
    {
        var marker = new InsiderTransaction
        {
            InsiderOwnerId = member.OwnerId,
            EquityIssuerId = member.IssuerId,
            AccessionNumber = member.AccessionNumber,
            FilingDate = member.FilingDate,
            TransactionDate = member.ReportDate,
        };
        _transactionRepository.Add(marker);
        return marker;
    }

    private static void ConvertToIngestMarker(InsiderTransaction row, InsiderFamilyMember member)
    {
        row.TransactionOrder = 0;
        row.TransactionCode = TransactionCode.IngestMarker;
        row.FilingForm = member.Form;
        row.Shares = 0;
        row.PricePerShare = 0;
        row.ReportedPricePerShare = 0;
        row.PriceWasRepaired = false;
        row.AcquiredDisposed = default;
        row.SharesOwnedAfter = 0;
        row.FiledShares = null;
        row.FiledSharesAfter = null;
        row.OwnershipNature = default;
        row.NatureOfOwnership = null;
        row.OwnershipNatureFootnoteIds = [];
        row.BalanceFootnoteIds = [];
        row.SecurityTitle = null;
        row.SecurityKind = InsiderSecurityKind.Unknown;
        row.IsAmendment = member.IsAmendment;
        row.OriginalFilingDate = member.OriginalFilingDate;
        row.SupersededAccessionNumber = null;
        row.RepeatOfAccessionNumber = null;
        row.Notes = [];
        row.IsRule10b5One = null;
        row.IsPriceValid = true;
        // Rows that could not be read against their document leave the filing due for the re-read.
        row.ParserVersion = member.FromDocument
            ? InsiderTransaction.CurrentParserVersion
            : member.Stored.Min(stored => stored.ParserVersion);
    }

    /// <summary>
    /// Marks the trades of a changed family that repeat, or are repeated by, the owner's other
    /// filings at the issuer. Returns the rows newly marked.
    /// </summary>
    public async Task<List<InsiderTransaction>> MarkRepeats(InsiderFamilyChange change)
    {
        var trades = change
            .After.Values.SelectMany(rows => rows)
            .Where(InsiderRepeatedReports.IsTrade)
            .ToList();
        var counterparts = await LoadCounterparts(change, asStored: false);
        var marked = InsiderRepeatedReports.Mark(trades.Concat(counterparts));
        var accessions = change.Members.Select(member => member.AccessionNumber).ToHashSet();
        change.MarkedElsewhere.AddRange(
            marked.Where(row => !accessions.Contains(row.AccessionNumber))
        );
        change.Counterparts.AddRange(SameTrades(change, counterparts));
        return marked;
    }

    /// <summary>
    /// The owner's other filings that report a trade of one of the changed family's days.
    /// </summary>
    /// <param name="asStored">Reads past the staged changes, what the database holds now.</param>
    public async Task<List<InsiderTransaction>> LoadCounterparts(
        InsiderFamilyChange change,
        bool asStored
    )
    {
        var family = change.Members[0];
        var accessions = change.Members.Select(member => member.AccessionNumber).ToHashSet();
        var rows = await _transactionRepository.GetRepeatCounterparts(
            family.OwnerId,
            family.IssuerId,
            change
                .After.Values.SelectMany(rows => rows)
                .Where(InsiderRepeatedReports.IsTrade)
                .Select(row => row.TransactionDate)
                .Distinct()
                .ToList(),
            family.AccessionNumber,
            asStored
        );
        return rows.Where(row => !accessions.Contains(row.AccessionNumber)).ToList();
    }

    /// <summary>The counterpart rows that report the same trade as a row of the family.</summary>
    public static IEnumerable<InsiderTransaction> SameTrades(
        InsiderFamilyChange change,
        IEnumerable<InsiderTransaction> counterparts
    )
    {
        var trades = change
            .After.Values.SelectMany(rows => rows)
            .Where(InsiderRepeatedReports.IsTrade)
            .Select(InsiderRepeatedReports.TradeKey)
            .ToHashSet();
        return counterparts.Where(row => trades.Contains(InsiderRepeatedReports.TradeKey(row)));
    }

    // What pairing needs to know of a filing.
    private sealed record Header(
        string AccessionNumber,
        DateOnly FilingDate,
        DateOnly? OriginalFilingDate,
        string Claim,
        bool HasRows
    )
    {
        public static Header Of(InsiderFamilyMember member) =>
            new(
                member.AccessionNumber,
                member.FilingDate,
                member.OriginalFilingDate,
                member
                    .Stored.Select(row => row.SupersededAccessionNumber)
                    .FirstOrDefault(claim => claim != null),
                member.Source.Count > 0
            );
    }
}
