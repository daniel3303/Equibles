using Equibles.CommonStocks.Data.Helpers;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Decides which figures of a filing with several registrants belong to one of them. An untagged figure belongs only
/// to the filer the cover's untagged CIK names; every other registrant owns only the figures tagged with its own
/// legal-entity member.
/// </summary>
public static class RegistrantOwnership
{
    internal const string LegalEntityAxis = "dei:LegalEntityAxis";

    // IssuerCoverStatement.RegistrantMember, and the length every stored dimension member must fit.
    private const int MemberMaxLength = 256;

    private static readonly string[] BalanceSheetTotals =
    [
        "Assets",
        "LiabilitiesAndStockholdersEquity",
    ];

    /// <summary>
    /// The issuer's role in the filing. A co-registrant without a member is one the cover ties to no single member, so
    /// no figure of the filing can be shown to be its own.
    /// </summary>
    /// <param name="registrants">The registrants the cover names.</param>
    /// <param name="issuerCiks">Every CIK that files for the issuer.</param>
    /// <param name="issuerFileNumber">The file number EDGAR lists the issuer's periodic reports under.</param>
    /// <param name="sharedWithAnotherIssuer">Whether another issuer stores the same accession.</param>
    public static RegistrantClaim Resolve(
        FilingRegistrants registrants,
        IEnumerable<string> issuerCiks,
        string issuerFileNumber,
        bool sharedWithAnotherIssuer
    )
    {
        var own = issuerCiks
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => cik != null)
            .ToHashSet(StringComparer.Ordinal);
        RegistrantClaim Claim(FilingRegistrantRole role, string member = null) =>
            new(role, member, sharedWithAnotherIssuer);
        // Two members answering to one issuer tie its figures to neither.
        RegistrantClaim CoRegistrant(IReadOnlyList<FilingRegistrantMember> members) =>
            Claim(
                FilingRegistrantRole.CoRegistrant,
                members.Count == 1 && members[0].Member.Length <= MemberMaxLength
                    ? members[0].Member
                    : null
            );

        if (registrants.FilerCik != null && own.Contains(registrants.FilerCik))
            return Claim(FilingRegistrantRole.Filer);
        var byCik = registrants.Members.Where(member => member.Ciks.Any(own.Contains)).ToList();
        if (byCik.Count > 0)
            return CoRegistrant(byCik.All(member => member.Ciks.All(own.Contains)) ? byCik : []);
        if (registrants.FilerCik == null)
            return Claim(FilingRegistrantRole.Unresolved);

        // Some covers repeat the filer's CIK under a co-registrant's member, or state none there: the file number is
        // then the only identifier it states of its own. A conflicting member still counts against its uniqueness.
        var fileNumber = NormalizeFileNumber(issuerFileNumber);
        var byFileNumber = registrants
            .Members.Where(member =>
                fileNumber != null
                && member.FileNumbers.Any(number => NormalizeFileNumber(number) == fileNumber)
            )
            .ToList();
        if (byFileNumber.Any(member => member.Ciks.All(cik => cik == registrants.FilerCik)))
            return CoRegistrant(byFileNumber.Count == 1 ? byFileNumber : []);
        return sharedWithAnotherIssuer ? CoRegistrant([]) : Claim(FilingRegistrantRole.Unresolved);
    }

    /// <summary>
    /// The co-registrant's own figures: the facts tagged with its member, with that member taken off. A fact carrying
    /// nothing else becomes the company's undimensioned figure; every other dimension stays.
    /// </summary>
    public static List<ParsedXbrlFact> OwnFigures(
        IEnumerable<ParsedXbrlFact> facts,
        string member,
        string issuerCik
    ) =>
        member == null
            ? []
            : facts
                .Select(fact => OwnFigure(fact, member, issuerCik))
                .OfType<ParsedXbrlFact>()
                .ToList();

    internal static ParsedXbrlFact OwnFigure(ParsedXbrlFact fact, string member, string issuerCik)
    {
        if (member == null || fact.HasUnparsedContext)
            return null;

        var entities = fact
            .Dimensions.Where(dimension => dimension.Axis == LegalEntityAxis)
            .ToList();
        if (!IsOwnMember(entities, member))
            return null;

        var others = fact.Dimensions.Where(dimension => dimension != entities[0]).ToList();
        return fact.WithDimensions(others, others.Count == 0 ? issuerCik : null);
    }

    internal static bool IsOwnMember(
        IReadOnlyList<ParsedXbrlDimension> legalEntities,
        string member
    ) => member != null && legalEntities.Count == 1 && legalEntities[0].Member == member;

    /// <summary>
    /// Whether the figures state both balance-sheet totals at the report date. A co-registrant whose member does not is
    /// one whose statements the filing does not carry, or whose cover was misread.
    /// </summary>
    public static bool StatesBalanceSheet(
        IReadOnlyCollection<ParsedXbrlFact> ownFigures,
        DateOnly reportDate
    ) =>
        BalanceSheetTotals.All(tag =>
            ownFigures.Any(fact =>
                fact.Tag == tag
                && fact.IsInstant
                && fact.PeriodEnd == reportDate
                && fact.Dimensions.Count == 0
                && string.Equals(fact.Taxonomy, "us-gaap", StringComparison.OrdinalIgnoreCase)
            )
        );

    // EDGAR pads a file number's parts with zeros where a cover may not: 001-03672 and 1-3672 are one registration.
    internal static string NormalizeFileNumber(string fileNumber) =>
        string.IsNullOrWhiteSpace(fileNumber)
            ? null
            : string.Join('-', fileNumber.Trim().Split('-').Select(part => part.TrimStart('0')));
}

/// <summary>An issuer's role in one filing and, for a co-registrant the cover ties to one, its member.</summary>
public sealed record RegistrantClaim(
    FilingRegistrantRole Role,
    string Member,
    bool SharedWithAnotherIssuer
);
