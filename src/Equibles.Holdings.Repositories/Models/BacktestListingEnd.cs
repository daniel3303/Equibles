namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The verified last trading day of one exact listing. A renamed listing that trades on has none,
/// and neither has another company's listing that took the ticker over.
/// </summary>
public sealed record BacktestListingEnd(string ListedTicker, DateOnly EndedOn);
