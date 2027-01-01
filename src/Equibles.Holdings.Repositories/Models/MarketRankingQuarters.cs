namespace Equibles.Holdings.Repositories.Models;

/// <summary>The 13F quarters a market-wide ranking can be asked for.</summary>
/// <param name="Dates">The quarters that answer, newest first.</param>
/// <param name="Pending">
/// The newest quarter while its first 13Fs are in and the worker has not ranked it yet; it is not
/// among <paramref name="Dates"/>. A request that names no quarter reads the first of those, and one
/// that names this quarter is told that it is not computed yet.
/// </param>
public sealed record MarketRankingQuarters(IReadOnlyList<DateOnly> Dates, DateOnly? Pending);
