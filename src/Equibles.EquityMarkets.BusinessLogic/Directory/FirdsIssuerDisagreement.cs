using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

internal static class FirdsIssuerDisagreement
{
    internal const int MappingVersion = 1;
    internal const string Switch = "EQUIBLES_FIRDS_ISSUER_DISAGREEMENTS";

    internal static bool Enabled =>
        string.Equals(
            Environment.GetEnvironmentVariable(Switch),
            "true",
            StringComparison.OrdinalIgnoreCase
        );

    internal static bool Applies(FirdsInstrumentRecord line, GleifIssuerIdentity agency) =>
        line.Cfi is { Length: 6 }
        && (
            line.Cfi.StartsWith("ES", StringComparison.Ordinal)
            || line.Cfi.StartsWith("EP", StringComparison.Ordinal)
        )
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

        var registerInactive = Inactive(register);
        var agencyInactive = Inactive(agency);
        if (registerInactive || agencyInactive)
            return Choose(registerInactive, agencyInactive, "inactive-or-duplicate");

        var ordinary = line.Cfi.StartsWith("ES", StringComparison.Ordinal);
        if (
            ordinary
            && register.Category != null
            && agency.Category != null
            && register.Category != agency.Category
            && (register.Category == "FUND" || agency.Category == "FUND")
        )
            return Choose(
                register.Category == "FUND",
                agency.Category == "FUND",
                "fund-for-ordinary-share"
            );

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
            && PublicPrivateForms(register.Jurisdiction) is { } forms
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
                winner.EntityStatus == "ACTIVE" && winner.RegistrationStatus is "ISSUED" or "LAPSED"
                ? new FirdsIssuerResolution(winner, register, reason, otherIsin)
                : null;
        }
    }

    private static bool Inactive(GleifIssuerIdentity issuer) =>
        issuer.EntityStatus == "INACTIVE" || issuer.RegistrationStatus == "DUPLICATE";

    // ISO 20275 ELF entries with an unambiguous public/private distinction in the same jurisdiction.
    private static LegalForms PublicPrivateForms(string jurisdiction) =>
        jurisdiction switch
        {
            "GB" => new(["B6ES"], ["H0PO"]),
            "NL" => new(["B5PM"], ["54M6"]),
            "HU" => new(["8UEG"], ["BMYJ", "P9F2"]),
            "NO" => new(["IQGE"], ["YI42"]),
            _ => null,
        };

    private sealed record LegalForms(string[] Public, string[] Private)
    {
        public bool IsPublic(string code) => Public.Contains(code, StringComparer.Ordinal);

        public bool IsPrivate(string code) => Private.Contains(code, StringComparer.Ordinal);
    }
}
