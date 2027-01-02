using System.Diagnostics;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// The dry run as an operator starts it: a process of its own, which has loaded no assembly but those
/// it reached itself. Inside the test host every repository is loaded, and a service the command
/// forgets to register is found all the same.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingsReplayCommandTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Original = "0001886518-26-000008";
    private const string Amendment = "0001886518-26-000009";

    private readonly string _folder = Directory
        .CreateTempSubdirectory("equibles-insider-replay-")
        .FullName;

    public override Task DisposeAsync()
    {
        Directory.Delete(_folder, recursive: true);
        return base.DisposeAsync();
    }

    [Fact]
    public async Task Command_InAProcessOfItsOwn_ReadsStoredFilingsAndPlansWithoutWriting()
    {
        await StoreWhatTheOldRulesLeft();
        var before = await StoredRows();
        var plan = Path.Combine(_folder, "plan.jsonl");

        var (exitCode, output) = await RunCommand("--plan", plan);

        exitCode.Should().Be(0, output);
        // Only the documents hold the lost trades: one is read from the folder, one from the database.
        output
            .Should()
            .Contain("Unreadable documents: 0;")
            .And.Contain("rows added 6, removed 0;");
        (await InsiderRepairPlan.Load(plan)).Count.Should().Be(1);
        (await StoredRows()).Should().Equal(before, "a dry run writes nothing");
    }

    // The amendment restates one trade, and the old rules dropped the original's other trades with it.
    private async Task StoreWhatTheOldRulesLeft()
    {
        var folder = new FileSystemFileStorageProvider(
            Options.Create(new FileStorageOptions { Enabled = true, RootPath = _folder })
        );
        var cik = RecordedOwnershipFilings.Filing(Original).Cik;
        var issuer = EquityIssuerSeed.Create(Ticker: "T" + cik, Name: "Issuer " + cik, Cik: cik);
        var owner = new InsiderOwner { OwnerCik = "1886518", Name = "Pierce James Andrew" };
        DbContext.AddRange(issuer, owner);

        foreach (
            var (accession, storage) in new (string, IFileStorageProvider)[]
            {
                (Original, folder),
                (Amendment, new DatabaseFileStorageProvider()),
            }
        )
        {
            var rows = RecordedOwnershipFilings.FamilyFiling(accession, owner, issuer.Id).Rows;
            if (accession == Original)
                rows = rows.Where(row => row.TransactionCode == TransactionCode.Holding).ToList();
            foreach (var row in rows)
            {
                row.ParserVersion = InsiderTransaction.CurrentParserVersion - 1;
                row.FiledShares = row.FiledSharesAfter = null;
                row.SupersededAccessionNumber = accession == Amendment ? Original : null;
            }
            DbContext.AddRange(rows);

            var xml = Encoding.UTF8.GetBytes(RecordedOwnershipFilings.Xml(accession));
            var document = new File
            {
                Name = accession,
                Extension = "gz",
                ContentType = "application/gzip",
            };
            await storage.Save(document, GzipCompressor.Compress(xml), FileStorageTiers.Blob);
            DbContext.Add(
                new InsiderFiling
                {
                    AccessionNumber = accession,
                    FilingForm = InsiderOwnershipForm.Form4,
                    Content = document,
                    UncompressedSize = xml.Length,
                    CaptureStatus = InsiderFilingCaptureStatus.Captured,
                }
            );
        }
        await DbContext.SaveChangesAsync();
    }

    // With the transaction that wrote each, so a row saved again with the same values shows too.
    private Task<List<string>> StoredRows() =>
        DbContext
            .Database.SqlQuery<string>(
                $"""
                SELECT row.xmin::text || row::text AS "Value" FROM "InsiderTransaction" row
                UNION ALL SELECT row.xmin::text || row::text FROM "InsiderFiling" row
                UNION ALL SELECT row.xmin::text || row::text FROM "File" row
                ORDER BY 1
                """
            )
            .ToListAsync();

    private async Task<(int ExitCode, string Output)> RunCommand(params string[] arguments)
    {
        var binaries = CommandBinaries();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = binaries,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(binaries, "Equibles.InsiderFilingsReplay.dll"));
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["ConnectionStrings__DefaultConnection"] = Fixture.ConnectionString;
        start.Environment["FileStorage__RootPath"] = _folder;

        using var process = Process.Start(start);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output + await errors);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    // The command's own output folder: this test's holds every assembly of the solution.
    private static string CommandBinaries()
    {
        var target = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = target.Parent;
        var tests = configuration.Parent.Parent.Parent;
        return Path.Combine(
            tests.FullName,
            "Equibles.InsiderFilingsReplay",
            "bin",
            configuration.Name,
            target.Name
        );
    }
}
