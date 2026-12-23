namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>Two listings of one ticker that a successor fold joins: the retired one folds into the surviving one.</summary>
public sealed record EquityListingFold(
    Guid RetiredListingId,
    Guid SurvivingListingId,
    string Ticker
);

/// <summary>
/// A module's reason to keep two listings apart for now. Asked inside the merge's transaction, after both issuers are
/// locked and before any listing folds, so what it reads cannot change before the merge commits. Each reason it returns
/// refuses the merge as held (<see cref="EquityIssuerMergeReport.Held"/>): the same merge may go through once it clears.
/// </summary>
public interface IEquityListingFoldGuard
{
    Task<IReadOnlyList<string>> Holds(
        IReadOnlyList<EquityListingFold> folds,
        CancellationToken cancellationToken
    );
}
