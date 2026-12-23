using System.IO.Compression;
using System.Net;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class Form13FSubmissionSyncServiceTests : ParadeDbMcpTestBase
{
    private const string Header =
        "ACCESSION_NUMBER\tFILING_DATE\tSUBMISSIONTYPE\tCIK\tPERIODOFREPORT\n";

    // Real rows of filer 1582681 in SEC's 01jun2026-31aug2026 data set.
    private const string Original = "0001582681-26-000008";
    private const string Restatement = "0001582681-26-000010";
    private const string Book =
        Original
        + "\t03-AUG-2026\t13F-HR\t0001582681\t30-JUN-2026\n"
        + "0001582681-26-000009\t17-AUG-2026\t13F-HR/A\t0001582681\t30-JUN-2026\n"
        + Restatement
        + "\t24-AUG-2026\t13F-HR/A\t0001582681\t30-JUN-2026\n";

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly List<string> _requested = [];

    public Form13FSubmissionSyncServiceTests(ParadeDbFixture fixture)
        : base(fixture)
    {
        AnswerEverythingWith(HttpStatusCode.NotFound);
        // The catalog lists another archive, so an unserved one reads as not published yet.
        _edgar
            .DownloadStream(HoldingsDataSetClient.CatalogUrl)
            .Returns(_ => new MemoryStream(
                """<a href="/files/structureddata/data/form-13f-data-sets/2013q2_form13f.zip">2013 Q2</a>"""u8.ToArray()
            ));
    }

    [Fact]
    public async Task SyncMissing_RestatedBook_RestoresItsOriginalFilingDate()
    {
        // What the import leaves of the book: the restatement's rollup alone.
        await StoreBook(new DateOnly(2026, 6, 30), new DateOnly(2026, 8, 24), Restatement);
        Serve("01jun2026-31aug2026_form13f.zip", Book);

        (await Sync()).Should().Be(1);

        await using var verify = Fixture.CreateDbContext();
        var original = await verify
            .Set<Form13FSubmission>()
            .Where(row =>
                row.FilerCik == "1582681"
                && row.ReportDate == new DateOnly(2026, 6, 30)
                && !row.IsAmendment
            )
            .MinAsync(row => row.FilingDate);
        original.Should().Be(new DateOnly(2026, 8, 3));
        (await verify.Set<Form13FSubmission>().CountAsync()).Should().Be(3);
        // The stored book itself is untouched.
        (await verify.Set<InstitutionalFiling>().SingleAsync())
            .AccessionNumber.Should()
            .Be(Restatement);
    }

    [Fact]
    public async Task SyncMissing_ReachesBackToTheOldestStoredBookNewestFirstAndOnlyOnce()
    {
        await StoreBook(new DateOnly(2023, 9, 30), new DateOnly(2023, 11, 14), "0000000001-23-1");
        // A beneficial-ownership filing older than every 13F book widens nothing.
        await StoreBook(
            new DateOnly(2015, 3, 3),
            new DateOnly(2015, 3, 9),
            "0000000001-15-1",
            FilingType.Schedule13G
        );
        string[] served =
        [
            "2023q3_form13f.zip",
            "2023q4_form13f.zip",
            "01jan2024-29feb2024_form13f.zip",
        ];
        foreach (var (index, fileName) in served.Index())
            Serve(
                fileName,
                $"0000000001-23-10{index}\t14-NOV-2023\t13F-HR\t0000000001\t30-SEP-2023\n"
            );

        (await Sync()).Should().Be(3);

        var requested = _requested.ToList();
        requested.Should().NotContain(name => name.StartsWith("2015") || name.StartsWith("2023q2"));
        requested.TakeLast(3).Should().Equal(served.Reverse());
        requested.Count.Should().BeGreaterThan(3);
        _requested.Clear();
        (await Sync()).Should().Be(0);
        _requested.Should().NotContain(name => served.Contains(name));
    }

    [Fact]
    public async Task SyncMissing_FilingTheImportRecorded_IsConfirmedByItsDataSet()
    {
        await StoreBook(new DateOnly(2026, 6, 30), new DateOnly(2026, 8, 3), Original);
        DbContext.Add(
            new Form13FSubmission
            {
                AccessionNumber = Original,
                FilerCik = "1582681",
                ReportDate = new DateOnly(2026, 6, 30),
                FilingDate = new DateOnly(2026, 8, 4),
            }
        );
        await DbContext.SaveChangesAsync();
        Serve("01jun2026-31aug2026_form13f.zip", Book);

        (await Sync()).Should().Be(1);

        await using var verify = Fixture.CreateDbContext();
        var row = await verify
            .Set<Form13FSubmission>()
            .SingleAsync(submission => submission.AccessionNumber == Original);
        row.FilingDate.Should().Be(new DateOnly(2026, 8, 3));
        row.DataSetFileName.Should().Be("01jun2026-31aug2026_form13f.zip");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task SyncMissing_SecRefuses_AsksForNoFurtherDataSet(HttpStatusCode refusal)
    {
        await StoreBook(new DateOnly(2023, 9, 30), new DateOnly(2023, 11, 14), "0000000001-23-1");
        AnswerEverythingWith(refusal);

        (await Sync()).Should().Be(0);

        _requested.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncMissing_UnreadableDataSet_StoresNothingAndIsReadAgain()
    {
        await StoreBook(new DateOnly(2026, 6, 30), new DateOnly(2026, 8, 24), Restatement);
        Serve("01jun2026-31aug2026_form13f.zip", Book.Replace("13F-HR", "13F-NT"));
        (await Sync()).Should().Be(0);

        Serve("01jun2026-31aug2026_form13f.zip", Book);
        (await Sync()).Should().Be(1);
    }

    [Fact]
    public async Task SyncMissing_NoStored13FBook_DownloadsNothing()
    {
        (await Sync()).Should().Be(0);

        await _edgar.DidNotReceive().DownloadStream(Arg.Any<string>());
    }

    private async Task StoreBook(
        DateOnly reportDate,
        DateOnly filingDate,
        string accession,
        FilingType filingType = FilingType.Form13F
    )
    {
        DbContext.Add(
            new InstitutionalFiling
            {
                AccessionNumber = accession,
                InstitutionalHolder = new InstitutionalHolder
                {
                    Cik = Guid.NewGuid().ToString("N")[..10],
                    Name = accession,
                },
                ReportDate = reportDate,
                FilingDate = filingDate,
                IsAmendment = accession == Restatement,
                FilingType = filingType,
                PositionCount = 1,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private void AnswerEverythingWith(HttpStatusCode status) =>
        _edgar
            .DownloadStream(Arg.Any<string>())
            .Returns<Stream>(call =>
            {
                _requested.Add(Path.GetFileName(call.Arg<string>()));
                throw new HttpRequestException("refused", null, status);
            });

    private void Serve(string fileName, string submissions)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (
                var submissionTable = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open())
            )
                submissionTable.Write(Header + submissions);
            using var coverPages = new StreamWriter(archive.CreateEntry("COVERPAGE.tsv").Open());
            coverPages.Write("ACCESSION_NUMBER\tISAMENDMENT\tAMENDMENTTYPE\n");
        }

        var bytes = buffer.ToArray();
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith("/" + fileName)))
            .Returns(_ =>
            {
                _requested.Add(fileName);
                return new MemoryStream(bytes);
            });
    }

    private async Task<int> Sync() =>
        await new Form13FSubmissionSyncService(
            Fixture.CreateDbContext(),
            new HoldingsDataSetClient(_edgar, NullLogger<HoldingsDataSetClient>()),
            new TsvParser(),
            NullLogger<Form13FSubmissionSyncService>()
        ).SyncMissing(100, TimeSpan.Zero, CancellationToken.None);
}
