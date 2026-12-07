namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// The registrants a cover page names: the filer CIK its dimensionless context states, and each
/// co-registrant a context carrying only a <c>dei:LegalEntityAxis</c> member describes by its own
/// CIK or file number. CIKs are canonical (unpadded).
/// </summary>
internal sealed class CoverRegistrants
{
    public string FilerCik { get; init; }

    /// <summary>Each co-registrant member the cover states one CIK for that no other registrant shares.</summary>
    public Dictionary<string, string> CiksByMember { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Every co-registrant member, whether or not the cover states a usable CIK for it.</summary>
    public HashSet<string> Members { get; init; } = new(StringComparer.Ordinal);

    public List<string> Ciks =>
        new[] { FilerCik }
            .Concat(CiksByMember.Values)
            .Where(cik => cik != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
