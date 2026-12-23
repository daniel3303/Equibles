using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

internal static class FirdsIssuerDisagreement
{
    internal const int MappingVersion = 2;
    internal const string Switch = "EQUIBLES_FIRDS_ISSUER_DISAGREEMENTS";

    internal static bool Enabled =>
        string.Equals(
            Environment.GetEnvironmentVariable(Switch),
            "true",
            StringComparison.OrdinalIgnoreCase
        );

    internal static bool IsOrdinaryOrPreferenceShare(string cfi) =>
        cfi is { Length: 6 }
        && (
            cfi.StartsWith("ES", StringComparison.Ordinal)
            || cfi.StartsWith("EP", StringComparison.Ordinal)
        );

    internal static bool Applies(FirdsInstrumentRecord line, GleifIssuerIdentity agency) =>
        IsOrdinaryOrPreferenceShare(line.Cfi)
        && InternationalSecurityIdentifiers.IsValidIsin(line.Isin)
        && InternationalSecurityIdentifiers.IsValidLei(line.Lei)
        && agency.RequestedIsin == line.Isin
        && InternationalSecurityIdentifiers.IsValidLei(agency.LegalEntityIdentifier)
        && agency.LegalEntityIdentifier != line.Lei;

    // These are ordered exclusions, not scores. Unknown metadata cannot distinguish the two candidates.
    internal static FirdsIssuerResolution Resolve(
        FirdsInstrumentRecord line,
        GleifIssuerIdentity register,
        GleifIssuerIdentity agency,
        IReadOnlyDictionary<string, string> agreedOtherShares = null
    )
    {
        if (
            !Applies(line, agency)
            || register.RequestedLei != line.Lei
            || register.LegalEntityIdentifier != line.Lei
        )
            return null;

        var ordinary = line.Cfi.StartsWith("ES", StringComparison.Ordinal);
        var registerInactive = Inactive(register);
        var agencyInactive = Inactive(agency);
        if (registerInactive || agencyInactive)
            return Choose(registerInactive, agencyInactive, "inactive-or-duplicate");

        var registerFund = register.Category == "FUND";
        var agencyFund = agency.Category == "FUND";
        if (ordinary && (registerFund || agencyFund))
        {
            if (register.Category == null || agency.Category == null)
                return null;
            return Choose(registerFund, agencyFund, "fund-for-ordinary-share");
        }

        var country = line.Isin[..2];
        if (
            register.Country is { Length: 2 }
            && agency.Country is { Length: 2 }
            && (register.Country == country) != (agency.Country == country)
        )
            return Choose(
                register.Country != country,
                agency.Country != country,
                "legal-address-country"
            );

        if (
            register.Jurisdiction == agency.Jurisdiction
            && FirdsIssuerReference.PublicPrivateForms(register.Jurisdiction) is { } forms
        )
        {
            if (forms.IsPublic(register.LegalForm) && forms.IsPrivate(agency.LegalForm))
                return Choose(false, true, "public-legal-form");
            if (forms.IsPrivate(register.LegalForm) && forms.IsPublic(agency.LegalForm))
                return Choose(true, false, "public-legal-form");
        }

        if (agreedOtherShares == null)
            return null;
        var registerOther = agreedOtherShares.GetValueOrDefault(line.Lei);
        var agencyOther = agreedOtherShares.GetValueOrDefault(agency.LegalEntityIdentifier);
        return Choose(
            registerOther != null,
            agencyOther != null,
            "other-share-named-by-both",
            registerOther ?? agencyOther
        );

        FirdsIssuerResolution Choose(
            bool dropRegister,
            bool dropAgency,
            string reason,
            string otherIsin = null
        )
        {
            if (dropRegister == dropAgency)
                return null;
            var winner = dropRegister ? agency : register;
            return
                winner.EntityStatus == "ACTIVE"
                && winner.RegistrationStatus is "ISSUED" or "LAPSED"
                && (!ordinary || winner.Category != "FUND")
                ? new FirdsIssuerResolution(winner, register, reason, otherIsin)
                : null;
        }
    }

    // Three different counterpart issuers is enough to flag recurring substitution. In the retained
    // register-to-numbering-agency comparison this captures the venue reporter with four unrelated
    // opponents and the bulk reporter with 289, while a two-way conflict alone supplies no pattern.
    internal const int RepeatedDisagreementThreshold = 3;

    internal static bool BothExcluded(
        FirdsInstrumentRecord line,
        GleifIssuerIdentity register,
        GleifIssuerIdentity agency
    ) =>
        Inactive(register) && Inactive(agency)
        || line.Cfi.StartsWith("ES", StringComparison.Ordinal)
            && register.Category == "FUND"
            && agency.Category == "FUND";

    private static bool Inactive(GleifIssuerIdentity issuer) =>
        issuer.EntityStatus == "INACTIVE" || issuer.RegistrationStatus == "DUPLICATE";
}
