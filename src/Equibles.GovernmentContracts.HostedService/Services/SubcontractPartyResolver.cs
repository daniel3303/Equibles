using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// Decides which listed company a subaward party is, from what its reports and its recipient
/// profile say. Three sources can name a company: the party's own names, the one other
/// registrant SAM supports as its owner, and the parents the reports name. The party is linked
/// only when every source that names a listed company names the same one, since no rule can
/// tell which of two is right: a namesake carries a listed name beside a different owner, and
/// SAM keeps a former owner after a spin-off.
/// </summary>
internal static class SubcontractPartyResolver
{
    // Raise when the rule changes: every party is decided again from its stored reading.
    internal const int MatchingVersion = 1;

    internal static SubcontractPartyDecision Decide(
        GovernmentSubcontractParty party,
        SubcontractIssuerDirectory directory
    )
    {
        // Without a profile reading nothing says who owns the party, so its own name proves nothing yet.
        if (party.ProfileReadAt == null)
            return SubcontractPartyDecision.None;

        var own = Issuers(Split(party.ProfileNames).Prepend(party.Name), directory);
        var owner = Issuers(Split(party.ParentNames), directory);
        var named = new HashSet<Guid>(own);
        named.UnionWith(owner);
        named.UnionWith(Issuers(Split(party.ReportedParentNames), directory));
        if (named.Count != 1)
            return SubcontractPartyDecision.None;

        var issuer = named.Single();
        // A name alone holds only at home: a company in the United States named exactly as an
        // issuer domiciled abroad is as likely a namesake as its subsidiary.
        if (
            own.Contains(issuer)
            && IsUnitedStates(party.CountryCode)
            && directory.UnitedStatesDomiciled.Contains(issuer)
        )
            return new SubcontractPartyDecision(issuer, GovernmentSubcontractPartyMatch.OwnName);

        // A parent the reports name is evidence against a link, never the source of one.
        return owner.Contains(issuer)
            ? new SubcontractPartyDecision(issuer, GovernmentSubcontractPartyMatch.Parent)
            : SubcontractPartyDecision.None;
    }

    private static HashSet<Guid> Issuers(
        IEnumerable<string> names,
        SubcontractIssuerDirectory directory
    ) =>
        names
            .Select(name => RecipientResolver.Resolve(name, directory.Names))
            .OfType<Guid>()
            .ToHashSet();

    private static string[] Split(string names) =>
        GovernmentContractsImportService.SplitParentNames(names);

    // The reports write the country as "USA"; a few carry the two-letter code.
    private static bool IsUnitedStates(string countryCode) =>
        countryCode?.Trim().ToUpperInvariant() is "USA" or "US";
}
