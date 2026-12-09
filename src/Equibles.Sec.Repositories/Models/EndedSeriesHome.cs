namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// A symbol an ended fund series carried and the issuer whose fund it was, with the newest last
/// report among that issuer's ended series that carried it.
/// </summary>
public sealed record EndedSeriesHome(string Ticker, Guid IssuerId, DateOnly LastReport);
