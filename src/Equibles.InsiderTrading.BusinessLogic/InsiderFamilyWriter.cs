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
        var alone = new List<InsiderFilingFamily>
        {
            new(seed.IsAmendment ? null : seed.AccessionNumber, [seed], []),
        };
        if (seed.Form == InsiderOwnershipForm.Unknown)
            return alone;
        if (seed.IsAmendment && seed.OriginalFilingDate == null)
            return alone;
        if (
            !seed.IsAmendment
            && OwnersWithAmendments != null
            && !OwnersWithAmendments.Contains((seed.OwnerId, seed.IssuerId))
        )
            return alone;
        var amendments = await LoadAmendments(seed);
        if (!seed.IsAmendment && amendments.Count == 0)
            return alone;

        var read = new Dictionary<string, InsiderFamilyMember> { [seed.AccessionNumber] = seed };
        async Task<InsiderFamilyMember> Read(string accession)
        {
            if (!read.TryGetValue(accession, out var member))
                read[accession] = member = await LoadMember(accession, renumber);
            return member;
        }

        var (original, named) = await FamilyByDate(seed, amendments, arriving);
        var families = new Dictionary<string, HashSet<string>>
        {
            [original?.AccessionNumber ?? string.Empty] = named,
        };
        var redirects = new List<InsiderFamilyRedirect>();
        foreach (var (amendment, namedOriginal) in MisnamingCandidates())
        {
            if (
                await Read(amendment) is not { } amended
                || await Read(namedOriginal) is not { } wrong
                || await FindRightOriginal(amended, wrong, seed, Read) is not { } right
            )
                continue;
            redirects.Add(
                new InsiderFamilyRedirect(amendment, namedOriginal, right.AccessionNumber)
            );
            foreach (var member in new[] { wrong, right })
                if (!families.ContainsKey(member.AccessionNumber))
                    families[member.AccessionNumber] =
                    [
                        member.AccessionNumber,
                        .. await AmendmentsOf(Header.Of(member), amendments, seed),
                    ];
        }
        foreach (var redirect in redirects)
        {
            foreach (var family in families.Values)
                family.Remove(redirect.Amendment);
            families[redirect.Original].Add(redirect.Amendment);
        }

        var result = new List<InsiderFilingFamily>();
        foreach (var (accession, family) in families)
        {
            var members = new List<InsiderFamilyMember>();
            foreach (var filing in family)
                if (await Read(filing) is { } member)
                    members.Add(member);
            if (members.Count > 0)
                result.Add(
                    new InsiderFilingFamily(
                        accession.Length == 0 ? null : accession,
                        members,
                        redirects.Where(redirect => redirect.Original == accession).ToList()
                    )
                );
        }
        return result;

        // Every amendment of this family, and those another original holds that this one could be the
        // right original of.
        List<(string Amendment, string NamedOriginal)> MisnamingCandidates()
        {
            var candidates =
                original == null
                    ? []
                    : named
                        .Where(accession => accession != original.AccessionNumber)
                        .Select(accession => (accession, original.AccessionNumber))
                        .ToList();
            if (!seed.IsAmendment)
                candidates.AddRange(
                    amendments
                        .Where(header =>
                            header.Claim != null
                            && header.Claim != seed.AccessionNumber
                            && header.FilingDate >= seed.FilingDate
                            && header.OriginalFilingDate?.AddDays(-MisnamedOriginalDays)
                                <= seed.FilingDate
                        )
                        .Select(header => (header.AccessionNumber, header.Claim))
                );
            return candidates;
        }
    }

    // How long before the date an amendment names the original it really amends may have been filed.
    private const int MisnamedOriginalDays = 60;

    // The trades outrank the date: an amendment that restates none of the named original's trades
    // belongs to the one other original of the owner that accounts for every one of them, filed up to
    // sixty days before the named date. With none or several, the date decides.
    private async Task<InsiderFamilyMember> FindRightOriginal(
        InsiderFamilyMember amendment,
        InsiderFamilyMember named,
        InsiderFamilyMember seed,
        Func<string, Task<InsiderFamilyMember>> read
    )
    {
        if (
            amendment.OriginalFilingDate is not { } originalDate
            || InsiderFamilyReconciliation.CoverageOf(amendment.ToFiling(), named.ToFiling())
                != InsiderTradeCoverage.None
        )
            return null;
        var originals = await LoadOriginals(
            seed,
            originalDate.AddDays(-MisnamedOriginalDays),
            amendment.FilingDate
        );
        if (!seed.IsAmendment && originals.All(o => o.AccessionNumber != seed.AccessionNumber))
            originals.Add(Header.Of(seed));
        InsiderFamilyMember right = null;
        foreach (var header in originals.Where(o => o.AccessionNumber != named.AccessionNumber))
        {
            if (
                header.FilingDate > amendment.FilingDate
                || await read(header.AccessionNumber) is not { } candidate
                || InsiderFamilyReconciliation.CoverageOf(
                    amendment.ToFiling(),
                    candidate.ToFiling()
                ) != InsiderTradeCoverage.Every
            )
                continue;
            if (right != null)
                return null;
            right = candidate;
        }
        return right;
    }

    // The family the filings state by their dates and by the claims already made.
    private async Task<(Header Original, HashSet<string> Members)> FamilyByDate(
        InsiderFamilyMember seed,
        List<Header> amendments,
        bool arriving
    )
    {
        if (!seed.IsAmendment)
        {
            var own = Header.Of(seed);
            return (own, [own.AccessionNumber, .. await AmendmentsOf(own, amendments, seed)]);
        }

        var originalDate = seed.OriginalFilingDate.Value;
        amendments.RemoveAll(header => header.AccessionNumber == seed.AccessionNumber);
        var incoming = Header.Of(seed);
        amendments.Add(incoming);
        var group = amendments.Where(header => header.OriginalFilingDate == originalDate).ToList();
        var original =
            await ClaimedOriginal(incoming, group, seed.Form)
            ?? await ResolveOriginal(seed, originalDate, seed.FilingDate, extra: null);
        // One that claims another original was told apart by its trades.
        var siblings = group
            .Where(header =>
                header == incoming
                || header.Claim == null
                || header.Claim == original?.AccessionNumber
            )
            .Select(header => header.AccessionNumber)
            .ToHashSet();
        if (original == null)
            return (null, siblings);
        HashSet<string> members = [.. await AmendmentsOf(original, amendments, seed)];
        // The original never saw an arriving amendment, so it cannot have paired with another date.
        if (arriving)
            members.UnionWith(siblings);
        else if (!members.Contains(seed.AccessionNumber))
            return (null, siblings);
        if (original.IsStored)
            members.Add(original.AccessionNumber);
        return (original, members);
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
                .Where(header =>
                    header.OriginalFilingDate >= windowStart
                    && header.OriginalFilingDate <= original.FilingDate
                )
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
    // another form family or to have been filed after the amendment. Another amendment's claim speaks
    // for this one only where it follows the date both state.
    private async Task<Header> ClaimedOriginal(
        Header amendment,
        List<Header> group,
        InsiderOwnershipForm form
    )
    {
        var claims = group
            .Where(header => header.Claim != null)
            .OrderByDescending(header => header == amendment)
            .ThenBy(header => header.Claim, StringComparer.Ordinal)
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
            var stated = claim.OriginalFilingDate.Value;
            if (
                filed > claim.FilingDate
                || (
                    claim != amendment
                    && filed != null
                    && (
                        filed < stated
                        || filed
                            > stated.AddDays(InsiderAmendmentPairing.OriginalDateShiftToleranceDays)
                    )
                )
            )
                continue;
            return new Header(claim.Claim, filed ?? stated, null, null, true, filed != null);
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
        var candidates = await LoadOriginals(
            seed,
            originalDate,
            windowEnd < amendmentFiled ? windowEnd : amendmentFiled
        );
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
    /// Stages the rows the filings of <paramref name="families"/> end with: restored and incoming rows are added at
    /// their source position, replaced ones deleted, and a filing left without rows keeps one ingest
    /// marker, so it stays known. Amendments claim their original.
    /// </summary>
    public InsiderFamilyChange Apply(IReadOnlyCollection<InsiderFilingFamily> families)
    {
        var members = families
            .SelectMany(family => family.Members)
            .OrderBy(member => member.IsAmendment)
            .ThenBy(member => member.FilingDate)
            .ThenBy(member => member.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var change = new InsiderFamilyChange
        {
            Members = members,
            Redirects = families.SelectMany(family => family.Redirects).ToList(),
            Before = members
                .SelectMany(member => member.Stored)
                .Select(InsiderStoredRow.Of)
                .ToList(),
        };
        var stored = change.Before.ToDictionary(row => row.Id);
        foreach (var family in families)
            ApplyFamily(
                family.Original,
                members.Where(family.Members.Contains).ToList(),
                stored,
                change
            );
        return change;
    }

    private void ApplyFamily(
        string original,
        List<InsiderFamilyMember> ordered,
        Dictionary<Guid, InsiderStoredRow> stored,
        InsiderFamilyChange change
    )
    {
        var reconciliation = InsiderFamilyReconciliation.Reconcile(
            ordered.Select(member => member.ToFiling())
        );
        change.Reconciliations.Add(reconciliation);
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
