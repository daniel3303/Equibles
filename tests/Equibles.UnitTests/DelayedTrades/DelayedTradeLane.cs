using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.HostedService;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.DelayedTrades;

// One market's control loop against a scripted venue, planned and run tick by tick as the worker does. A second lane
// over the same database and cache directory is the process after a restart.
internal sealed class DelayedTradeLane(
    DelayedTradeDbFixture db,
    DelayedTradeScraperOptions options,
    EquityMarket market
)
{
    private readonly DelayedTradeScraperWorker _worker = new(
        db.ScopeFactory,
        Options.Create(options),
        new ErrorReporter(db.ScopeFactory, NullLogger<ErrorReporter>.Instance),
        NullLogger<DelayedTradeScraperWorker>.Instance
    );

    public DelayedTradeMarketState State { get; } = new();

    public async Task Tick(DateTime utcNow, CancellationToken stoppingToken = default)
    {
        if (!State.IsSeeded)
            await _worker.SeedMarketState(market, State, utcNow, stoppingToken);
        var plan = DelayedTradeSchedule.Plan(
            market,
            DelayedTradeClock.Zone(market),
            utcNow,
            options,
            State
        );
        if (!plan.IsEmpty)
            await _worker.RunMarket(market, plan, State, utcNow, stoppingToken);
    }

    public static DelayedTradeDbFixture Database(
        ScriptedVenue venue,
        DelayedTradeScraperOptions options,
        EquityMarket market,
        params IDelayedTradeSessionSink[] sinks
    )
    {
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(venue);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
            foreach (var sink in sinks)
                services.AddSingleton(sink);
        });
        using var context = db.NewContext();
        context.Add(new EquityMarketRegistration { Code = market.Code });
        context.SaveChanges();
        return db;
    }
}
