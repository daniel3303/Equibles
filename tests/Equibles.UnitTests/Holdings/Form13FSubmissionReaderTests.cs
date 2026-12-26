using System.IO.Compression;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Services;

namespace Equibles.UnitTests.Holdings;

// Real rows from SEC's 01jun2026-31aug2026 13F data set. Filer 1582681 filed an original, an
// addition and a restatement of it; filer 2051980 ticks the cover page's amendment box on its
// originals.
public class Form13FSubmissionReaderTests
{
    private const string DataSet = "01jun2026-31aug2026_form13f.zip";

    private const string Submissions =
        "ACCESSION_NUMBER\tFILING_DATE\tSUBMISSIONTYPE\tCIK\tPERIODOFREPORT\n"
        + "0001582681-26-000010\t24-AUG-2026\t13F-HR/A\t0001582681\t30-JUN-2026\n"
        + "0001582681-26-000009\t17-AUG-2026\t13F-HR/A\t0001582681\t30-JUN-2026\n"
        + "0001582681-26-000008\t03-AUG-2026\t13F-HR\t0001582681\t30-JUN-2026\n"
        + "0001376474-26-000479\t13-JUL-2026\t13F-HR\t0002051980\t30-JUN-2026\n"
        + "0001257165-26-000005\t31-JUL-2026\t13F-NT\t0001257165\t30-JUN-2026\n";

    private const string CoverPages =
        "ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n"
        + "0001582681-26-000010\tY\tRESTATEMENT\n"
        + "0001582681-26-000009\tY\tNEW HOLDINGS\n"
        + "0001582681-26-000008\t\t\n"
        + "0001376474-26-000479\tY\tNEW HOLDINGS\n"
        + "0001257165-26-000005\tN\t\n";

    private static async Task<List<Form13FSubmission>> Read(string submissions, string coverPages)
    {
        using var buffer = new MemoryStream();
        using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (
                var (table, text) in new[]
                {
                    ("SUBMISSION.tsv", submissions),
                    ("COVERPAGE.tsv", coverPages),
                }
            )
            {
                if (text == null)
                    continue;
                using var entry = new StreamWriter(writer.CreateEntry(table).Open());
                entry.Write(text);
            }
        }
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        return await Form13FSubmissionReader.Read(archive, DataSet, new TsvParser());
    }

    [Fact]
    public async Task Read_KeepsEveryHoldingsReportWithItsOwnFilingDate()
    {
        var submissions = await Read(Submissions, CoverPages);

        submissions
            .Select(row =>
                (row.AccessionNumber, row.FilingDate, row.IsAmendment, row.AmendmentType)
            )
            .Should()
            .BeEquivalentTo<(string, DateOnly, bool, Form13FAmendmentType?)>([
                (
                    "0001582681-26-000010",
                    new DateOnly(2026, 8, 24),
                    true,
                    Form13FAmendmentType.Restatement
                ),
                (
                    "0001582681-26-000009",
                    new DateOnly(2026, 8, 17),
                    true,
                    Form13FAmendmentType.NewHoldings
                ),
                ("0001582681-26-000008", new DateOnly(2026, 8, 3), false, null),
                (
                    "0001376474-26-000479",
                    new DateOnly(2026, 7, 13),
                    false,
                    Form13FAmendmentType.NewHoldings
                ),
            ]);
        submissions
            .Should()
            .OnlyContain(row =>
                row.ReportDate == new DateOnly(2026, 6, 30) && row.DataSetFileName == DataSet
            );
        submissions.Select(row => row.FilerCik).Distinct().Should().Equal("1582681", "2051980");
    }

    [Fact]
    public async Task Read_RowWithoutAReadableDateOrFiler_IsLeftOut()
    {
        var submissions = await Read(
            Submissions.Replace("03-AUG-2026", "").Replace("0002051980", ""),
            CoverPages
        );

        submissions
            .Select(row => row.AccessionNumber)
            .Should()
            .BeEquivalentTo("0001582681-26-000010", "0001582681-26-000009");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ArchiveWithoutHoldingsReportsOrCoverPages_IsUnreadable(
        bool missingCoverPages
    )
    {
        var read = () =>
            missingCoverPages
                ? Read(Submissions, null)
                : Read(Submissions.Replace("13F-HR", "13F-XX"), CoverPages);

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public void Create_StatedFilingDatePresent_OverridesSweepFilingDate()
    {
        var submission = Form13FSubmissionReader.Create(
            new Equibles.Holdings.HostedService.Models.SubmissionRow
            {
                AccessionNumber = "0001582681-26-000008",
                Cik = "0001582681",
                FormType = "13F-HR",
                PeriodOfReport = "2026-06-30",
                FilingDate = "2026-08-25",
                StatedFilingDate = "2026-08-03",
            },
            amendmentType: null,
            dataSetFileName: null
        );

        submission.Should().NotBeNull();
        submission.FilingDate.Should().Be(new DateOnly(2026, 8, 3));
        submission.IsAmendment.Should().BeFalse();
    }
}
