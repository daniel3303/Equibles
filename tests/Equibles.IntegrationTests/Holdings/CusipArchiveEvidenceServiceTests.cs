using System.IO.Compression;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class CusipArchiveEvidenceServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string First = "2023q1_form13f.zip";
    private const string Second = "2023q2_form13f.zip";
    private const string Ninth = "2023q4_form13f.zip";
    private const string Old = "000001100";
    private const string Next = "000009100";
    private const string Later = "000004100";
    private static readonly DateTime Oldest = new(2021, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private Guid _issuerId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        // The archives before the two below name nobody.
        _edgar.DownloadStream(default).ReturnsForAnyArgs(_ => Archive([], []));
        Serve(
            First,
            [
                ("a-1", "0000123", "01-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("a-2", "0000123", "15-FEB-2023", "31-DEC-2022", "13F-HR/A"),
                ("b-1", "0000456", "02-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("c-1", "0000789", "03-FEB-2023", "31-DEC-2022", "13F-HR"),
                ("d-1", "0000789", "03-FEB-2023", "31-MAR-2022", "13F-HR/A"),
                ("e-1", "0000789", "03-FEB-2023", "31-DEC-2021", "13F-HR/A"),
                ("e-2", "0000456", "03-FEB-2023", "31-DEC-2021", "13F-HR/A"),
            ],
            [
                ("a-1", Old, "COM", "", 100),
                ("a-1", Old, "COM", "", 50),
                ("a-2", Old, "COM", "", 170),
                ("b-1", Old, "CALL", "Call", 900),
                ("c-1", Next, "COM NEW", "", 60),
                ("c-1", "OTHER", "COM", "", 5),
                ("d-1", Next, "COM NEW", "", 40),
                ("e-1", Next, "COM NEW", "", 30),
                ("e-2", Old, "COM", "", 20),
            ]
        );
        Serve(
            Second,
            [
                ("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
                ("c-2", "0000789", "03-MAY-2023", "31-DEC-2022", "13F-HR/A"),
            ],
            [
                ("a-3", Old, "COM", "", 10),
                ("a-3", Next, "COM", "", 160),
                ("a-3", Later, "CL B", "", 7),
                ("c-2", Next, "COM NEW", "", 61),
            ]
        );

        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        _issuerId = issuer.Id;
        await using var context = fixture.CreateDbContext();
        context.Add(issuer);
        context.AddRange(
            Processed(First),
            Processed(Second),
            Candidate(Old, new DateOnly(2022, 12, 31), Next)
        );
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Read_StoresEveryFilingOfTheNumberAndTheNextOnesInsideTheWindowOnly()
    {
        (await Read()).Should().Be(false, "no archive is left");

        (await Filings())
            .Select(row => (row.Cusip, row.AccessionNumber, row.FilerCik, row.Shares))
            .Should()
            .BeEquivalentTo([
                (Old, "a-1", "123", 150L),
                (Old, "a-2", "123", 170L),
                (Old, "b-1", "456", (long?)null),
                (Old, "a-3", "123", 10L),
                (Next, "c-1", "789", 60L),
                (Next, "c-2", "789", 61L),
                (Old, "e-2", "456", 20L),
                (Next, "d-1", "789", 40L),
                (Next, "a-3", "123", 160L),
            ]);
        var rows = (await Filings())
            .Where(row => row.AccessionNumber != "a-3")
            .ToDictionary(row => row.AccessionNumber);
        rows["a-1"].IsAmendment.Should().BeFalse();
        rows["a-2"].IsAmendment.Should().BeTrue();
        rows["a-2"].FilingDate.Should().Be(new DateOnly(2023, 2, 15));
        rows["a-2"].ReportDate.Should().Be(new DateOnly(2022, 12, 31));
        rows["b-1"].PositionsRead.Should().BeTrue("the filing is read; it holds options only");
        rows["c-1"].TitleOfClass.Should().Be("COM NEW");
    }

    [Fact]
    public async Task Read_SumsTheFiledValueOverTheRowsOfTheSharesHeldOutright()
    {
        Serve(
            Second,
            [
                ("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
                ("b-3", "0000456", "02-MAY-2023", "31-MAR-2023", "13F-HR"),
            ],
            [
                $"a-3\t{Old}\tCOM\tSH\t\t10\t1200",
                $"a-3\t{Old}\tCOM\tSH\t\t30\t3700",
                $"a-3\t{Old}\tPUT\tSH\tPut\t50\t6000",
                $"a-3\t{Old}\tCALL\tSH\tCall\t70\t8000",
                $"a-3\t{Old}\tNOTE\tPRN\t\t90\t9000",
                $"b-3\t{Old}\tCALL\tSH\tCall\t70\t8000",
                $"b-3\t{Old}\tNOTE\tPRN\t\t90\t9000",
            ]
        );

        await Read();

        (await Filings())
            .Where(row => row.AccessionNumber is "a-3" or "b-3")
            .Select(row => (row.AccessionNumber, row.Shares, row.FiledValue, row.PositionsRead))
            .Should()
            .BeEquivalentTo([("a-3", 40L, 4900L, true), ("b-3", (long?)null, (long?)null, true)]);
    }

    // The archive states a value of 5000 for every row, and a share count that repeats it is odd.
    [Fact]
    public async Task Read_OneNumberOfAFilingIsNotStatedPlainly_LeavesTheOtherRead()
    {
        Serve(
            Second,
            [("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR")],
            [("a-3", Old, "COM", "", 5000), ("a-3", Next, "COM", "", 160)]
        );

        await Read();

        (await Filings())
            .Where(row => row.AccessionNumber == "a-3")
            .Select(row => (row.Cusip, row.PositionsRead))
            .Should()
            .BeEquivalentTo([(Old, false), (Next, true)]);
    }

    [Fact]
    public async Task Read_MoreArchivesThanAPassTakes_GoesOnAndEndsTheNextNumberWithTheWindow()
    {
        // The window of a handover before 31 December 2022 ends on 30 September 2023.
        Serve(
            Ninth,
            [
                ("f-1", "0000789", "04-NOV-2023", "30-SEP-2023", "13F-HR"),
                ("g-1", "0000789", "05-NOV-2023", "31-DEC-2023", "13F-HR"),
            ],
            [("f-1", Next, "COM NEW", "", 70), ("g-1", Next, "COM NEW", "", 80)]
        );
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Processed(Ninth));
            await context.SaveChangesAsync();
        }

        (await Read()).Should().Be(true, "the ninth archive is left");
        (await Read()).Should().Be(false);

        (await Filings()).Should().ContainSingle(row => row.AccessionNumber == "f-1");
        (await Filings()).Should().NotContain(row => row.AccessionNumber == "g-1");
    }

    [Fact]
    public async Task Read_QueuesNoImportAndNoRescan()
    {
        await Read();

        await using var context = fixture.CreateDbContext();
        (await context.Set<HoldingsCusipRescan>().CountAsync()).Should().Be(0);
        (await context.Set<HoldingsImportFailure>().CountAsync()).Should().Be(0);
        (await context.Set<ProcessedDataSet>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Read_SecondRun_DownloadsAndStoresNothing()
    {
        await Read();
        var before = await Filings();
        _edgar.ClearReceivedCalls();

        (await Read()).Should().Be(false);

        (await Filings()).Should().BeEquivalentTo(before);
        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
    }

    [Fact]
    public async Task Read_NewCandidate_ReadsTheArchivesForItAlone()
    {
        await Read();
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(Candidate(Later, new DateOnly(2023, 6, 30)));
            // Would come back if the older number were read again.
            await context
                .Set<CusipArchiveFiling>()
                .Where(row => row.AccessionNumber == "a-1")
                .ExecuteDeleteAsync();
            await context.SaveChangesAsync();
        }

        await Read();

        var rows = await Filings();
        rows.Should().ContainSingle(row => row.Cusip == Later).Which.Shares.Should().Be(7);
        rows.Should().NotContain(row => row.AccessionNumber == "a-1");
    }

    [Fact]
    public async Task Read_ArchiveUnavailable_KeepsTheEarlierOneAndGoesOnFromThere()
    {
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(Second)))
            .Returns<Task<Stream>>(_ => throw new IOException("unavailable"));

        await Read();
        (await Filings()).Should().HaveCount(6);

        Serve(
            Second,
            [("a-3", "0000123", "02-MAY-2023", "31-MAR-2023", "13F-HR")],
            [("a-3", Old, "COM", "", 10)]
        );
        _edgar.ClearReceivedCalls();
        await Read();

        (await Filings()).Should().HaveCount(7);
        await _edgar.ReceivedWithAnyArgs(1).DownloadStream(default);
    }

    [Fact]
    public async Task Read_ProgressCannotBeSaved_LeavesNoneForALaterSave()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(new FailedArchiveProgressSave { At = 1 })
        );

        await Read(context);
        await context.SaveChangesAsync();

        (await Filings()).Should().BeEmpty();
        (await context.Set<CusipArchiveRead>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Read_NoOpenCandidate_AsksForNothing()
    {
        await using (var context = fixture.CreateDbContext())
            await context
                .Set<CusipHandoverCandidate>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsNotCommon, true));

        (await Read()).Should().BeNull();

        await _edgar.DidNotReceiveWithAnyArgs().DownloadStream(default);
    }

    private static ProcessedDataSet Processed(string name) =>
        new() { FileName = name, ParserVersion = ProcessedDataSet.CurrentParserVersion };

    private CusipHandoverCandidate Candidate(
        string cusip,
        DateOnly quarterAfter,
        params string[] compared
    ) =>
        new()
        {
            EquityIssuerId = _issuerId,
            Cusip = cusip,
            Symbol = "CO",
            LastSettledOn = quarterAfter.AddDays(-30),
            QuarterBefore = quarterAfter.AddDays(1).AddMonths(-3).AddDays(-1),
            QuarterAfter = quarterAfter,
            ComparedCusips = [.. compared],
        };

    private void Serve(
        string name,
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        (string Accession, string Cusip, string Title, string PutCall, long Amount)[] positions
    ) =>
        Serve(
            name,
            submissions,
            positions
                .Select(row =>
                    $"{row.Accession}\t{row.Cusip}\t{row.Title}\tSH\t{row.PutCall}\t{row.Amount}\t5000"
                )
                .ToArray()
        );

    private void Serve(
        string name,
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        string[] positions
    ) =>
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(name)))
            .Returns(_ => Archive(submissions, positions));

    private static Stream Archive(
        (string Accession, string Cik, string Filed, string Period, string Type)[] submissions,
        string[] positions
    )
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(
                archive,
                "INFOTABLE.tsv",
                "ACCESSION_NUMBER\tCUSIP\tTITLEOFCLASS\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE",
                positions
            );
            Write(
                archive,
                "SUBMISSION.tsv",
                "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE",
                submissions.Select(row =>
                    $"{row.Accession}\t{row.Cik}\t{row.Filed}\t{row.Period}\t{row.Type}"
                )
            );
        }
        stream.Position = 0;
        return stream;
    }

    private static void Write(
        ZipArchive archive,
        string name,
        string header,
        IEnumerable<string> rows
    )
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(string.Join('\n', rows.Prepend(header)) + "\n");
    }

    private async Task<bool?> Read()
    {
        await using var context = fixture.CreateDbContext();
        return await Read(context);
    }

    private Task<bool?> Read(EquiblesFinancialDbContext context) =>
        new CusipArchiveEvidenceService(
            new CusipHandoverCandidateRepository(context),
            new CusipArchiveReadRepository(context),
            new CusipArchiveFilingRepository(context),
            new ProcessedDataSetRepository(context),
            new HoldingsDataSetClient(_edgar, NullLogger<HoldingsDataSetClient>.Instance),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                NullLogger<ErrorReporter>.Instance
            ),
            NullLogger<CusipArchiveEvidenceService>.Instance
        ).Read(Oldest, CancellationToken.None);

    private async Task<List<CusipArchiveFiling>> Filings()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<CusipArchiveFiling>().AsNoTracking().ToListAsync();
    }
}
