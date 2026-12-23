using Equibles.Congress.HostedService.Services;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Congress;

[Collection(ParadeDbCollection.Name)]
public class SenateAccessGateTests : ParadeDbMcpTestBase
{
    public SenateAccessGateTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task ThrowIfHeld_AfterADenial_HoldsBothLanesForADayThenRetries()
    {
        var reporter = new ErrorReporter(
            ServiceScopeSubstitute.Create((typeof(ErrorManager), ErrorManager)),
            NullLogger<ErrorReporter>()
        );
        var gate = new SenateAccessGate(
            new ErrorRepository(DbContext),
            NullLogger<SenateAccessGate>()
        );

        await SenateAccessGate.Record(
            new SenateAccessDeniedException("Senate eFD denied access", observed: true),
            reporter,
            NullLogger<SenateAccessGate>(),
            "Senate PTR fetch"
        );

        var held = async () => await gate.ThrowIfHeld(CancellationToken.None);
        var skipped = (await held.Should().ThrowAsync<SenateAccessDeniedException>()).Which;
        skipped.Observed.Should().BeFalse();
        await SenateAccessGate.Record(
            skipped,
            reporter,
            NullLogger<SenateAccessGate>(),
            "Senate annual report fetch"
        );
        (await DbContext.Set<Error>().CountAsync()).Should().Be(1);

        await DbContext
            .Set<Error>()
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(
                    error => error.CreationTime,
                    DateTime.UtcNow - SenateAccessGate.HoldInterval - TimeSpan.FromMinutes(1)
                )
            );

        await held.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Record_TwoConcurrentObservedDenials_WritesOneErrorRow()
    {
        var reporterContexts = new List<EquiblesFinancialDbContext>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = Fixture.CreateDbContext();
                lock (reporterContexts)
                    reporterContexts.Add(ctx);
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(ErrorManager))
                    .Returns(new ErrorManager(new ErrorRepository(ctx)));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });
        var reporter = new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>());

        await using var ptrContext = Fixture.CreateDbContext();
        await using var annualContext = Fixture.CreateDbContext();
        try
        {
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var ptr = Task.Run(async () =>
            {
                await start.Task;
                await SenateAccessGate.Record(
                    new SenateAccessDeniedException("Senate eFD denied access", observed: true),
                    reporter,
                    NullLogger<SenateAccessGate>(),
                    "Senate PTR fetch",
                    new ErrorRepository(ptrContext),
                    CancellationToken.None
                );
            });
            var annual = Task.Run(async () =>
            {
                await start.Task;
                await SenateAccessGate.Record(
                    new SenateAccessDeniedException("Senate eFD denied access", observed: true),
                    reporter,
                    NullLogger<SenateAccessGate>(),
                    "Senate annual report fetch",
                    new ErrorRepository(annualContext),
                    CancellationToken.None
                );
            });

            start.SetResult();
            await Task.WhenAll(ptr, annual);

            (await DbContext.Set<Error>().CountAsync()).Should().Be(1);
        }
        finally
        {
            foreach (var ctx in reporterContexts)
                await ctx.DisposeAsync();
        }
    }
}
