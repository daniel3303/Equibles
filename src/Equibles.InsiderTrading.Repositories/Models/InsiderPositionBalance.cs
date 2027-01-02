using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Models;

/// <summary>One balance a filing reports: the row that closes it and every row it ran through.</summary>
internal sealed record InsiderPositionBalance(
    InsiderTransaction Closing,
    IReadOnlyList<InsiderTransaction> Rows
);
