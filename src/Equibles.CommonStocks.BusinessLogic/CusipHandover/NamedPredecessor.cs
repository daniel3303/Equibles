namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The registrant before the issuer, and how many independent filers name it.</summary>
/// <param name="Company">Null when nobody names one, or when the filers name several.</param>
/// <param name="Others">The witnesses that name another company.</param>
/// <param name="IsCorroborated">Enough witnesses agree; otherwise it is the only company any names.</param>
public sealed record NamedPredecessor(
    string Company,
    int Witnesses,
    int Others,
    bool IsCorroborated,
    bool Several
)
{
    public static NamedPredecessor Read(
        IReadOnlyCollection<OwnershipFiling> filings,
        DateOnly last,
        IReadOnlySet<string> ownCiks
    )
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var isRecent in new[] { false, true })
        {
            var witnesses = OwnershipWitness.BeforeTheIssuer(filings, last, ownCiks, isRecent);
            var named = witnesses
                .Where(witness => witness.Company != null)
                .GroupBy(witness => witness.Company)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            if (OwnershipWitness.MostNamed(witnesses) is { } company)
                return new(
                    company,
                    named[company],
                    named.Values.Sum() - named[company],
                    IsCorroborated: true,
                    Several: false
                );
            if (counts.Count == 0)
                counts = named;
        }
        return counts.Count == 1
            ? new(counts.Keys.Single(), counts.Values.Single(), 0, false, false)
            : new(null, 0, counts.Values.Sum(), false, counts.Count > 1);
    }
}
