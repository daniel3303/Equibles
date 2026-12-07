using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Repositories;

public class InsiderTransactionRepository : BaseRepository<InsiderTransaction>
{
    public InsiderTransactionRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<InsiderTransaction> GetByIssuerId(Guid stock)
    {
        return GetAll().Where(t => t.EquityIssuerId == stock);
    }

    // Same stock filter as GetByStock, with the InsiderOwner navigation eagerly loaded for
    // callers that read insider fields (name/role) while ordering or rendering rows.
    public IQueryable<InsiderTransaction> GetByIssuerIdWithOwner(Guid stock)
    {
        return GetByIssuerId(stock).Include(t => t.InsiderOwner);
    }

    public IQueryable<InsiderTransaction> GetByIssuerId(Guid stock, DateOnly from, DateOnly to)
    {
        return GetAll()
            .Where(t =>
                t.EquityIssuerId == stock && t.TransactionDate >= from && t.TransactionDate <= to
            );
    }

    public IQueryable<InsiderTransaction> GetByOwner(InsiderOwner owner)
    {
        return GetAll().Where(t => t.InsiderOwnerId == owner.Id);
    }

    public IQueryable<InsiderTransaction> GetByOwnerIds(IEnumerable<Guid> ownerIds)
    {
        return GetAll().Where(t => ownerIds.Contains(t.InsiderOwnerId));
    }

    public IQueryable<InsiderTransaction> GetHistoryByIssuerId(Guid stock)
    {
        return GetAll().Where(t => t.EquityIssuerId == stock);
    }

    /// <summary>
    /// The actual-share rows each insider reported at the issuer on their newest transaction day,
    /// current position first, so an insider's first row is their newest. The day comes from the
    /// issuer's own index and only its rows are fetched: ranking every row instead read the whole
    /// history of an issuer with thousands of them.
    /// </summary>
    public IQueryable<InsiderTransaction> GetNewestDayRows(Guid stock)
    {
        var byStock = GetActualShareRows(stock);
        var newestDays = byStock
            .GroupBy(t => t.InsiderOwnerId)
            .Select(g => new { InsiderOwnerId = g.Key, Date = g.Max(t => t.TransactionDate) });
        return byStock
            .Join(
                newestDays,
                t => new { t.InsiderOwnerId, Date = t.TransactionDate },
                newest => new { newest.InsiderOwnerId, newest.Date },
                (t, newest) => t
            )
            .OrderCurrentPositionFirst();
    }

    /// <summary>
    /// The issuer's actual-share rows that are one of <paramref name="newestRowIds"/> or belong to
    /// one of <paramref name="accessionNumbers"/>, with the owner. A filing reports one closing
    /// balance per ownership bucket, so its last line alone understates an insider holding under
    /// several classes or vehicles. A joint filing returns every owner's lines: the caller keeps
    /// each insider's own.
    /// </summary>
    public IQueryable<InsiderTransaction> GetCurrentPositionRows(
        Guid stock,
        IReadOnlyCollection<Guid> newestRowIds,
        IReadOnlyCollection<string> accessionNumbers
    ) =>
        GetActualShareRows(stock)
            .Where(t =>
                newestRowIds.Contains(t.Id)
                || (t.AccessionNumber != null && accessionNumbers.Contains(t.AccessionNumber))
            )
            .Include(t => t.InsiderOwner);

    /// <summary>
    /// Runs several reads against one snapshot of the database, as one statement sees it, so a
    /// filing replayed between them cannot answer the first read and be gone for the second. A
    /// caller already inside a transaction keeps that transaction's own view, which is one
    /// snapshot only at repeatable read or above.
    /// </summary>
    public async Task<T> ReadInOneSnapshot<T>(
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsRelational() || DbContext.Database.CurrentTransaction != null)
            return await read(cancellationToken);
        var strategy = DbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async operationCancellationToken =>
            {
                await using var transaction = await DbContext.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.RepeatableRead,
                    operationCancellationToken
                );
                // Nothing was written, so the transaction ends when it is disposed. A commit
                // that failed after the rows were read would make the strategy read them again
                // on a context already tracking the first answer.
                return await read(operationCancellationToken);
            },
            cancellationToken
        );
    }

    // The pre-v6 "no securities owned" sentinels (SecurityKind Unknown) and derivative rows are
    // other balances, never the actual-share position.
    private IQueryable<InsiderTransaction> GetActualShareRows(Guid stock) =>
        GetByIssuerId(stock).Where(t => t.SecurityKind == InsiderSecurityKind.NonDerivative);

    /// <summary>
    /// The issuer's actual-share filings, one row per insider and accession, with the keys that
    /// order them newest first the way <see cref="InsiderTradingQueryOrderExtensions.OrderCurrentPositionFirst"/>
    /// orders their rows. Rows without an accession number cannot be grouped into a filing.
    /// </summary>
    public IQueryable<InsiderFilingKey> GetFilingKeys(Guid stock) =>
        GetByIssuerId(stock)
            .Where(t =>
                t.SecurityKind == InsiderSecurityKind.NonDerivative && t.AccessionNumber != null
            )
            .GroupBy(t => new { t.InsiderOwnerId, t.AccessionNumber })
            .Select(g => new InsiderFilingKey
            {
                InsiderOwnerId = g.Key.InsiderOwnerId,
                AccessionNumber = g.Key.AccessionNumber,
                TransactionDate = g.Max(t => t.TransactionDate),
                FilingDate = g.Max(t => t.FilingDate),
            });

    /// <summary>Every actual-share row of these filings, whichever insider filed them.</summary>
    public IQueryable<InsiderTransaction> GetFilingRows(
        Guid stock,
        IReadOnlyCollection<string> accessionNumbers
    ) =>
        GetByIssuerId(stock)
            .Where(t =>
                t.SecurityKind == InsiderSecurityKind.NonDerivative
                && t.AccessionNumber != null
                && accessionNumbers.Contains(t.AccessionNumber)
            );

    /// <summary>
    /// Rows from any amendment that restates transaction and/or holding sections
    /// of the original report an owner filed for this company on
    /// <paramref name="originalFilingDate"/> (the filer-entered
    /// <c>dateOfOriginalSubmission</c>, stable across chained amendments), within
    /// the same authoritative Form 3/4/5 family.
    /// </summary>
    public IQueryable<InsiderTransaction> GetAmendmentsOfOriginal(
        InsiderOwner owner,
        Guid commonStockId,
        DateOnly originalFilingDate,
        InsiderOwnershipForm filingForm
    )
    {
        return GetAll()
            .Where(t =>
                t.InsiderOwnerId == owner.Id
                && t.EquityIssuerId == commonStockId
                && t.FilingForm == filingForm
                && t.OriginalFilingDate == originalFilingDate
                && t.TransactionCode != TransactionCode.IngestMarker
                && !(
                    t.TransactionCode == TransactionCode.Other
                    && t.SecurityTitle == "No Securities Owned"
                    && t.Shares == 0
                )
            );
    }

    /// <summary>
    /// Rows whose amendment has claimed <paramref name="accessionNumber"/> as the
    /// original it replaces — the durable guard that stops a late-arriving (or
    /// re-listed) original from re-inserting rows its amendment already superseded.
    /// </summary>
    public IQueryable<InsiderTransaction> GetAmendmentsClaiming(
        string accessionNumber,
        InsiderOwnershipForm filingForm
    )
    {
        return GetAll()
            .Where(t =>
                t.SupersededAccessionNumber == accessionNumber
                && t.FilingForm == filingForm
                && t.TransactionCode != TransactionCode.IngestMarker
                && !(
                    t.TransactionCode == TransactionCode.Other
                    && t.SecurityTitle == "No Securities Owned"
                    && t.Shares == 0
                )
            );
    }

    /// <summary>
    /// Amendment rows for this owner+company that have not yet resolved which
    /// original they replace, whose filer-entered original date falls in
    /// [<paramref name="windowStart"/>, <paramref name="windowEnd"/>]. The window
    /// absorbs EDGAR's date shift: an after-17:30 submission is indexed the next
    /// business day, so the feed FilingDate of the original can trail the
    /// filer-entered <c>dateOfOriginalSubmission</c> by up to a weekend. Matching
    /// is restricted to the incoming original's Form 3/4/5 family, and to amendments
    /// filed on or after <paramref name="originalFiledOn"/>: no filing amends one filed
    /// after it (a 4/A filed 2026-09-16 once claimed a Form 4 filed 09-18 and deleted
    /// its two sales).
    /// </summary>
    public IQueryable<InsiderTransaction> GetUnresolvedAmendments(
        InsiderOwner owner,
        Guid commonStockId,
        DateOnly windowStart,
        DateOnly windowEnd,
        InsiderOwnershipForm filingForm,
        DateOnly originalFiledOn
    )
    {
        return GetAll()
            .Where(t =>
                t.InsiderOwnerId == owner.Id
                && t.EquityIssuerId == commonStockId
                && t.FilingForm == filingForm
                && t.IsAmendment
                && t.TransactionCode != TransactionCode.IngestMarker
                && !(
                    t.TransactionCode == TransactionCode.Other
                    && t.SecurityTitle == "No Securities Owned"
                    && t.Shares == 0
                )
                && t.SupersededAccessionNumber == null
                && t.OriginalFilingDate != null
                && t.OriginalFilingDate >= windowStart
                && t.OriginalFilingDate <= windowEnd
                && t.FilingDate >= originalFiledOn
            );
    }

    /// <summary>
    /// Candidate original rows an incoming amendment may supersede: the owner's
    /// non-amendment rows for this company filed in
    /// [<paramref name="windowStart"/>, <paramref name="windowEnd"/>] (the
    /// filer-entered original date plus the EDGAR indexing shift). The caller
    /// resolves the single original accession from these before deleting anything.
    /// Candidates from another Form 3/4/5 family, or filed after the amendment
    /// (<paramref name="amendmentFiledOn"/>), are never returned.
    /// </summary>
    public IQueryable<InsiderTransaction> GetOriginalCandidates(
        InsiderOwner owner,
        Guid commonStockId,
        DateOnly windowStart,
        DateOnly windowEnd,
        InsiderOwnershipForm filingForm,
        DateOnly amendmentFiledOn
    )
    {
        return GetAll()
            .Where(t =>
                t.InsiderOwnerId == owner.Id
                && t.EquityIssuerId == commonStockId
                && t.FilingForm == filingForm
                && !t.IsAmendment
                && t.TransactionCode != TransactionCode.IngestMarker
                && !(
                    t.TransactionCode == TransactionCode.Other
                    && t.SecurityTitle == "No Securities Owned"
                    && t.Shares == 0
                )
                && t.FilingDate >= windowStart
                && t.FilingDate <= windowEnd
                && t.FilingDate <= amendmentFiledOn
            );
    }

    /// <summary>
    /// Rows at this owner+company that amendment pairing weighs against a filing arriving there
    /// (<see cref="PairingCounterpart"/>).
    /// </summary>
    public IQueryable<InsiderTransaction> GetPairingCounterparts(
        InsiderOwner owner,
        Guid commonStockId,
        InsiderOwnershipForm filingForm,
        DateOnly filingDate,
        DateOnly? originalFilingDate,
        int dateShiftToleranceDays
    ) =>
        GetAll()
            .Where(
                PairingCounterpart(
                    owner.Id,
                    commonStockId,
                    filingForm,
                    filingDate,
                    originalFilingDate,
                    dateShiftToleranceDays
                )
            );

    /// <summary>
    /// What amendment pairing weighs against a filing arriving at an owner+company: for an
    /// original, the unresolved amendments whose original date falls in the indexing-shift window
    /// before <paramref name="filingDate"/>; for an amendment, the originals filed in that window
    /// after <paramref name="originalFilingDate"/> and the other amendments of the same original.
    /// Only an amendment filed on or after its original pairs with it: none amends a later filing.
    /// A row of a still-unresolved family counts, as it may prove the same family. One expression,
    /// so stored rows and rows a batch has changed but not saved are judged alike.
    /// </summary>
    public static Expression<Func<InsiderTransaction, bool>> PairingCounterpart(
        Guid ownerId,
        Guid commonStockId,
        InsiderOwnershipForm filingForm,
        DateOnly filingDate,
        DateOnly? originalFilingDate,
        int dateShiftToleranceDays
    )
    {
        if (originalFilingDate is not { } originalDate)
        {
            var windowStart = filingDate.AddDays(-dateShiftToleranceDays);
            return t =>
                t.InsiderOwnerId == ownerId
                && t.EquityIssuerId == commonStockId
                && (t.FilingForm == filingForm || t.FilingForm == InsiderOwnershipForm.Unknown)
                && t.TransactionCode != TransactionCode.IngestMarker
                && !(
                    t.TransactionCode == TransactionCode.Other
                    && t.SecurityTitle == "No Securities Owned"
                    && t.Shares == 0
                )
                && t.IsAmendment
                && t.SupersededAccessionNumber == null
                && t.OriginalFilingDate != null
                && t.OriginalFilingDate >= windowStart
                && t.OriginalFilingDate <= filingDate
                && t.FilingDate >= filingDate;
        }

        var windowEnd = originalDate.AddDays(dateShiftToleranceDays);
        return t =>
            t.InsiderOwnerId == ownerId
            && t.EquityIssuerId == commonStockId
            && (t.FilingForm == filingForm || t.FilingForm == InsiderOwnershipForm.Unknown)
            && t.TransactionCode != TransactionCode.IngestMarker
            && !(
                t.TransactionCode == TransactionCode.Other
                && t.SecurityTitle == "No Securities Owned"
                && t.Shares == 0
            )
            && (
                (t.IsAmendment && t.OriginalFilingDate == originalDate)
                || (
                    !t.IsAmendment
                    && t.FilingDate >= originalDate
                    && t.FilingDate <= windowEnd
                    && t.FilingDate <= filingDate
                )
            );
    }

    /// <summary>
    /// Every stored trade row (no holdings or ingest markers) of this owner's other filings at the
    /// issuer that report a trade on one of <paramref name="transactionDates"/>: the filings an
    /// incoming filing's trades may repeat, or be repeated by. Rows this context is about to
    /// delete (a superseded original) are left out, as they no longer report anything.
    /// </summary>
    public async Task<List<InsiderTransaction>> GetRepeatCounterparts(
        Guid ownerId,
        Guid issuerId,
        IReadOnlyCollection<DateOnly> transactionDates,
        string exceptAccession
    )
    {
        if (transactionDates.Count == 0)
            return [];
        var trades = GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == ownerId
                && t.EquityIssuerId == issuerId
                && t.TransactionCode != TransactionCode.Holding
                && t.TransactionCode != TransactionCode.IngestMarker
                && t.AccessionNumber != null
                && t.AccessionNumber != exceptAccession
            );
        var accessions = trades
            .Where(t => transactionDates.Contains(t.TransactionDate))
            .Select(t => t.AccessionNumber)
            .Distinct();
        var rows = await trades.Where(t => accessions.Contains(t.AccessionNumber)).ToListAsync();
        return rows.Where(row => DbContext.Entry(row).State != EntityState.Deleted).ToList();
    }

    /// <summary>
    /// The issuer and lead owner of every trade that two of the owner's filings still both count
    /// (same security kind, day, code, shares, as-filed price, balance after and ownership): the
    /// candidates for marking repeats. The marking rule decides; a pair it declines stays here.
    /// </summary>
    public IQueryable<InsiderRepeatCandidate> GetRepeatCandidates()
    {
        return GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.TransactionCode != TransactionCode.Holding
                && t.TransactionCode != TransactionCode.IngestMarker
                && t.AccessionNumber != null
                && t.RepeatOfAccessionNumber == null
            )
            .GroupBy(t => new
            {
                t.EquityIssuerId,
                t.InsiderOwnerId,
                t.TransactionDate,
                t.TransactionCode,
                t.Shares,
                t.ReportedPricePerShare,
                t.SharesOwnedAfter,
                t.SecurityKind,
                t.OwnershipNature,
            })
            .Where(g => g.Select(t => t.AccessionNumber).Distinct().Count() > 1)
            .Select(g => new InsiderRepeatCandidate
            {
                EquityIssuerId = g.Key.EquityIssuerId,
                InsiderOwnerId = g.Key.InsiderOwnerId,
            })
            .Distinct();
    }

    /// <summary>Every trade row (no holdings or ingest markers) of one owner at one issuer.</summary>
    public IQueryable<InsiderTransaction> GetOwnerTradesAtIssuer(Guid ownerId, Guid issuerId)
    {
        return GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == ownerId
                && t.EquityIssuerId == issuerId
                && t.TransactionCode != TransactionCode.Holding
                && t.TransactionCode != TransactionCode.IngestMarker
                && t.AccessionNumber != null
            );
    }

    public IQueryable<InsiderTransaction> GetByAccessionNumber(string accessionNumber)
    {
        return GetAll().Where(t => t.AccessionNumber == accessionNumber);
    }

    public IQueryable<InsiderTransaction> GetRecentByType(TransactionCode code, DateOnly since)
    {
        return GetAll().Where(t => t.TransactionCode == code && t.TransactionDate >= since);
    }

    public IQueryable<InsiderTransaction> GetRecent(DateOnly since)
    {
        return GetAll().Where(t => t.TransactionDate >= since);
    }
}
