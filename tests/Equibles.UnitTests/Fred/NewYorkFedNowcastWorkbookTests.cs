using System.IO.Compression;
using System.Xml.Linq;
using Equibles.Fred.HostedService.NewYorkFed;

namespace Equibles.UnitTests.Fred;

public sealed class NewYorkFedNowcastWorkbookTests
{
    [Fact]
    public void Read_RecordedWorkbook_ReturnsPublishedVintagesFromTheRelaunch()
    {
        using var file = File.OpenRead(Fixture());
        var vintages = NewYorkFedNowcastWorkbook.Read(file);

        vintages.Min(v => v.ForecastDate).Should().Be(new DateOnly(2023, 9, 8));
        vintages
            .Should()
            .Contain(v =>
                v.ForecastDate == new DateOnly(2023, 9, 8)
                && v.TargetQuarter == new DateOnly(2023, 7, 1)
                && v.Value == 2.25m
            );
        var latest = vintages.Where(v => v.ForecastDate == new DateOnly(2027, 1, 1)).ToList();
        latest
            .Select(v => (v.TargetQuarter, v.Value))
            .Should()
            .Equal((new DateOnly(2026, 10, 1), 2.95m), (new DateOnly(2027, 1, 1), 2.82m));
        latest.Select(v => v.EvidenceFingerprint).Distinct().Should().ContainSingle();
    }

    [Theory]
    [InlineData("x", "non-numeric")]
    [InlineData("-42.5", null)]
    public void Read_LatestCell_RefusesTextAndAcceptsLargeNumericGrowth(string value, string error)
    {
        using var workbook = new MemoryStream();
        workbook.Write(File.ReadAllBytes(Fixture()));
        using (var zip = new ZipArchive(workbook, ZipArchiveMode.Update, leaveOpen: true))
        {
            var sheet = zip.GetEntry("xl/worksheets/sheet2.xml");
            XDocument document;
            using (var input = sheet.Open())
                document = XDocument.Load(input);
            var ns = document.Root.Name.Namespace;
            var cell = document
                .Descendants(ns + "c")
                .Single(element => (string)element.Attribute("r") == "R220");
            if (error != null)
                cell.SetAttributeValue("t", "str");
            cell.Element(ns + "v").Value = value;
            sheet.Delete();
            using var output = zip.CreateEntry("xl/worksheets/sheet2.xml").Open();
            document.Save(output);
        }
        workbook.Position = 0;

        if (error != null)
        {
            var read = () => NewYorkFedNowcastWorkbook.Read(workbook);
            read.Should().Throw<InvalidDataException>().WithMessage("*non-numeric forecast*");
        }
        else
        {
            NewYorkFedNowcastWorkbook
                .Read(workbook)
                .Should()
                .Contain(v =>
                    v.ForecastDate == new DateOnly(2027, 1, 1)
                    && v.TargetQuarter == new DateOnly(2027, 1, 1)
                    && v.Value == -42.5m
                );
        }
    }

    private static string Fixture() =>
        Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", "ny-fed-staff-nowcast.xlsx");
}
