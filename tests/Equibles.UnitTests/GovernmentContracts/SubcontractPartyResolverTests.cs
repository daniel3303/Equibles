using Equibles.GovernmentContracts.Data.Models;
using Equibles.GovernmentContracts.HostedService.Services;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

// A subaward party is linked to a listed company only when every source naming one names the same one.
// The cases are the shapes found reading a whole fiscal year of reports by hand.
public class SubcontractPartyResolverTests
{
    private static readonly Guid Boeing = Guid.NewGuid();
    private static readonly Guid Hp = Guid.NewGuid();
    private static readonly Guid HewlettPackardEnterprise = Guid.NewGuid();
    private static readonly Guid SunPower = Guid.NewGuid();
    private static readonly Guid Ametek = Guid.NewGuid();
    private static readonly Guid BaeSystems = Guid.NewGuid();

    private static readonly SubcontractIssuerDirectory Directory = new(
        new Dictionary<string, Guid>
        {
            [RecipientNameNormalizer.Normalize("Boeing Co")] = Boeing,
            [RecipientNameNormalizer.Normalize("Hp Inc")] = Hp,
            [RecipientNameNormalizer.Normalize("Hewlett Packard Enterprise Co")] =
                HewlettPackardEnterprise,
            [RecipientNameNormalizer.Normalize("SunPower Inc.")] = SunPower,
            [RecipientNameNormalizer.Normalize("Ametek Inc")] = Ametek,
            [RecipientNameNormalizer.Normalize("Bae Systems PLC")] = BaeSystems,
        },
        // BAE Systems is listed in the United States and domiciled in the United Kingdom.
        new HashSet<Guid> { Boeing, Hp, HewlettPackardEnterprise, SunPower, Ametek }
    );

    [Fact]
    public void The_profile_name_links_a_party_whose_reports_spell_the_name_another_way()
    {
        var party = Read(
            new() { Name = "BOEING COMPANY, THE", ProfileNames = "THE BOEING COMPANY" }
        );

        Decide(party).Should().Be(new SubcontractPartyDecision(Boeing, OwnName));
    }

    [Fact]
    public void A_party_without_a_recipient_is_linked_by_the_name_its_reports_give_it()
    {
        Decide(Read(new() { Name = "The Boeing Company" }))
            .Should()
            .Be(new SubcontractPartyDecision(Boeing, OwnName));
    }

    [Fact]
    public void A_party_whose_profile_was_never_read_names_no_company()
    {
        var party = new GovernmentSubcontractParty
        {
            Name = "The Boeing Company",
            CountryCode = "USA",
        };

        Decide(party).Should().Be(SubcontractPartyDecision.None);
    }

    [Fact]
    public void A_subsidiary_is_linked_through_the_owner_its_profile_supports()
    {
        var party = Read(
            new()
            {
                Name = "INSITU, INC.",
                ProfileNames = "INSITU, INC.",
                ParentNames = "THE BOEING COMPANY\nBOEING COMPANY, THE",
            }
        );

        Decide(party).Should().Be(new SubcontractPartyDecision(Boeing, Parent));
    }

    // SAM keeps a former owner after a sale; only the owner's own annual report says it still owns the party.
    [Fact]
    public void An_owner_link_is_the_company_itself_only_where_the_owners_subsidiary_list_names_the_party()
    {
        var insitu = Read(new() { Name = "INSITU, INC.", ParentNames = "THE BOEING COMPANY" });
        var jeppesen = Read(
            new() { Name = "JEPPESEN FOREFLIGHT, INC.", ParentNames = "THE BOEING COMPANY" }
        );
        var directory = Directory with
        {
            SubsidiaryLists = new Dictionary<Guid, SubsidiaryList>
            {
                [Boeing] = new(
                    "| Insitu, Inc. | Washington |\n| Boeing Capital Corporation | Delaware |",
                    new DateOnly(2026, 2, 2)
                ),
            },
        };

        SubcontractPartyResolver
            .Decide(insitu, directory)
            .Should()
            .Be(
                new SubcontractPartyDecision(
                    Boeing,
                    GovernmentSubcontractPartyMatch.ListedSubsidiary
                )
            );
        SubcontractPartyResolver
            .Decide(jeppesen, directory)
            .Should()
            .Be(new SubcontractPartyDecision(Boeing, Parent));
        // Without the owner's list there is nothing to confirm SAM by.
        Decide(insitu).Should().Be(new SubcontractPartyDecision(Boeing, Parent));
    }

    [Fact]
    public void A_listed_name_beside_an_owner_naming_another_listed_company_links_to_neither()
    {
        // SAM keeps the former owner after a spin-off, and no rule says which of the two is stale.
        var party = Read(
            new()
            {
                Name = "HP, INC.",
                ProfileNames = "HP, INC.",
                ParentNames = "HEWLETT PACKARD ENTERPRISE CO",
            }
        );

        Decide(party).Should().Be(SubcontractPartyDecision.None);
    }

    [Fact]
    public void A_parent_the_reports_name_refuses_a_namesake()
    {
        // A cryocooler maker owned by AMETEK carries the name of the listed solar company.
        var party = Read(new() { Name = "SUNPOWER, INC", ReportedParentNames = "AMETEK INC" });

        Decide(party).Should().Be(SubcontractPartyDecision.None);
    }

    [Fact]
    public void A_parent_the_reports_name_never_links_a_party_by_itself()
    {
        var party = Read(
            new() { Name = "CRYOCOOLER WORKS LLC", ReportedParentNames = "AMETEK INC" }
        );

        Decide(party).Should().Be(SubcontractPartyDecision.None);
    }

    [Fact]
    public void A_name_shared_with_a_company_domiciled_abroad_needs_an_owner_naming_it()
    {
        var alone = Read(new() { Name = "BAE SYSTEMS, INC.", ProfileNames = "BAE SYSTEMS, INC." });
        var owned = Read(
            new()
            {
                Name = "BAE SYSTEMS, INC.",
                ProfileNames = "BAE SYSTEMS, INC.",
                ParentNames = "BAE SYSTEMS PLC",
            }
        );

        Decide(alone).Should().Be(SubcontractPartyDecision.None);
        Decide(owned).Should().Be(new SubcontractPartyDecision(BaeSystems, Parent));
    }

    [Fact]
    public void A_party_outside_the_united_states_is_not_linked_by_its_name()
    {
        var party = Read(new() { Name = "The Boeing Company", CountryCode = "CAN" });

        Decide(party).Should().Be(SubcontractPartyDecision.None);
    }

    private const GovernmentSubcontractPartyMatch OwnName = GovernmentSubcontractPartyMatch.OwnName;
    private const GovernmentSubcontractPartyMatch Parent = GovernmentSubcontractPartyMatch.Parent;

    private static SubcontractPartyDecision Decide(GovernmentSubcontractParty party) =>
        SubcontractPartyResolver.Decide(party, Directory);

    // A party in the United States whose profile has been read.
    private static GovernmentSubcontractParty Read(GovernmentSubcontractParty party)
    {
        party.CountryCode ??= "USA";
        party.ProfileReadAt = new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);
        return party;
    }
}
