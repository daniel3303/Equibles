using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Models;

/// <summary>One balance a filing reports: the row that closes it and every row it ran through.</summary>
/// <param name="FollowsForm">The rows stand as the form lists them (InsiderFilingOrder).</param>
internal sealed record InsiderPositionBalance(
    InsiderTransaction Closing,
    IReadOnlyList<InsiderTransaction> Rows,
    bool FollowsForm = false
);
