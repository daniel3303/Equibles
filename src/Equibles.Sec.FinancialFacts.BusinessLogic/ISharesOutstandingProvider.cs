using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads a stock's shares-outstanding figures from the SEC cover-page XBRL facts. Abstracted so
/// callers in other modules (e.g. a price importer) depend on the contract rather than the
/// concrete provider, which lets module-isolated tests substitute it without pulling in the
/// FinancialFacts/SEC entity model.
/// </summary>
public interface ISharesOutstandingProvider
{
    /// <summary>
    /// The shares on the most-recently-filed consolidated cover-page fact, or null when the issuer
    /// has none on record (e.g. a multi-class filer that reports the count only per share class).
    /// An amended report that repeats an older cover page yields to the report of a later period.
    /// </summary>
    Task<long?> GetReportedSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The entity total summed across a multi-class issuer's per-share-class cover-page facts, or
    /// null when no per-class facts are on record.
    /// </summary>
    Task<long?> GetSummedPerClassSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The issuer's current entity-wide share count, taken from the authoritative
    /// dei:EntityCommonStockSharesOutstanding cover-page tag: the more-recently-filed of the latest
    /// consolidated cover-page fact and the latest per-class sum. A single-class issuer (only a
    /// consolidated fact) or a multi-class issuer that never reported a consolidated count (only
    /// per-class facts) returns that one figure. When an issuer reports <em>both</em> — e.g. a
    /// dual-class filer whose classless cover-page series ended years ago when it switched to
    /// per-class reporting — the stale consolidated value must not win, so the figure from the
    /// most recent filing is used. The us-gaap:CommonStockSharesOutstanding balance-sheet count
    /// (frequently a nominal placeholder for shells and multi-class filers) is used only as a
    /// fallback when the issuer never reported the cover-page tag. Null when neither is on
    /// record, or when the latest cover-page count is a filing artifact — contradicted as a
    /// collapse by both the issuer's previous cover-page count and the same filing's
    /// balance-sheet count — in which case EDGAR abstains and the caller's fallback source (the
    /// price feed's listed-security count) stands.
    /// A 10-Q or 10-K for a later period whose cover states no usable count replaces an older cover
    /// count with its own balance-sheet count, dated the day of that balance sheet, when it counts
    /// the same shares (<see cref="NewerReportShareCountReader"/>).
    /// A count its own report proves not to be the common stock of outside owners is corrected
    /// (<see cref="ShareCountCorrectionReason"/>), whichever of the two states it. Null as well while a count is
    /// unproven after such a correction (<see cref="CurrentSharesOutstanding.Unproven"/>): no other source's count
    /// stands in for it then.
    /// The count is restated onto today's split basis: a captured primary-series split effective
    /// after the fact's as-of date rescales it (a 1-for-30 reverse split divides it by 30), so
    /// the months between a split and the issuer's next cover page do not serve a stale-basis
    /// count. The first post-split cover page makes the restatement a natural no-op.
    /// </summary>
    Task<long?> GetCurrentSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The resolved current share count together with its effective as-of date, filing date, and
    /// source kind (periodic cover page, corroborated post-closing Schedule 13D/13G issuer-supplied
    /// basic common share count, or balance-sheet count). When a post-closing 13D/13G count or a newer
    /// report's balance sheet supersedes an earlier periodic count,
    /// <see cref="CurrentSharesOutstanding.SupersededPeriodicShares"/> carries the split-adjusted
    /// periodic count it replaced, as its cover page states it. A post-closing count never supersedes a corrected or an
    /// unproven one: a holder quotes the company's own number. Where no count is known because the report's is unproven,
    /// the evidence says so (<see cref="CurrentSharesOutstanding.Unproven"/>) and states no shares.
    /// </summary>
    Task<CurrentSharesOutstanding> GetCurrentSharesEvidence(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The current count when it departs from its cover page (<see cref="CurrentSharesOutstanding.Correction"/>) for a
    /// reason the stored count was not corrected for: storing it moves the count without a change the company filed.
    /// Null for every other count, also for the next report's under the same reason.
    /// </summary>
    Task<CurrentSharesOutstanding> GetNewlyCorrectedShares(
        EquityIssuer stock,
        long storedShares,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// What <see cref="GetCurrentSharesEvidence"/> answered on the day before the report behind the current count was
    /// filed. Null when nothing was on record then.
    /// </summary>
    Task<CurrentSharesOutstanding> GetSharesEvidenceBeforeNewestReport(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Batch-prefilters issuers that hold candidate post-closing Schedule 13D/13G share counts and
    /// resolves only those candidates, avoiding per-stock queries on ordinary pages and sweeps.
    /// </summary>
    Task<Dictionary<Guid, CurrentSharesOutstanding>> GetPostClosingShareCounts(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The count behind <see cref="GetCurrentSharesOutstanding"/> as its filing states it, and
    /// only when the same filing's balance sheet states a count in the same unit; null otherwise.
    /// Two differences from the current count, both for a caller that reads it as the shares
    /// behind a depositary receipt. It is not restated onto today's split basis: a split recorded
    /// for a depositary listing is as a rule a change of its deposit ratio, which moves the
    /// receipt's price and none of the shares behind it. And it needs the second statement,
    /// because a cover-page count typed in thousands is a real filing shape, and on its own it
    /// reads exactly like a count of another unit.
    /// </summary>
    Task<long?> GetCorroboratedSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// True when the fact backing <see cref="GetCurrentSharesOutstanding"/> — the latest
    /// consolidated cover-page fact or the latest per-class filing, whichever wins the pick —
    /// comes from a foreign-private-issuer annual form (20-F or 40-F). Such issuers report the
    /// cover-page count in <em>ordinary</em> shares, a different unit from the US-listed ADR a
    /// price feed quotes, so the reported count must not be reconciled against an ADR market cap
    /// / price (it would inflate it by the ADR ratio). False for domestic 10-K/10-Q filers and
    /// when no shares fact is on record.
    /// </summary>
    Task<bool> IsForeignPrivateIssuer(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    );
}
