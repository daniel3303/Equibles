using System.IO.Compression;
using System.Text;
using Equibles.Integrations.GovernmentContracts;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

// Read against a recorded download: the Treasury's contract subaward reports of 15 October 2024.
public class UsaSpendingSubawardFileTests
{
    [Fact]
    public void Read_maps_every_report_of_the_recorded_download()
    {
        using var archive = File.OpenRead(Fixture);

        var rows = UsaSpendingSubawardFile.Read(archive).ToList();

        rows.Should().HaveCount(4);
        rows.Should().OnlyContain(row => row.ActionDate == new DateOnly(2024, 10, 15));
        var staffing = rows.Single(row => row.SubcontractorName == "KFORCE INC.");
        staffing.ReportId.Should().Be("A0CFBDDA-FCB8-11EF-8E2A-E7034F2D18CD");
        staffing.PrimeAwardKey.Should().Be("CONT_AWD_2032H520F00200_2050_47QTCK18D0004_4732");
        staffing.AwardingAgency.Should().Be("Department of the Treasury (TREAS)");
        staffing.PrimeUei.Should().Be("JCBMLGPE6Z71");
        staffing.PrimeName.Should().Be("BOOZ ALLEN HAMILTON INC.");
        staffing.PrimeParentUei.Should().Be("MBPHTU7Y9S65");
        staffing.PrimeParentName.Should().Be("BOOZ ALLEN HAMILTON INC");
        staffing.PrimeCountryCode.Should().Be("USA");
        staffing.SubcontractorUei.Should().Be("D63QRUCLRHY9");
        staffing.SubcontractorParentUei.Should().Be("D63QRUCLRHY9");
        staffing.SubcontractorCountryCode.Should().Be("USA");
        staffing.Description.Should().Be("COMMERCIAL STAFFING SERVICES.");
        // A subcontractor with no registered parent leaves both parent fields empty.
        rows.First(row => row.SubcontractorUei == "X15SET3R5ER3")
            .SubcontractorParentName.Should()
            .BeNull();
    }

    [Fact]
    public void Read_keeps_a_description_that_runs_over_several_lines_as_one_report()
    {
        using var archive = File.OpenRead(Fixture);

        var description = UsaSpendingSubawardFile
            .Read(archive)
            .Single(row => row.SubcontractorName == "COFORMA LLC")
            .Description;

        description.Should().Contain("\n");
        description.Should().StartWith("SUBCONTRACTOR SHALL PROVIDE QUALIFIED PERSONNEL");
    }

    [Fact]
    public void Read_skips_the_prime_award_file_a_wider_download_carries()
    {
        using var archive = Archive(
            ("Contracts_PrimeAwardSummaries_2026-11-27_H19M27S06_1.csv", "award_id\nX\n"),
            (
                "Contracts_Subawards_2026-11-27_H20M01S47_1.csv",
                Header + "\nR1,K,A,P1,Prime,,,USA,S1,Sub,,,USA,2024-10-15,Work\n"
            )
        );

        UsaSpendingSubawardFile
            .Read(archive)
            .Should()
            .ContainSingle()
            .Which.ReportId.Should()
            .Be("R1");
    }

    [Fact]
    public void Read_refuses_an_archive_without_a_subaward_file()
    {
        using var archive = Archive(("Contracts_PrimeAwardSummaries_1.csv", "award_id\nX\n"));

        var read = () => UsaSpendingSubawardFile.Read(archive).ToList();

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Read_refuses_a_file_whose_header_lost_a_column_the_import_reads()
    {
        using var archive = Archive(
            (
                "All_Contracts_Subawards_1.csv",
                Header.Replace("subawardee_uei", "subawardee_unique_id") + "\n"
            )
        );

        var read = () => UsaSpendingSubawardFile.Read(archive).ToList();

        read.Should().Throw<InvalidDataException>().WithMessage("*subawardee_uei*");
    }

    private const string Header =
        "subaward_sam_report_id,prime_award_unique_key,prime_award_awarding_agency_name,prime_awardee_uei,prime_awardee_name,"
        + "prime_awardee_parent_uei,prime_awardee_parent_name,prime_awardee_country_code,subawardee_uei,subawardee_name,"
        + "subawardee_parent_uei,subawardee_parent_name,subawardee_country_code,subaward_action_date,subaward_description";

    private static string Fixture =>
        Path.Combine(
            AppContext.BaseDirectory,
            "GovernmentContracts",
            "Fixtures",
            "usaspending-subawards-treasury-2024-10-15.zip"
        );

    private static MemoryStream Archive(params (string Name, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        stream.Position = 0;
        return stream;
    }
}
