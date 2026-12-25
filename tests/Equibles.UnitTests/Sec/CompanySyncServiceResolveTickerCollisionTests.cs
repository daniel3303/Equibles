using System.Reflection;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins the two arms of <c>ResolveTickerCollision</c> the orchestration tests
/// couldn't reach deterministically: the already-attached subsidiary early
/// return, and the catch arm. The method is invoked directly via reflection
/// with explicitly constructed incoming/incumbent so there is no
/// routing/role-mapping ambiguity.
/// </summary>
public class CompanySyncServiceResolveTickerCollisionTests
{
    private static (CompanySyncService Sut, ISecEdgarClient Client) BuildSut()
    {
        var client = Substitute.For<ISecEdgarClient>();
        var sut = new CompanySyncService(
            Substitute.For<IServiceScopeFactory>(),
            client,
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );
        return (sut, client);
    }

    private static object EmptyState()
    {
        var stateType = typeof(CompanySyncService).GetNestedType(
            "StockSyncState",
            BindingFlags.NonPublic
        );
        var state = Activator.CreateInstance(stateType);
        void Set(string name, object value) => stateType.GetProperty(name).SetValue(state, value);
        Set("SecCiks", new HashSet<string>());
        Set("ExistingStocks", new List<EquityIssuer>());
        Set("ExistingCiks", new HashSet<string>());
        Set("ExistingPrimaryTickers", new HashSet<string>());
        Set("PrimaryTickerToStock", new Dictionary<string, EquityIssuer>());
        Set("SecondaryCikToParent", new Dictionary<string, EquityIssuer>());
        return state;
    }

    private static Task InvokeResolve(
        CompanySyncService sut,
        CompanyInfo incoming,
        EquityIssuer incumbent,
        string ticker,
        object state
    )
    {
        var m = typeof(CompanySyncService).GetMethod(
            "ResolveTickerCollision",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        return (Task)m.Invoke(sut, [incoming, incumbent, ticker, state]);
    }

    [Fact]
    public async Task ResolveTickerCollision_IncomingAlreadyAttachedAsSubsidiary_ReturnsEarly()
    {
        var (sut, client) = BuildSut();
        // Metadata missing ⇒ ShouldIncumbentWin returns true (defaults to
        // incumbent). The incoming CIK is already a SecondaryCik on the
        // incumbent ⇒ the dedupe guard returns before re-attaching.
        client.GetCompanyMetadata(Arg.Any<string>()).Returns((CompanyMetadata)null);

        var incoming = new CompanyInfo { Cik = "0000001111", Name = "Sub Co" };
        EquityIssuer incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000009999",
            Ticker: "SHARED",
            Name: "Parent Co",
            SecondaryCiks: ["0000001111"]
        );

        await InvokeResolve(sut, incoming, incumbent, "SHARED", EmptyState());

        incumbent
            .SecondaryCiks.Should()
            .ContainSingle()
            .Which.Should()
            .Be("0000001111", "the already-attached CIK must not be duplicated");
    }

    [Fact]
    public async Task ResolveTickerCollision_MetadataLookupThrows_LogsAndReportsWithoutRethrowing()
    {
        var (sut, client) = BuildSut();
        client
            .GetCompanyMetadata(Arg.Any<string>())
            .Returns<Task<CompanyMetadata>>(_ =>
                throw new InvalidOperationException("SEC metadata endpoint down")
            );

        var incoming = new CompanyInfo { Cik = "0000001111", Name = "Incoming Co" };
        EquityIssuer incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000009999",
            Ticker: "SHARED",
            Name: "Incumbent Co"
        );

        // Must not throw — the catch arm logs and escalates, the sync carries on.
        await InvokeResolve(sut, incoming, incumbent, "SHARED", EmptyState());
    }

    [Fact]
    public async Task ResolveTickerCollision_SubsidiarySaveThrows_RestoresPreWriteSecondaryCiksForSubsequentSaves()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        db.Database.EnsureCreated();

        EquityIssuer incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000100",
            Ticker: "SHARED",
            Name: "Parent Co",
            SecondaryCiks: ["0000002222"]
        );
        EquityIssuer unrelated = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000300",
            Ticker: "OTHR",
            Name: "Other Co"
        );
        db.AddRange(incumbent, unrelated);
        await db.SaveChangesAsync();

        var repository = Substitute.ForPartsOf<EquityIssuerRepository>(db);
        repository
            .When(r => r.SaveChanges())
            .Do(_ => throw new InvalidOperationException("transient write failure"));

        var (sut, client) = BuildSut();
        client.GetCompanyMetadata(Arg.Any<string>()).Returns((CompanyMetadata)null);

        var state = EmptyState();
        var stateType = state.GetType();
        stateType.GetProperty("CommonStockRepository").SetValue(state, repository);
        stateType.GetProperty("DbContext").SetValue(state, db);

        var incoming = new CompanyInfo { Cik = "0000001111", Name = "Sub Co" };
        await InvokeResolve(sut, incoming, incumbent, "SHARED", state);

        incumbent.SecondaryCiks.Should().Equal("0000002222");
        db.Entry(incumbent).State.Should().Be(EntityState.Unchanged);

        // A subsequent unrelated save on the same DbContext must not persist the failed SecondaryCik.
        unrelated.Name = "Renamed Other Co";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var storedIncumbent = await db.Set<EquityIssuer>()
            .SingleAsync(row => row.Id == incumbent.Id);
        storedIncumbent.SecondaryCiks.Should().Equal("0000002222");
    }

    [Fact]
    public async Task ResolveTickerCollision_SubsidiarySaveThrowsOperationCanceledException_PropagatesAndRestoresSecondaryCiks()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        db.Database.EnsureCreated();

        EquityIssuer incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000100",
            Ticker: "SHARED",
            Name: "Parent Co",
            SecondaryCiks: ["0000002222"]
        );
        db.Add(incumbent);
        await db.SaveChangesAsync();

        var repository = Substitute.ForPartsOf<EquityIssuerRepository>(db);
        repository
            .When(r => r.SaveChanges())
            .Do(_ => throw new OperationCanceledException("sync cancelled"));

        var (sut, client) = BuildSut();
        client.GetCompanyMetadata(Arg.Any<string>()).Returns((CompanyMetadata)null);

        var state = EmptyState();
        var stateType = state.GetType();
        stateType.GetProperty("CommonStockRepository").SetValue(state, repository);
        stateType.GetProperty("DbContext").SetValue(state, db);

        var incoming = new CompanyInfo { Cik = "0000001111", Name = "Sub Co" };
        var act = () => InvokeResolve(sut, incoming, incumbent, "SHARED", state);

        await act.Should().ThrowAsync<OperationCanceledException>();
        incumbent.SecondaryCiks.Should().Equal("0000002222");
        db.Entry(incumbent).State.Should().Be(EntityState.Unchanged);
    }
}
