using Equibles.Cboe.Data;
using Equibles.Cftc.Data;
using Equibles.CommonStocks.Data;
using Equibles.Congress.Data;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.DelayedTrades.Data;
using Equibles.EquiblesApi.Data;
using Equibles.EquityMarkets.Data;
using Equibles.Errors.Data;
using Equibles.FdaCatalysts.Data;
using Equibles.Finra.Data;
using Equibles.Fred.Data;
using Equibles.GovernmentContracts.Data;
using Equibles.Holdings.Data;
using Equibles.InsiderTrading.Data;
using Equibles.Media.Data;
using Equibles.ParadeDB.EntityFrameworkCore;
using Equibles.Prices.Data;
using Equibles.Sec.Data;
using Equibles.Sec.FinancialFacts.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace Equibles.Migrations;

public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<EquiblesFinancialDbContext>
{
    public EquiblesFinancialDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("designsettings.json", optional: false)
            .AddJsonFile("designsettings.Development.json", optional: true)
            .Build();

        var optionsBuilder = new DbContextOptionsBuilder<EquiblesFinancialDbContext>();
        var connectionString = configuration.GetConnectionString("DefaultConnection");

        optionsBuilder.UseNpgsql(
            connectionString,
            options =>
            {
                options.UseVector();
                options.UseParadeDb();
                options.UseQuerySplittingBehavior(
                    Microsoft.EntityFrameworkCore.QuerySplittingBehavior.SplitQuery
                );
                options.MigrationsAssembly(typeof(DesignTimeDbContextFactory).Assembly);
            }
        );
        optionsBuilder.UseLazyLoadingProxies();

        IModuleConfiguration[] modules =
        [
            new CommonStocksModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new FinraModuleConfiguration(),
            new FredModuleConfiguration(),
            new PricesModuleConfiguration(),
            new EquiblesApiModuleConfiguration(),
            new CftcModuleConfiguration(),
            new CboeModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new FdaCatalystsModuleConfiguration(),
            new GovernmentContractsModuleConfiguration(),
            new EquityMarketsModuleConfiguration(),
            new DelayedTradesModuleConfiguration(),
            new SecModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new MediaModuleConfiguration(),
            new ErrorsModuleConfiguration(),
        ];

        return new EquiblesFinancialDbContext(
            optionsBuilder.Options,
            new ModuleConfigurationSet<EquiblesFinancialDbContext>(modules)
        );
    }
}
