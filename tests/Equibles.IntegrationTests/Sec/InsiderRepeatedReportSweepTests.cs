using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.InsiderTrading;
using Equibles.Prices.Repositories;
using Equibles.Sec.HostedService;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the repeated-report backfill on PostgreSQL: the worker walks the reports stored before
/// ingestion marked them through the ingestion rule once, then the marker keeps it off later
/// cycles. Rows are the recorded EDGAR filings the rule's unit tests replay.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderRepeatedReportSweepTests : ParadeDbMcpTestBase
{
    public InsiderRepeatedReportSweepTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext());
        services.AddScoped<InsiderTransactionRepository>();
        services.AddScoped<InsiderFilingRepository>();
        services.AddScoped<EquityDailyStockPriceRepository>();
        services.AddScoped<StockSplitRepository>();
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<InsiderMisrepairedPriceSweep>();
        services.AddScoped<InsiderRepeatedReportSweep>();
        services.AddScoped<InsiderFilingReprocessManager>();
        services.AddScoped<InsiderTransactionPriceBackfillManager>();
        services.AddSingleton<InsiderTransactionPriceValidator>();
        services.AddSingleton(Substitute.For<ISecEdgarClient>());
        services.AddSingleton(InsiderReprocessTestSupport.NewFileManager());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return services.BuildServiceProvider();
    }

    private static Task RunCycle(InsiderFilingReprocessWorker worker)
    {
        var doWork = typeof(InsiderFilingReprocessWorker).GetMethod(
            "DoWork",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        return (Task)doWork!.Invoke(worker, [CancellationToken.None]);
    }

    private static List<InsiderTransaction> Parse(
        string asset,
        string accession,
        DateOnly filed,
        InsiderOwner owner,
        Guid issuerId
    )
    {
        var xml = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "InsiderTrading",
                "RepeatedReports",
                asset
            )
        );
        var root = InsiderFilingParser.TryGetOwnershipRoot(xml);
        var form = root.Element("documentType")!.Value;
        return InsiderFilingParser
            .ParseTransactions(
                root,
                owner,
                issuerId,
                new FilingData
                {
                    AccessionNumber = accession,
                    Form = form,
                    FilingDate = filed,
                },
                form.EndsWith("/A", StringComparison.Ordinal)
            )
            .Where(InsiderRepeatedReports.IsTrade)
            .ToList();
    }

    private static InsiderOwner Owner(string cik) =>
        new()
        {
            Id = Guid.NewGuid(),
            OwnerCik = cik,
            Name = "Owner " + cik,
        };

    [Fact]
    public async Task DoWork_StoredRepeats_AreMarkedOnceThenTheMarkerHolds()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "RPT",
            Name: "Repeat Issuer",
            Cik: "0001842731"
        );
        var officer = Owner("0001910424");
        var director = Owner("0002121461");
        var trustee = Owner("0001433644");
        var fund = Owner("0001259313");
        var firstDay = new DateOnly(2026, 9, 16);
        var doubleSubmission = Parse(
            "double-submission-0001976408-26-000850.xml",
            "0001976408-26-000850",
            firstDay,
            officer,
            issuer.Id
        );
        var relisted = Parse(
            "relisted-trades-0001104659-26-111575.xml",
            "0001104659-26-111575",
            new DateOnly(2026, 9, 29),
            director,
            issuer.Id
        );
        var otherTrusts = Parse(
            "other-trusts-b-0001433644-26-000019.xml",
            "0001433644-26-000019",
            new DateOnly(2026, 11, 10),
            trustee,
            issuer.Id
        );
        DbContext.Add(issuer);
        DbContext.AddRange(officer, director, trustee, fund);
        DbContext.AddRange(
            Parse(
                "double-submission-0001976408-26-000849.xml",
                "0001976408-26-000849",
                firstDay,
                officer,
                issuer.Id
            )
        );
        DbContext.AddRange(doubleSubmission);
        DbContext.AddRange(
            Parse(
                "relisted-trades-0001104659-26-110132.xml",
                "0001104659-26-110132",
                new DateOnly(2026, 9, 24),
                director,
                issuer.Id
            )
        );
        DbContext.AddRange(relisted);
        DbContext.AddRange(
            Parse(
                "other-trusts-b-0001433644-26-000018.xml",
                "0001433644-26-000018",
                new DateOnly(2026, 11, 10),
                trustee,
                issuer.Id
            )
        );
        DbContext.AddRange(otherTrusts);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var provider = BuildServices();
        var worker = new InsiderFilingReprocessWorker(
            Substitute.For<ILogger<InsiderFilingReprocessWorker>>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions())
        );

        await RunCycle(worker);

        await using (var verify = Fixture.CreateDbContext())
        {
            var marks = await verify
                .Set<InsiderTransaction>()
                .IgnoreQueryFilters()
                .Where(t => t.RepeatOfAccessionNumber != null)
                .Select(t => new { t.AccessionNumber, t.RepeatOfAccessionNumber })
                .ToListAsync();
            marks
                .Where(m => m.AccessionNumber == "0001976408-26-000850")
                .Should()
                .HaveCount(doubleSubmission.Count)
                .And.OnlyContain(m => m.RepeatOfAccessionNumber == "0001976408-26-000849");
            marks
                .Where(m => m.AccessionNumber == "0001104659-26-111575")
                .Should()
                .HaveCount(relisted.Count - 1, "the newly reported sale is not a repeat")
                .And.OnlyContain(m => m.RepeatOfAccessionNumber == "0001104659-26-110132");
            marks
                .Should()
                .NotContain(m => m.AccessionNumber.StartsWith("0001433644"), "other trusts' lots");
            (
                await new BackfillStateRepository(verify).GetByName(
                    InsiderFilingReprocessWorker.RepeatedReportSweepMarker
                )
            )
                .Should()
                .NotBeNull();
        }

        // Stored after the pass completed: from here on ingestion marks repeats, not the sweep.
        await using (var late = Fixture.CreateDbContext())
        {
            late.AddRange(
                Parse(
                    "joint-split-0001104659-26-134821.xml",
                    "0001104659-26-134821",
                    new DateOnly(2026, 12, 4),
                    fund,
                    issuer.Id
                )
            );
            late.AddRange(
                Parse(
                    "joint-split-0001104659-26-134824.xml",
                    "0001104659-26-134824",
                    new DateOnly(2026, 12, 4),
                    fund,
                    issuer.Id
                )
            );
            await late.SaveChangesAsync();
        }

        await RunCycle(worker);

        await using var final = Fixture.CreateDbContext();
        (
            await final
                .Set<InsiderTransaction>()
                .IgnoreQueryFilters()
                .AnyAsync(t =>
                    t.AccessionNumber == "0001104659-26-134824" && t.RepeatOfAccessionNumber != null
                )
        )
            .Should()
            .BeFalse("the marker keeps the sweep off every later cycle");
    }
}
