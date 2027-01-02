using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>Optional host callbacks for a scheduled cash dividend price review.</summary>
public sealed class CashDividendPriceReviewHooks
{
    /// <summary>
    /// Acquires the host's listing lease before the review starts its transaction or takes its locks. The review
    /// disposes the lease after the transaction ends. Returning null skips that attempt for the listing.
    /// </summary>
    public Func<Guid, CancellationToken, Task<IAsyncDisposable>> AcquireListingLease { get; init; }

    /// <summary>
    /// Asked about a stored payment the price review would otherwise refuse, with the issuer and payment locked.
    /// Return false to keep the payment. The listing and payment are for reading only.
    /// </summary>
    public Func<
        EquityListing,
        CashDividend,
        CancellationToken,
        Task<bool>
    > AllowRefusal { get; init; }

    /// <summary>
    /// Chooses the admission to apply to a source's refused payments while the issuer is locked. The listing is
    /// for reading only. A null admission allows the usual review for that source.
    /// </summary>
    public Func<
        EquityListing,
        CashDividendSource,
        CashDividendAdmission
    > RestoreAdmission { get; init; }

    /// <summary>
    /// Stages host evidence or durable work for the payments being removed, including their applied price markers.
    /// Use the review's scoped database context so these writes commit or roll back with the removals and refusals.
    /// The listing and payment rows are for reading only.
    /// </summary>
    public Func<
        EquityListing,
        IReadOnlyList<CashDividend>,
        CancellationToken,
        Task
    > BeforeRefusalCommit { get; init; }
}
