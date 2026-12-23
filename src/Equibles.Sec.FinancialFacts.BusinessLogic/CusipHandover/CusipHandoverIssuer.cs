namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>An issuer's main symbol and number, and every CIK it files under as stored.</summary>
public sealed record CusipHandoverIssuer(
    string MainTicker,
    string MainCusip,
    IReadOnlyList<string> Ciks
)
{
    public static IReadOnlyList<string> CiksOf(string cik, IEnumerable<string> secondaryCiks) =>
        (secondaryCiks ?? []).Append(cik).Where(value => value != null).ToList();

    /// <summary>
    /// Whether a filing list read for these CIKs still speaks for the issuer: a CIK it gained since
    /// can carry an earlier report or a bankruptcy.
    /// </summary>
    public bool IsWholeFor(IEnumerable<string> ciks) => Ciks.ToHashSet().SetEquals(ciks);
}
