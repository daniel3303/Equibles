using Equibles.GovernmentContracts.HostedService.Services;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

// The rule measured on 189 owners' lists: a party's reported name, or that name without its legal
// form when six characters or more remain, as whole words of the list.
public class SubsidiaryListTests
{
    private static readonly SubsidiaryList Hexcel = new(
        "| Subsidiary | Jurisdiction |\n| --- | --- |\n| Hexcel Pottsville Corporation | Delaware |\n"
            + "| Lucix Corporation | California |\n| Ellis and Watts Global Industries, Inc. | Ohio |\n"
            + "| Sea-Bird Electronics, Inc. | Washington |",
        new DateOnly(2026, 2, 5)
    );

    [Fact]
    public void A_party_is_listed_by_its_reported_name_whatever_the_case_and_punctuation()
    {
        Hexcel.Lists("SEA-BIRD ELECTRONICS, INC").Should().BeTrue();
        Hexcel.Lists("ELLIS & WATTS GLOBAL INDUSTRIES, INC").Should().BeTrue();
    }

    [Fact]
    public void A_party_is_listed_by_its_name_without_the_legal_form_the_list_spells_otherwise()
    {
        Hexcel.Lists("HEXCEL POTTSVILLE CORP").Should().BeTrue();
    }

    [Fact]
    public void A_bare_name_shorter_than_six_characters_is_too_common_to_list_a_party()
    {
        Hexcel.Lists("LUCIX CORP").Should().BeFalse();
    }

    [Fact]
    public void A_name_inside_a_longer_word_is_not_listed()
    {
        Hexcel.Lists("SEA BIRD ELECTRO").Should().BeFalse();
        Hexcel.Lists("").Should().BeFalse();
    }
}
