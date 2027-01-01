namespace Equibles.InsiderTrading.Repositories.Holdings.Models;

/// <summary>The issuer whose holdings are counted; a note that names it names no adviser.</summary>
/// <param name="Ciks">Every CIK it files under, without leading zeros.</param>
public sealed record InsiderHoldingsIssuer(string Name, IReadOnlySet<string> Ciks);
