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
    /// <param name="asStored">Reads what the database holds, past any change this context tracks.</param>
    public async Task<List<InsiderTransaction>> GetRepeatCounterparts(
        Guid ownerId,
        Guid issuerId,
        IReadOnlyCollection<DateOnly> transactionDates,
        string exceptAccession,
        bool asStored = false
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
        var found = trades.Where(t => accessions.Contains(t.AccessionNumber));
        if (asStored)
            return await found.AsNoTracking().ToListAsync();
        var rows = await found.ToListAsync();
        return rows.Where(row => DbContext.Entry(row).State != EntityState.Deleted).ToList();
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
