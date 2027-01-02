using System.Globalization;
using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data.Extensions;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Errors.Data.Extensions;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic.Models;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.BusinessLogic;
using Equibles.Media.BusinessLogic.Configuration;
using Equibles.Media.Data.Extensions;
using Equibles.Media.Repositories;
using Equibles.Prices.Data.Extensions;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Shows what the insider filing re-read would change in a database, and writes nothing to it.
//
//   ConnectionStrings__DefaultConnection=... FileStorage__RootPath=... \
//     dotnet run --project tests/Equibles.InsiderFilingsReplay -- \
//     --plan insider-repair.jsonl [--accessions list.txt] [--pause 200]
//
// The plan file holds one line for each original with its amendments that would change or needs a
// look: every row added and removed with its cause, the trades left unresolved, and a fingerprint.
// The worker's re-read (Worker:InsiderRepairPlanPath) changes stored rows only as that file says.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var configuration = new ConfigurationBuilder()
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();
var connection = configuration.GetConnectionString("DefaultConnection");
var planPath = configuration["plan"];
if (string.IsNullOrEmpty(connection) || string.IsNullOrEmpty(planPath))
{
    Console.Error.WriteLine(
        "Set ConnectionStrings__DefaultConnection and FileStorage__RootPath, and give --plan <file>."
    );
    return 2;
}

var services = new ServiceCollection();
services.AddLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error));

// The server refuses any write on this connection, whatever the code above it does.
services.AddEquiblesFinancialDbContext(
    connection.TrimEnd(';') + ";Options=-c default_transaction_read_only=on",
    modules =>
    {
        modules.AddCommonStocks();
        modules.AddCorporateActions();
        modules.AddPrices();
        modules.AddInsiderTrading();
        modules.AddMedia();
        modules.AddErrors();
    },
    commandTimeout: TimeSpan.FromMinutes(10)
);

// The file manager is the one service resolved here, so its repositories are named: AddAllRepositories
// takes only assemblies already loaded, and nothing in this process has loaded this one yet.
services.AddRepositoriesFrom(typeof(FileRepository).Assembly);
services.Configure<FileStorageOptions>(configuration.GetSection("FileStorage"));
services.AutoWireServicesFrom<FileManager>();

await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var context = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
var manager = new InsiderFilingReprocessManager(
    new InsiderTransactionRepository(context),
    new InsiderFilingRepository(context),
    new EquityDailyStockPriceRepository(context),
    new StockSplitRepository(context),
    new EquityIssuerRepository(context),
    new InsiderTransactionPriceValidator(),
    secEdgarClient: null, // The dry run asks EDGAR nothing.
    scope.ServiceProvider.GetRequiredService<IFileManager>(),
    context,
    scope.ServiceProvider.GetRequiredService<ILogger<InsiderFilingReprocessManager>>()
);

var accessions = configuration["accessions"] is { Length: > 0 } list
    ? (await File.ReadAllLinesAsync(list))
        .Select(line => line.Trim())
        .Where(line => line.Length > 0)
        .ToList()
    : null;
var pause = TimeSpan.FromMilliseconds(configuration.GetValue("pause", 0));
var started = DateTime.UtcNow;
var repairs = new List<InsiderFamilyRepair>();
InsiderRepairReport report;
await using (var plan = new StreamWriter(planPath))
    report = await manager.DryRun(
        async repair =>
        {
            await plan.WriteLineAsync(InsiderRepairPlan.ToLine(repair));
            repairs.Add(repair);
        },
        progress =>
        {
            Console.Error.WriteLine(
                FormattableString.Invariant(
                    $"{DateTime.UtcNow - started:hh\\:mm\\:ss} read {progress.FilingsRead:N0} filings, {progress.FamiliesChanged:N0} families change"
                )
            );
            return Task.CompletedTask;
        },
        accessions,
        pause
    );

Console.WriteLine(report);
Console.WriteLine("Amendments moved to the original their trades restate:");
foreach (var redirect in repairs.SelectMany(repair => repair.Redirects))
    Console.WriteLine(
        $"  {redirect.Amendment} names {redirect.NamedOriginal}, restates {redirect.Original}"
    );
Console.WriteLine("Rows replaced by more than the same trade or holder, original then amended:");
foreach (var replacement in repairs.SelectMany(repair => repair.Replacements))
{
    Console.WriteLine($"  {replacement.Rule}: {Describe(replacement.Original)}");
    if (replacement.Amended != null)
        Console.WriteLine($"    {Describe(replacement.Amended)}");
}
Console.WriteLine("Holdings kept beside other holders' restated ones:");
foreach (var holding in repairs.SelectMany(repair => repair.HoldingsKept))
    Console.WriteLine($"  {Describe(holding)}");
return report.Failed == 0 ? 0 : 1;

static string Describe(InsiderRepairRow row) =>
    FormattableString.Invariant(
        $"{row.AccessionNumber} #{row.Position} {row.Date:yyyy-MM-dd} {row.Code} {row.Shares:N0} at {row.Price:0.####}, balance {row.SharesAfter:N0}"
    );
