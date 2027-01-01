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
    /// The family of <paramref name="seed"/>: the accession of its original, null when that is not
    /// known, and every stored filing of the family but the seed.
    /// </summary>
    public async Task<(string Original, List<string> Others)> FindFamily(
        InsiderFamilyMember seed,
        bool arriving
    )
    {
        if (seed.Form == InsiderOwnershipForm.Unknown)
            return (null, []);
        if (seed.IsAmendment && seed.OriginalFilingDate == null)
            return (null, []);
        if (
            !seed.IsAmendment
            && OwnersWithAmendments != null
            && !OwnersWithAmendments.Contains((seed.OwnerId, seed.IssuerId))
        )
            return (seed.AccessionNumber, []);
        var amendments = await LoadAmendments(seed);
        if (!seed.IsAmendment)
        {
            var own = await AmendmentsOf(Header.Of(seed), amendments, seed);
            return (seed.AccessionNumber, own);
        }

        var originalDate = seed.OriginalFilingDate.Value;
        amendments.RemoveAll(header => header.AccessionNumber == seed.AccessionNumber);
        amendments.Add(Header.Of(seed));
        var group = amendments.Where(header => header.OriginalFilingDate == originalDate).ToList();
        var original =
            await ClaimedOriginal(group, seed.Form)
            ?? await ResolveOriginal(seed, originalDate, seed.FilingDate, extra: null);
        List<string> members = null;
        if (original != null)
        {
            members = await AmendmentsOf(original, amendments, seed);
            if (arriving)
                // The original never saw this amendment, so it cannot have paired with another date.
                members = members.Union(group.Select(header => header.AccessionNumber)).ToList();
            else if (!members.Contains(seed.AccessionNumber))
                (original, members) = (null, null);
        }
        members ??= group.Select(header => header.AccessionNumber).ToList();
        members.Remove(seed.AccessionNumber);
        if (original is { IsStored: true })
            members.Add(original.AccessionNumber);
        return (original?.AccessionNumber, members);
    }

    // The amendments that name an original: those that claimed it, with the unclaimed ones that state
    // the same original date; or, when none claimed it, the one date group that fits it best. An
    // amendment of a neighbouring filing can fall in the same window and keeps waiting for its own.
    private async Task<List<string>> AmendmentsOf(
        Header original,
        List<Header> amendments,
        InsiderFamilyMember seed
    )
    {
        // No filing amends one filed after it.
        var later = amendments.Where(header => header.FilingDate >= original.FilingDate).ToList();
        var claiming = later.Where(header => header.Claim == original.AccessionNumber).ToList();
        var windowStart = original.FilingDate.AddDays(
            -InsiderAmendmentPairing.OriginalDateShiftToleranceDays
        );
        var unclaimed = later
            .Where(header =>
                header.Claim == null
                && header.OriginalFilingDate >= windowStart
                && header.OriginalFilingDate <= original.FilingDate
            )
            .ToList();
        HashSet<DateOnly> dates;
        if (claiming.Count > 0)
        {
            dates = claiming
                .Where(header => header.OriginalFilingDate != null)
                .Select(header => header.OriginalFilingDate.Value)
                .ToHashSet();
        }
        else
        {
            // An amendment that reports no row pairs only where no other one does.
            var pool = unclaimed.Any(header => header.HasRows)
                ? unclaimed.Where(header => header.HasRows).ToList()
                : unclaimed;
            if (pool.Count == 0)
                return [];
            var date = pool.Any(header => header.OriginalFilingDate == original.FilingDate)
                ? original.FilingDate
                : pool.Max(header => header.OriginalFilingDate.Value);
            var resolved = await ResolveOriginal(
                seed,
                date,
                pool.Where(header => header.OriginalFilingDate == date).Max(h => h.FilingDate),
                original
            );
            if (resolved?.AccessionNumber != original.AccessionNumber)
                return [];
            dates = [date];
        }
        return claiming
            .Concat(unclaimed.Where(header => dates.Contains(header.OriginalFilingDate.Value)))
            .Select(header => header.AccessionNumber)
            .Distinct()
            .ToList();
    }

    // A claim made when the pair was stored is settled, unless the original turned out to be of
    // another form family or to have been filed after the amendment.
    private async Task<Header> ClaimedOriginal(List<Header> group, InsiderOwnershipForm form)
    {
        var claims = group
            .Where(header => header.Claim != null)
            .OrderBy(header => header.Claim, StringComparer.Ordinal)
            .ToList();
        foreach (var claim in claims)
        {
            var family = await _filingRepository
                .GetByAccessionNumber(claim.Claim)
                .Select(filing => (InsiderOwnershipForm?)filing.FilingForm)
                .FirstOrDefaultAsync();
            if (family != form)
                continue;
            var filed = await _transactionRepository
                .GetByAccessionNumber(claim.Claim)
                .IgnoreQueryFilters()
                .Select(row => (DateOnly?)row.FilingDate)
                .FirstOrDefaultAsync();
            if (filed > claim.FilingDate)
                continue;
            return new Header(
                claim.Claim,
                filed ?? claim.OriginalFilingDate.Value,
                null,
                null,
                true,
                IsStored: filed != null
            );
        }
        return null;
    }

    // The one original filed on the date an amendment states, or within the days EDGAR may index it
    // late. Several candidates resolve to none: a visible duplicate beats deleting a sibling's rows.
    private async Task<Header> ResolveOriginal(
        InsiderFamilyMember seed,
        DateOnly originalDate,
        DateOnly amendmentFiled,
        Header extra
    )
    {
        var windowEnd = originalDate.AddDays(
            InsiderAmendmentPairing.OriginalDateShiftToleranceDays
        );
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
                && t.FilingDate >= originalDate
                && t.FilingDate <= windowEnd
                && t.FilingDate <= amendmentFiled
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
        var candidates = rows.Where(row => !resubmissions.Contains(row.AccessionNumber))
            .GroupBy(row => row.AccessionNumber)
            .Select(filing => new Header(
                filing.Key,
                filing.Min(row => row.FilingDate),
                null,
                null,
                filing.Any(row => row.TransactionCode != TransactionCode.IngestMarker)
            ))
            .ToList();
        if (extra != null && candidates.All(c => c.AccessionNumber != extra.AccessionNumber))
            candidates.Add(extra);

        // A filing stored without rows is the original only where no filing with rows is.
        foreach (var withRows in new[] { true, false })
        {
            var pool = candidates.Where(candidate => candidate.HasRows == withRows).ToList();
            var exact = pool.Where(candidate => candidate.FilingDate == originalDate).ToList();
            if (exact.Count > 0)
                pool = exact;
            if (pool.Count == 1)
                return pool[0];
            if (pool.Count > 1)
            {
                _logger.LogWarning(
                    "Amendment of an original dated {OriginalDate:yyyy-MM-dd} matches {Count} candidate originals ({Accessions}); pairing none to avoid deleting a sibling filing",
                    originalDate,
                    pool.Count,
                    string.Join(", ", pool.Select(candidate => candidate.AccessionNumber))
                );
                return null;
            }
        }
        return null;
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
                        .FirstOrDefault(claim => claim != null),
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
    /// Stages the rows <paramref name="members"/> end with: restored and incoming rows are added at
    /// their source position, replaced ones deleted, and a filing left without rows keeps one ingest
    /// marker, so it stays known. Amendments claim <paramref name="original"/>.
    /// </summary>
    public InsiderFamilyChange Apply(
        string original,
        IReadOnlyCollection<InsiderFamilyMember> members
    )
    {
        var ordered = members
            .OrderBy(member => member.IsAmendment)
            .ThenBy(member => member.FilingDate)
            .ThenBy(member => member.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var reconciliation = InsiderFamilyReconciliation.Reconcile(
            ordered.Select(member => member.ToFiling())
        );
        var change = new InsiderFamilyChange
        {
            Members = ordered,
            Reconciliation = reconciliation,
            Before = ordered
                .SelectMany(member => member.Stored)
                .Select(InsiderStoredRow.Of)
                .ToList(),
        };
        var stored = change.Before.ToDictionary(row => row.Id);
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
                if (member.IsAmendment && original != null)
                    row.SupersededAccessionNumber = original;
                rows.Add(row);
            }

            var gone = member.Stored.Except(rows).ToList();
            change.Removed.AddRange(
                gone.Where(row =>
                        row.TransactionCode != TransactionCode.IngestMarker
                        && !InsiderFamilyMember.IsLegacyEmptyParseMarker(row)
                    )
                    .Select(row => stored[row.Id])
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
        return change;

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
        var family = change.Members[0];
        var counterparts = await _transactionRepository.GetRepeatCounterparts(
            family.OwnerId,
            family.IssuerId,
            trades.Select(row => row.TransactionDate).Distinct().ToList(),
            family.AccessionNumber
        );
        var accessions = change.Members.Select(member => member.AccessionNumber).ToHashSet();
        var marked = InsiderRepeatedReports.Mark(
            trades.Concat(counterparts.Where(row => !accessions.Contains(row.AccessionNumber)))
        );
        change.MarkedElsewhere.AddRange(
            marked.Where(row => !accessions.Contains(row.AccessionNumber))
        );
        return marked;
    }

    // What pairing needs to know of a filing.
    private sealed record Header(
        string AccessionNumber,
        DateOnly FilingDate,
        DateOnly? OriginalFilingDate,
        string Claim,
        bool HasRows,
        bool IsStored = true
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
