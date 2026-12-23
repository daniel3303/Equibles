using Equibles.GovernmentContracts.HostedService.Services;
using Equibles.Integrations.GovernmentContracts.Models;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

public class SubcontractSliceTests
{
    [Fact]
    public void Reports_of_one_pair_are_counted_and_the_newest_one_describes_it()
    {
        var slice = SubcontractSlice.Read(
            [
                Report("R2", "PRIME00000A1", "SUB000000B2", new(2025, 3, 1)) with
                {
                    SubcontractorName = "Subcontractor Renamed LLC",
                    Description = "Second order",
                },
                Report("R1", "PRIME00000A1", "SUB000000B2", new(2024, 11, 5)) with
                {
                    Description = "First order",
                },
            ],
            2025
        );

        slice.Reports.Should().Be(2);
        var pair = slice.Pairs.Should().ContainSingle().Which.Value;
        pair.ReportCount.Should().Be(2);
        pair.FirstActionDate.Should().Be(new DateOnly(2024, 11, 5));
        pair.LastActionDate.Should().Be(new DateOnly(2025, 3, 1));
        pair.LatestDescription.Should().Be("Second order");
        slice.Parties["SUB000000B2"].Name.Should().Be("Subcontractor Renamed LLC");
    }

    [Theory]
    // A division subcontracting to its own parent, to a sister under one parent, or to itself.
    [InlineData("PARENT0000P1", "PARENT0000P1", "SISTER0000S1")]
    [InlineData("PARENT0000P1", "PARENT0000P1", "PARENT0000P1")]
    [InlineData("OTHER00000X9", "PRIME00000A1", "SUB000000B2")]
    public void Work_moved_inside_one_SAM_family_is_not_a_subcontract(
        string primeParent,
        string subcontractorParent,
        string subcontractor
    )
    {
        var report = Report("R1", "PRIME00000A1", subcontractor, new(2025, 1, 15)) with
        {
            PrimeParentUei = primeParent,
            SubcontractorParentUei = subcontractorParent,
        };

        var slice = SubcontractSlice.Read([report], 2025);

        slice.Pairs.Should().BeEmpty();
        slice.Parties.Should().BeEmpty();
        slice.Reports.Should().Be(1);
    }

    [Fact]
    public void A_report_outside_the_fiscal_year_or_without_an_entity_id_is_not_counted()
    {
        var slice = SubcontractSlice.Read(
            [
                Report("R1", "PRIME00000A1", "SUB000000B2", new(2025, 10, 1)),
                Report("R2", "PRIME00000A1", null, new(2025, 1, 15)),
                Report("R3", "PRIME00000A1", "SUB000000B2", null),
                Report("R4", "prime00000a1 ", "SUB000000B2", new(2025, 9, 30)),
            ],
            2025
        );

        slice.Pairs.Keys.Should().Equal(("PRIME00000A1", "SUB000000B2"));
        slice.Pairs.Values.Single().ReportCount.Should().Be(1);
    }

    private static UsaSpendingSubawardRow Report(
        string id,
        string prime,
        string subcontractor,
        DateOnly? date
    ) =>
        new(
            id,
            "CONT_AWD_1",
            "Department of Defense (DOD)",
            prime,
            "Prime Contractor Inc",
            null,
            null,
            "USA",
            subcontractor,
            "Subcontractor LLC",
            null,
            null,
            "USA",
            date,
            null
        );
}
