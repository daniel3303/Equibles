using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>The inputs of the handover rules that are small enough to read whole, once per pass.</summary>
public sealed class CusipHandoverDirectory
{
    public required CusipSpanArchive Archive { get; init; }

    /// <summary>The issuers with a US main listing that are not investment companies.</summary>
    public required IReadOnlyDictionary<Guid, CusipHandoverIssuer> Issuers { get; init; }

    /// <summary>The numbers to judge.</summary>
    public required ILookup<Guid, CusipHandoverCase> Cases { get; init; }

    public required ILookup<Guid, string> Aliases { get; init; }

    public required ILookup<Guid, string> OwnCusips { get; init; }

    public required ILookup<string, Guid> CusipHolders { get; init; }

    /// <summary>US listings by issuer, with the ticker as the listing spells it.</summary>
    public required ILookup<Guid, (string Ticker, DateOnly? DelistedOn)> Listings { get; init; }

    public required ILookup<Guid, RegisteredSecurity> Registrations { get; init; }

    public required ILookup<string, OwnershipSubject> OwnershipSubjects { get; init; }

    public required ILookup<Guid, RegistrantSuccession> Successions { get; init; }

    /// <summary>What these inputs say about one issuer; the larger tables are still missing from it.</summary>
    public CusipHandoverEvidence Evidence(Guid issuerId)
    {
        var issuer = Issuers[issuerId];
        return new CusipHandoverEvidence
        {
            IssuerId = issuerId,
            MainTicker = issuer.MainTicker,
            MainCusip = issuer.MainCusip,
            Archive = Archive,
            OwnCusips = OwnCusips[issuerId].ToHashSet(StringComparer.Ordinal),
            CusipHolders = CusipHolders,
            OwnCiks = issuer
                .Ciks.Select(cik => cik.TrimStart('0'))
                .ToHashSet(StringComparer.Ordinal),
            Listings = Listings[issuerId]
                .ToLookup(
                    listing => TickerNormalizer.ArchiveSymbol(listing.Ticker),
                    listing => listing.DelistedOn,
                    StringComparer.Ordinal
                ),
            Registrations = Registrations[issuerId]
                .GroupBy(registration => registration.Symbol, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal),
            OwnershipSubjects = OwnershipSubjects,
            Successions = Successions[issuerId].ToList(),
        };
    }
}
