using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// A restart skips the first cycle while the last one is fresh. A calendar that is running out must
/// not wait for the next one.
/// </summary>
public class FredScraperWorkerStartupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 21, 0, 0, TimeSpan.Zero);

    private readonly EquiblesFinancialDbContext _dbContext = TestDbContextFactory.Create(
        new FredModuleConfiguration(),
        new ErrorsModuleConfiguration()
    );

    public void Dispose() => _dbContext.Dispose();

    [Theory]
    [InlineData(10, FredReleaseImportance.High, "2027-01-21", false)]
    [InlineData(10, FredReleaseImportance.High, "2027-01-22", true)]
    [InlineData(180, FredReleaseImportance.Medium, "2026-12-31", false)]
    [InlineData(18, FredReleaseImportance.Low, "2026-12-31", true)]
    // FRED fills the FOMC's days instead of scheduling them, so it never has a date to run out of.
    [InlineData(101, FredReleaseImportance.High, null, true)]
    public async Task LastCycle_IsFreshOnlyWhileScheduledReleasesReachPastThirtyDays(
        int releaseId,
        FredReleaseImportance importance,
        string lastDate,
        bool fresh
    )
    {
        var release = new FredRelease
        {
            ReleaseId = releaseId,
            Name = "Release",
            Importance = importance,
        };
        if (lastDate is not null)
            release.ReleaseDates.Add(new FredReleaseDate { Date = DateOnly.Parse(lastDate) });
        _dbContext.Add(release);
        await _dbContext.SaveChangesAsync();
        var cycles = new WorkerCycleRepository(_dbContext);
        await cycles.MarkCompleted("FRED scraper", Now.AddHours(-1));
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredReleaseRepository), new FredReleaseRepository(_dbContext)),
            (typeof(WorkerCycleRepository), cycles)
        );

        var completedAt = await new Worker(scopeFactory).LastCycle();

        completedAt.Should().Be(fresh ? Now.AddHours(-1) : null);
    }

    private sealed class Worker(IServiceScopeFactory scopeFactory)
        : FredScraperWorker(
            Substitute.For<ILogger<FredScraperWorker>>(),
            scopeFactory,
            Substitute.For<ErrorReporter>(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
            Options.Create(new FredScraperOptions())
        )
    {
        public Task<DateTimeOffset?> LastCycle() => ReadLastCycleCompletion(CancellationToken.None);

        protected override DateTimeOffset UtcNow() => Now;
    }
}
