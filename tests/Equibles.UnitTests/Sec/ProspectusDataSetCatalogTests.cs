using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// SEC's prospectus data set catalogue: months, quarters and years with the days they cover, a month
/// before the quarter that absorbs it, and refusals for an ambiguous period or a foreign link.
/// </summary>
public class ProspectusDataSetCatalogTests
{
    private const string Folder =
        "/files/dera/data/mutual-fund-prospectus-risk/return-summary-data-sets/";

    [Fact]
    public void Parse_ListsMonthsQuartersAndYears_WithTheDaysTheyCover()
    {
        var html = Links(
            "2026-11_rr1.zip",
            "2026q4_rr1.zip",
            "2026-12_rr1.zip",
            "2024_rr1.zip",
            "2025q1_rr1_0.zip"
        );

        var dataSets = ProspectusDataSetCatalog.Parse(html);

        dataSets
            .Select(d => (d.FileName, d.PeriodStart, d.PeriodEnd))
            .Should()
            .Equal(
                ("2024_rr1.zip", new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)),
                ("2025q1_rr1_0.zip", new DateOnly(2025, 1, 1), new DateOnly(2025, 3, 31)),
                ("2026-11_rr1.zip", new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)),
                ("2026-12_rr1.zip", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)),
                ("2026q4_rr1.zip", new DateOnly(2026, 10, 1), new DateOnly(2026, 12, 31))
            );
        dataSets[0].Url.Should().Be("https://www.sec.gov" + Folder + "2024_rr1.zip");
    }

    [Fact]
    public void Parse_TwoArchivesForOnePeriod_IsRefused()
    {
        var act = () => ProspectusDataSetCatalog.Parse(Links("2025q1_rr1.zip", "2025q1_rr1_0.zip"));

        act.Should().Throw<InvalidDataException>().WithMessage("*two archives*");
    }

    [Fact]
    public void Parse_ArchiveOnAnotherHost_IsRefused()
    {
        var act = () =>
            ProspectusDataSetCatalog.Parse(
                $"<a href=\"https://example.com{Folder}2026q3_rr1.zip\">2026 Q3</a>"
            );

        act.Should().Throw<InvalidDataException>().WithMessage("*official*");
    }

    [Fact]
    public void Parse_NoArchives_IsRefused()
    {
        var act = () => ProspectusDataSetCatalog.Parse("<a href='/files/x.zip'>x</a>");

        act.Should().Throw<InvalidDataException>().WithMessage("*no data sets*");
    }

    private static string Links(params string[] files) =>
        string.Concat(files.Select(file => $"<a href=\"{Folder}{file}\">{file}</a>"));
}
