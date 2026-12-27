using System.IO.Compression;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;

namespace Equibles.UnitTests.Holdings;

public class HoldingsCusipArchiveScannerTests
{
    private static readonly DateOnly Floor = new(2020, 1, 1);

    // 2021q3_form13f.zip: accession 0000765207-21-000059 is a 13F-NT/A whose info table names a
    // CUSIP a rescan asked for. The scan refused the whole archive on it, cycle after cycle.
    [Fact]
    public async Task FindAffectedFilings_NoticeCarryingAMatchedCusip_IsSkippedAndTheReportsAreKept()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n"
                + "0000765207-21-000059\t320866106\n"
                + "0001000001-21-000010\t320866106\n"
                + "0001000002-21-000020\t999999999\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0000765207-21-000059\t0000765207\t13-AUG-2021\t30-JUN-2021\t13F-NT/A\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
                + "0001000002-21-000020\t0001000002\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["320866106"],
            Floor,
            CancellationToken.None
        );

        affected
            .Should()
            .BeEquivalentTo([
                new HoldingsCusipArchiveScanner.Filing(
                    "0001000001-21-000010",
                    "1000001",
                    new DateOnly(2021, 8, 12),
                    new DateOnly(2021, 6, 30),
                    new Dictionary<HoldingsCusipArchiveScanner.Position, long>
                    {
                        [new("320866106", ShareType.Shares, null)] = 0,
                    },
                    PositionsRead: false,
                    Restated: false
                )
                {
                    FiledValues = new Dictionary<HoldingsCusipArchiveScanner.Position, long>
                    {
                        [new("320866106", ShareType.Shares, null)] = 0,
                    },
                    UnreadCusips = new HashSet<string> { "320866106" },
                    // The archive states no kind, quantity or value columns at all.
                    IncompleteSource = true,
                },
            ]);
    }

    [Fact]
    public async Task FindAffectedFilings_MarksAmendmentsAndTakesTheTitleOfTheOutrightShares()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tTITLEOFCLASS\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t30303M102\tCALL\tSH\tCall\t900\t90\n"
                + "0001000001-21-000010\t30303M102\tCOM\tSH\t\t7\t70\n"
                + "0001000001-21-000010\t30303M102\tCL A\tSH\t\t60\t600\n"
                + "0001000002-21-000020\t30303M102\tPUT\tSH\tPut\t60\t600\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
                + "0001000002-21-000020\t0001000002\t13-AUG-2021\t30-JUN-2021\t13F-HR/A\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["30303M102"],
            Floor,
            CancellationToken.None
        );

        affected
            .Select(filing => (filing.IsAmendment, filing.ClassTitles["30303M102"]))
            .Should()
            .Equal((false, "CL A"), (true, "PUT"));
    }

    // The importer stores a CUSIP's shares, principal and options as separate positions, and a
    // replay matches stored rows on the filer's own spelling: the stored-position proof needs each.
    [Fact]
    public async Task FindAffectedFilings_ReportsEachStoredPositionOfAScannedCusip_Once()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t30303m102\tSH\t\t7\t70\n"
                + "0001000001-21-000010\t30303M102\tSH\t\t60\t600\n"
                + "0001000001-21-000010\t30303M102\tSH\t\t40\t400\n"
                + "0001000001-21-000010\t30303M102\tSH\tPut\t5\t50\n"
                // A bond at par files its principal as its value.
                + "0001000001-21-000010\t37954Y673\tPRN\t\t9000\t9000\n"
                + "0001000001-21-000010\t999999999\tSH\t\t1\t10\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "30303M102", "37954Y673" },
            Floor,
            CancellationToken.None
        );

        affected
            .Single()
            .Positions.Should()
            .BeEquivalentTo(
                new Dictionary<HoldingsCusipArchiveScanner.Position, long>
                {
                    [new("30303m102", ShareType.Shares, null)] = 7,
                    [new("30303M102", ShareType.Shares, null)] = 100,
                    [new("30303M102", ShareType.Shares, OptionType.Put)] = 5,
                    [new("37954Y673", ShareType.Principal, null)] = 9000,
                }
            );
        affected.Single().PositionsRead.Should().BeTrue();
    }

    // A row cut short of a kind column, a header naming one twice, a row without a positive
    // quantity or a value, or a share count that repeats the value does not say what the importer
    // stores, so the filing cannot be proven stored.
    [Theory]
    [InlineData(
        "ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\n",
        "\t5000\t100\tSH\n"
    )]
    [InlineData(
        "ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\tPUTCALL\n",
        "\t5000\t100\tSH\t\tPut\n"
    )]
    [InlineData("ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMT\tSSHPRNAMTTYPE\n", "\t5000\t100\tSH\n")]
    [InlineData(
        "ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\n",
        "\t5000\t0\tSH\t\n"
    )]
    [InlineData("ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMTTYPE\tPUTCALL\n", "\t5000\tSH\t\n")]
    [InlineData("ACCESSION_NUMBER\tCUSIP\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\n", "\t100\tSH\t\n")]
    [InlineData(
        "ACCESSION_NUMBER\tCUSIP\tVALUE\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\n",
        "\t100\t100\tSH\t\n"
    )]
    public async Task FindAffectedFilings_RowTheArchiveDoesNotDescribeInFull_IsMarkedUnread(
        string header,
        string rest
    )
    {
        using var archive = Archive(
            header + "0001000001-21-000010\t30303M102" + rest,
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["30303M102"],
            Floor,
            CancellationToken.None
        );

        affected.Single().PositionsRead.Should().BeFalse();
        affected.Single().UnreadCusips.Should().Equal("30303M102");
    }

    [Theory]
    [InlineData("invalid", false, 600L)]
    [InlineData("", false, 600L)]
    [InlineData("0", true, 600L)]
    [InlineData("400", true, 1000L)]
    public async Task FindAffectedFilings_MultipleShareRows_RequiresEachFiledValue(
        string secondValue,
        bool positionsRead,
        long filedValue
    )
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t30303M102\tSH\t\t60\t600\n"
                + $"0001000001-21-000010\t30303M102\tSH\t\t40\t{secondValue}\n"
                + "0001000001-21-000010\t37954Y673\tSH\t\t7\t0\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["30303M102", "37954Y673"],
            Floor,
            CancellationToken.None
        );

        var filing = affected.Should().ContainSingle().Which;
        string[] unreadCusips = positionsRead ? [] : ["30303M102"];
        filing.PositionsRead.Should().Be(positionsRead);
        filing.UnreadCusips.Should().Equal(unreadCusips);
        filing.FiledValues[new("30303M102", ShareType.Shares, null)].Should().Be(filedValue);
        filing.FiledValues[new("37954Y673", ShareType.Shares, null)].Should().Be(0);
    }

    // The importer refuses a 13F row whose period is not a quarter end, so the row never stands
    // for the accession, wherever it is listed.
    [Theory]
    [InlineData("30-JUN-2021", "29-JUN-2021")]
    [InlineData("29-JUN-2021", "30-JUN-2021")]
    public async Task FindAffectedFilings_OffQuarterRowSharingAReportsAccession_KeepsTheReport(
        string first,
        string second
    )
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n0001000001-21-000010\t30303M102\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + $"0001000001-21-000010\t0001000001\t12-AUG-2021\t{first}\t13F-HR\n"
                + $"0001000001-21-000010\t0001000001\t12-AUG-2021\t{second}\t13F-HR\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["30303M102"],
            Floor,
            CancellationToken.None
        );

        affected.Single().ReportDate.Should().Be(new DateOnly(2021, 6, 30));
    }

    // The importer keeps the report whichever side of the notice it is listed on.
    [Theory]
    [InlineData("13F-NT", "13F-HR")]
    [InlineData("13F-HR", "13F-NT")]
    public async Task FindAffectedFilings_NoticeSharingAReportsAccession_KeepsTheReport(
        string first,
        string second
    )
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n0001000001-21-000010\t30303M102\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + $"0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t{first}\n"
                + $"0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t{second}\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["30303M102"],
            Floor,
            CancellationToken.None
        );

        affected.Single().AccessionNumber.Should().Be("0001000001-21-000010");
    }

    // Without a form type the scan cannot tell a report from a notice, and skipping the row
    // would let the archive count as scanned.
    [Fact]
    public async Task FindAffectedFilings_MatchedSubmissionWithoutAFormType_RefusesTheArchive()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n0001000001-21-000010\t320866106\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t\n"
        );

        var scan = () =>
            HoldingsCusipArchiveScanner.FindAffectedFilings(
                archive,
                ["320866106"],
                Floor,
                CancellationToken.None
            );

        await scan.Should().ThrowAsync<InvalidDataException>();
    }

    // A notice states no report period the importer reads, so its blank dates must not be
    // judged as an incomplete report.
    [Fact]
    public async Task FindAffectedFilings_NoticeWithBlankDates_IsSkipped()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n0000765207-21-000059\t320866106\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0000765207-21-000059\t0000765207\t\t\t13F-NT\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["320866106"],
            Floor,
            CancellationToken.None
        );

        affected.Should().BeEmpty();
    }

    [Fact]
    public async Task FindAffectedFilings_MatchedAccessionAbsentFromSubmissions_StillRefusesTheArchive()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\n0001000001-21-000010\t320866106\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0000765207-21-000059\t0000765207\t13-AUG-2021\t30-JUN-2021\t13F-NT/A\n"
        );

        var scan = () =>
            HoldingsCusipArchiveScanner.FindAffectedFilings(
                archive,
                ["320866106"],
                Floor,
                CancellationToken.None
            );

        await scan.Should().ThrowAsync<InvalidDataException>();
    }

    // An import drops an original its filer restated in the same archive, and a replay of it ends
    // on the restatement's delete of the quarter. Only that pair agrees on both paths: an addition
    // replaces nothing, a later original deletes nothing on a replay, and a cover page without a
    // type, for another quarter, or filed before the original proves no replacement.
    [Theory]
    [InlineData("13F-HR/A", "14-AUG-2021", "30-JUN-2021", "Y\tRESTATEMENT", true)]
    [InlineData("13F-HR/A", "14-AUG-2021", "30-JUN-2021", "Y\trestatement", true)]
    [InlineData("13F-HR/A", "14-AUG-2021", "30-JUN-2021", "Y\tNEW HOLDINGS", false)]
    [InlineData("13F-HR/A", "14-AUG-2021", "30-JUN-2021", "Y\t", false)]
    [InlineData("13F-HR", "14-AUG-2021", "30-JUN-2021", "N\t", false)]
    [InlineData("13F-HR/A", "14-AUG-2021", "31-MAR-2021", "Y\tRESTATEMENT", false)]
    [InlineData("13F-HR/A", "10-AUG-2021", "30-JUN-2021", "Y\tRESTATEMENT", false)]
    [InlineData("13F-HR/A", "14-AUG-2021", "30-JUN-2021", null, false)]
    public async Task FindAffectedFilings_OriginalWithALaterFilingOfItsFiler_IsRestatedOnlyByARestatementOfItsQuarter(
        string laterForm,
        string laterFiled,
        string laterPeriod,
        string laterCover,
        bool restated
    )
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t320866106\tSH\t\t7\t70\n"
                + "0001000001-21-000030\t320866106\tSH\t\t9\t90\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
                + $"0001000001-21-000030\t0001000001\t{laterFiled}\t{laterPeriod}\t{laterForm}\n",
            laterCover == null
                ? null
                : "ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n"
                    + "0001000001-21-000010\tN\t\n"
                    + $"0001000001-21-000030\t{laterCover}\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["320866106"],
            Floor,
            CancellationToken.None
        );

        affected
            .ToDictionary(filing => filing.AccessionNumber, filing => filing.Restated)
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, bool>
                {
                    ["0001000001-21-000010"] = restated,
                    ["0001000001-21-000030"] = false,
                }
            );
    }

    // The restatement must be the base of the book, as the import picks it: a later original
    // deletes nothing on a replay, so the import and a replay then disagree about the quarter. An
    // amendment that only adds holdings leaves the restatement as the base. A filing without a
    // readable date cannot be placed before or after the restatement, so nothing is marked.
    [Theory]
    [InlineData("13F-HR", "N\t", "16-AUG-2021", false)]
    [InlineData("13F-HR/A", "Y\tNEW HOLDINGS", "16-AUG-2021", true)]
    [InlineData("13F-HR", "N\t", "unknown", false)]
    [InlineData("13F-HR/A", "Y\tNEW HOLDINGS", "unknown", false)]
    public async Task FindAffectedFilings_FilingAfterTheRestatement_KeepsTheOriginalRestatedOnlyWhenItAddsHoldings(
        string lastForm,
        string lastCover,
        string lastFiled,
        bool restated
    )
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t320866106\tSH\t\t7\t70\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
                + "0001000001-21-000030\t0001000001\t14-AUG-2021\t30-JUN-2021\t13F-HR/A\n"
                + $"0001000001-21-000050\t0001000001\t{lastFiled}\t30-JUN-2021\t{lastForm}\n",
            "ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n"
                + "0001000001-21-000010\tN\t\n"
                + "0001000001-21-000030\tY\tRESTATEMENT\n"
                + $"0001000001-21-000050\t{lastCover}\n"
        );

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["320866106"],
            Floor,
            CancellationToken.None
        );

        affected.Should().ContainSingle().Which.Restated.Should().Be(restated);
    }

    // Cover pages that cannot be read prove no restatement: the filings are still found, and
    // queued as if nothing replaced them.
    [Fact]
    public async Task FindAffectedFilings_UnreadableCoverPages_MarkNothingRestated()
    {
        var bytes = ArchiveBytes(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                + "0001000001-21-000010\t320866106\tSH\t\t7\t70\n",
            "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                + "0001000001-21-000010\t0001000001\t12-AUG-2021\t30-JUN-2021\t13F-HR\n"
                + "0001000001-21-000030\t0001000001\t14-AUG-2021\t30-JUN-2021\t13F-HR/A\n",
            "ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n"
                + "0001000001-21-000010\tN\t\n"
                + "0001000001-21-000030\tY\tRESTATEMENT\n"
        );
        // An invalid block type in the first byte of the cover pages' compressed data.
        var name = bytes.AsSpan().IndexOf("COVERPAGE.tsv"u8);
        bytes[name + 13 + BitConverter.ToUInt16(bytes, name - 2)] = 0xFF;
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var read = () => new StreamReader(archive.GetEntry("COVERPAGE.tsv").Open()).ReadToEnd();
        read.Should().Throw<InvalidDataException>();

        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            ["320866106"],
            Floor,
            CancellationToken.None
        );

        affected.Should().ContainSingle().Which.Restated.Should().BeFalse();
    }

    private static ZipArchive Archive(
        string infoTable,
        string submissions,
        string coverPages = null
    ) =>
        new(
            new MemoryStream(ArchiveBytes(infoTable, submissions, coverPages)),
            ZipArchiveMode.Read
        );

    private static byte[] ArchiveBytes(string infoTable, string submissions, string coverPages)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("INFOTABLE.tsv").Open()))
                writer.Write(infoTable);
            using (var writer = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open()))
                writer.Write(submissions);
            if (coverPages != null)
            {
                using var writer = new StreamWriter(archive.CreateEntry("COVERPAGE.tsv").Open());
                writer.Write(coverPages);
            }
        }
        return stream.ToArray();
    }
}
