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
                    [new("320866106", ShareType.Shares, null)]
                ),
            ]);
    }

    // The importer stores a CUSIP's shares, principal and options as separate positions, and a
    // filer may spell the CUSIP's letters in lower case: the stored-position proof needs each.
    [Fact]
    public async Task FindAffectedFilings_ReportsEachStoredPositionOfAScannedCusip_Once()
    {
        using var archive = Archive(
            "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\n"
                + "0001000001-21-000010\t30303m102\tSH\t\n"
                + "0001000001-21-000010\t30303M102\tSH\t\n"
                + "0001000001-21-000010\t30303M102\tSH\tPut\n"
                + "0001000001-21-000010\t37954Y673\tPRN\t\n"
                + "0001000001-21-000010\t999999999\tSH\t\n",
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
            .BeEquivalentTo<HoldingsCusipArchiveScanner.Position>([
                new("30303M102", ShareType.Shares, null),
                new("30303M102", ShareType.Shares, OptionType.Put),
                new("37954Y673", ShareType.Principal, null),
            ]);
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

    private static ZipArchive Archive(string infoTable, string submissions)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("INFOTABLE.tsv").Open()))
                writer.Write(infoTable);
            using (var writer = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open()))
                writer.Write(submissions);
        }
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }
}
