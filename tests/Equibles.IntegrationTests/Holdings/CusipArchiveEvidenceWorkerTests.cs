using System.IO.Compression;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class CusipArchiveEvidenceWorkerTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Cusip = "000001100";
    private static readonly DateTime Oldest = new(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly FirstEnd = new(2023, 3, 31);
    private static readonly DateOnly SecondEnd = new(2023, 6, 30);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly FailedArchiveProgressSave _failure = new();

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        Serve("2023q1_form13f.zip", "a-1", "31-MAR-2023", "31-MAR-2023");
        Serve("2023q2_form13f.zip", "a-2", "02-MAY-2023", "31-MAR-2023");
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        await using var context = fixture.CreateDbContext();
        context.Add(issuer);
        context.AddRange(
            new ProcessedDataSet
            {
                FileName = "2023q2_form13f.zip",
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new CusipHandoverCandidate
            {
                EquityIssuerId = issuer.Id,
                Cusip = Cusip,
                Symbol = "CO",
                LastSettledOn = new(2022, 11, 10),
                QuarterBefore = new(2022, 9, 30),
                QuarterAfter = new(2022, 12, 31),
                ComparedCusips = ["000009100"],
            }
        );
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // The progress of a number is a new row at its first archive and a changed one from the second on.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DoWork_ArchiveIsRolledBack_ReadsItAgainInTheNextCycle(int failingSave)
    {
        _failure.At = failingSave;

        await RunCycle();

        var stored = failingSave == 1 ? [] : new[] { ("a-1", FirstEnd) };
        (await Filings()).Should().BeEquivalentTo(stored.Select(row => row.Item1));
        (await ReadDays()).Should().BeEquivalentTo(stored.Select(row => row.Item2));

        await RunCycle();

        (await Filings()).Should().BeEquivalentTo("a-1", "a-2");
        (await ReadDays()).Should().OnlyContain(day => day == SecondEnd).And.NotBeEmpty();
    }

    private async Task RunCycle()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ =>
            fixture.CreateDbContext(options => options.AddInterceptors(_failure))
        );
        services.AddScoped<CusipHandoverCandidateRepository>();
        services.AddScoped<CusipArchiveReadRepository>();
        services.AddScoped<CusipArchiveFilingRepository>();
        services.AddScoped<CusipHolderContinuityRepository>();
        services.AddScoped<ProcessedDataSetRepository>();
        services.AddScoped<CusipArchiveEvidenceService>();
        services.AddScoped<CusipHolderContinuityService>();
        services.AddScoped<LateCusipQuarterService>();
        services.AddScoped<LateCusipQuarterRepository>();
        services.AddScoped<LateCusipSeriesReader>();
        services.AddScoped<LateCusipSeriesRepository>();
        services.AddScoped<CusipHandoverVerdictRepository>();
        services.AddScoped<FailToDeliverCusipSpanRepository>();
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<StockSplitRepository>();
        services.AddSingleton<LateCusipPassMemory>();
        // No alias is watched here, so the pass over late positions ends before it reads a source.
        services.AddScoped(provider => new LatePositionService(
            provider.GetRequiredService<EquiblesFinancialDbContext>(),
            importer: null,
            archives: null,
            realtime: null,
            signal: null,
            NullLogger<LatePositionService>.Instance
        ));
        services.AddSingleton(
            new HoldingsDataSetClient(_edgar, NullLogger<HoldingsDataSetClient>.Instance)
        );
        services.AddSingleton(
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                NullLogger<ErrorReporter>.Instance
            )
        );
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        await using var provider = services.BuildServiceProvider();
        await new Cycle(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ErrorReporter>()
        ).Run();
    }

    private async Task<List<string>> Filings()
    {
        await using var context = fixture.CreateDbContext();
        return await context
            .Set<CusipArchiveFiling>()
            .Select(row => row.AccessionNumber)
            .ToListAsync();
    }

    // The days the candidate itself was read through.
    private async Task<List<DateOnly>> ReadDays()
    {
        await using var context = fixture.CreateDbContext();
        return await context
            .Set<CusipArchiveRead>()
            .Where(row => row.Cusip == Cusip)
            .Select(row => row.ReadThrough)
            .ToListAsync();
    }

    private void Serve(string name, string accession, string filed, string period) =>
        _edgar
            .DownloadStream(Arg.Is<string>(url => url.EndsWith(name)))
            .Returns(_ =>
            {
                var stream = new MemoryStream();
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    Write(
                        archive,
                        "INFOTABLE.tsv",
                        "ACCESSION_NUMBER\tCUSIP\tTITLEOFCLASS\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE",
                        $"{accession}\t{Cusip}\tCOM\tSH\t\t100\t5000"
                    );
                    Write(
                        archive,
                        "SUBMISSION.tsv",
                        "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE",
                        $"{accession}\t0000123\t{filed}\t{period}\t13F-HR"
                    );
                }
                stream.Position = 0;
                return stream;
            });

    private static void Write(ZipArchive archive, string name, string header, string row)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write($"{header}\n{row}\n");
    }

    private sealed class Cycle(IServiceScopeFactory scopes, ErrorReporter errors)
        : CusipArchiveEvidenceWorker(
            NullLogger<CusipArchiveEvidenceWorker>.Instance,
            scopes,
            errors,
            Options.Create(new WorkerOptions { MinSyncDate = Oldest }),
            new ConfigurationBuilder().Build()
        )
    {
        public Task Run() => DoWork(CancellationToken.None);
    }
}
