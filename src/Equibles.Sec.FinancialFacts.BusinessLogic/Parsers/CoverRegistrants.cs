using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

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

    /// <summary>Every CIK a co-registrant member states, whether or not it names that member alone.</summary>
    public HashSet<string> CoRegistrantCiks { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The file numbers of the co-registrant members the cover names by file number only.</summary>
    public HashSet<string> FileNumbersWithoutCik { get; init; } = new(StringComparer.Ordinal);

    public CoverRegistrantSet ToSet() =>
        new()
        {
            Ciks = new[] { FilerCik }
                .Concat(CoRegistrantCiks)
                .Where(cik => cik != null)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            FileNumbersWithoutCik = FileNumbersWithoutCik.Order(StringComparer.Ordinal).ToList(),
        };
}
