namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Filers that share a CIK, and the company their Schedule 13D and 13G filings for one number name.
/// </summary>
/// <param name="Company">Null when they name more than one, which makes them a witness for none.</param>
/// <param name="FiledOn">The dates of all their filings.</param>
/// <param name="HasStoredFiling">
/// A filing that names <paramref name="Company"/> was read itself. One that names another company
/// vouches for nothing here.
/// </param>
public sealed record OwnershipWitness(
    string Company,
    IReadOnlySet<string> Companies,
    IReadOnlyList<DateOnly> FiledOn,
    bool HasStoredFiling
)
{
    private const int MinimumWitnesses = 2;
    private const int NamedByPercent = 75;

    // A filing made longer than this after a number's last day is no evidence about it.
    private const int EvidenceDays = 120;

    // A number can have belonged to another registrant long ago; its last years then decide.
    private const int RecentDays = 5 * 365;

    /// <summary>
    /// The independent witnesses among the filings of a period. A company is never one for itself.
    /// What a witness named while the number lived counts before what it named later: a filer that
    /// named the old registrant and then the successor is a witness for the old one.
    /// </summary>
    public static IReadOnlyList<OwnershipWitness> Find(
        IEnumerable<OwnershipFiling> filings,
        DateOnly last,
        DateOnly? from,
        DateOnly? through
    )
    {
        var groups = new List<(HashSet<string> Filers, List<OwnershipFiling> Filings)>();
        foreach (var filing in filings)
        {
            if (
                filing.FilerCiks.Count == 0
                || filing.FilerCiks.Contains(filing.SubjectCik)
                || filing.FiledOn < from
                || filing.FiledOn > through
            )
                continue;
            var joined = groups.Where(group => group.Filers.Overlaps(filing.FilerCiks)).ToList();
            groups.RemoveAll(joined.Contains);
            groups.Add(
                (
                    joined
                        .SelectMany(group => group.Filers)
                        .Concat(filing.FilerCiks)
                        .ToHashSet(StringComparer.Ordinal),
                    [.. joined.SelectMany(group => group.Filings), filing]
                )
            );
        }
        return groups
            .Select(group =>
            {
                var telling = group.Filings.Where(filing => filing.FiledOn <= last).ToList();
                var companies = (telling.Count > 0 ? telling : group.Filings)
                    .Select(filing => filing.SubjectCik)
                    .ToHashSet(StringComparer.Ordinal);
                var company = companies.Count == 1 ? companies.Single() : null;
                return new OwnershipWitness(
                    company,
                    companies,
                    group.Filings.Select(filing => filing.FiledOn).ToList(),
                    group.Filings.Any(filing => filing.IsStored && filing.SubjectCik == company)
                );
            })
            .ToList();
    }

    /// <summary>The witnesses among the filings that can say whose number it was when it ended.</summary>
    public static IReadOnlyList<OwnershipWitness> AtTheEnd(
        IEnumerable<OwnershipFiling> filings,
        DateOnly last,
        DateOnly? from = null
    ) => Find(filings, last, from, last.AddDays(EvidenceDays));

    /// <summary>
    /// The company whose number it was, with the day its witnesses are counted from; no company when
    /// too few agree, or when the whole life of the number and its last years name different ones.
    /// </summary>
    public static (string Company, DateOnly? From) Subject(
        IReadOnlyCollection<OwnershipFiling> filings,
        DateOnly last
    )
    {
        var recently = last.AddDays(-RecentDays);
        var ever = MostNamed(AtTheEnd(filings, last));
        var lately = MostNamed(AtTheEnd(filings, last, recently));
        if (ever != null)
            return lately == null || lately == ever ? (ever, null) : (null, null);
        return lately != null ? (lately, recently) : (null, null);
    }

    /// <summary>
    /// The registrant before the issuer, named while the number lived by witnesses that name no CIK of
    /// the issuer: the company most of them name, else the only one any names.
    /// </summary>
    public static (string Company, bool Several) Predecessor(
        IReadOnlyCollection<OwnershipFiling> filings,
        DateOnly last,
        IReadOnlySet<string> ownCiks
    )
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var from in new DateOnly?[] { null, last.AddDays(-RecentDays) })
        {
            var witnesses = Find(filings, last, from, last)
                .Where(witness => !witness.Companies.Overlaps(ownCiks))
                .ToList();
            if (MostNamed(witnesses) is { } company)
                return (company, false);
            if (named.Count == 0)
                named.UnionWith(witnesses.Select(witness => witness.Company).OfType<string>());
        }
        return named.Count == 1 ? (named.Single(), false) : (null, named.Count > 1);
    }

    private static string MostNamed(IEnumerable<OwnershipWitness> witnesses)
    {
        var companies = witnesses
            .Where(witness => witness.Company != null)
            .GroupBy(witness => witness.Company)
            .Select(group => (Company: group.Key, Witnesses: group.Count()))
            .OrderByDescending(entry => entry.Witnesses)
            .ToList();
        return
            companies.Count > 0
            && companies[0].Witnesses >= MinimumWitnesses
            && companies[0].Witnesses * 100
                >= NamedByPercent * companies.Sum(entry => entry.Witnesses)
            ? companies[0].Company
            : null;
    }
}
