using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins the recheck-window batch selection. The facts walker is the heaviest
/// SEC consumer (one full Company Facts download per tracked company) and its
/// sweep restarts from scratch on every host restart — so the "skip companies
/// checked within the window" filter is what keeps a deploy-heavy day from
/// multiplying the whole universe's downloads by the number of restarts, and
/// the never-checked-first-then-stalest order is what makes an interrupted
/// sweep resume instead of re-walking (mirrors
/// <see cref="DocumentScraperSelectDueCompaniesTests"/>).
/// </summary>
public class FinancialFactsScraperWorkerSelectDueStocksTests
{
    private static readonly DateTime Now = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = Now.AddHours(-20);

    [Fact]
    public void FailedNeverCompletedAndOldVersionImportsRespectRetryCooldown()
    {
        var failed = Guid.NewGuid();
        var expired = Guid.NewGuid();
        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [failed, expired],
            new() { [failed] = DateTime.MinValue, [expired] = DateTime.MinValue },
            new() { [failed] = 0, [expired] = 0 },
            Cutoff,
            new() { [failed] = Now.AddMinutes(1), [expired] = Now },
            Now
        );
        due.Should().Equal(expired);
    }

    // A release that bumps the import contract runs the startup cycle even when the last one is fresh, so the
    // replay starts at once; issuers still cooling down after a failed attempt do not hold it open.
    [Fact]
    public void OutdatedImportsDue_OlderContractPastItsCooldown_IsDueAndCoolingDownIsNot()
    {
        var outdated = Status(
            FinancialFactsImportService.CurrentImporterVersion - 1,
            nextAttempt: Now
        );
        var coolingDown = Status(
            FinancialFactsImportService.CurrentImporterVersion - 1,
            nextAttempt: Now.AddMinutes(1)
        );
        var current = Status(FinancialFactsImportService.CurrentImporterVersion, nextAttempt: null);

        var due = FinancialFactsScraperWorker
            .OutdatedImportsDue(new[] { outdated, coolingDown, current }.AsQueryable(), Now)
            .ToList();

        due.Should().Equal(outdated);
    }

    private static FinancialFactsSyncStatus Status(int importerVersion, DateTime? nextAttempt) =>
        new()
        {
            EquityIssuerId = Guid.NewGuid(),
            ImporterVersion = importerVersion,
            NextAttemptAt = nextAttempt,
        };

    [Fact]
    public void NeverCheckedStocksComeFirst()
    {
        var neverChecked = Guid.NewGuid();
        var stale = Guid.NewGuid();

        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [stale, neverChecked],
            new Dictionary<Guid, DateTime> { [stale] = Cutoff.AddHours(-1) },
            CurrentVersions(stale),
            Cutoff
        );

        due.Should().HaveCount(2);
        due[0].Should().Be(neverChecked);
        due[1].Should().Be(stale);
    }

    [Fact]
    public void FreshlyCheckedStocksAreNotDue()
    {
        var fresh = Guid.NewGuid();

        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [fresh],
            new Dictionary<Guid, DateTime> { [fresh] = Now.AddHours(-1) },
            CurrentVersions(fresh),
            Cutoff
        );

        due.Should().BeEmpty();
    }

    [Fact]
    public void StalestStocksAreOrderedFirst()
    {
        var stale3h = Guid.NewGuid();
        var stale9h = Guid.NewGuid();
        var stale6h = Guid.NewGuid();
        var stamps = new Dictionary<Guid, DateTime>
        {
            [stale3h] = Cutoff.AddHours(-3),
            [stale9h] = Cutoff.AddHours(-9),
            [stale6h] = Cutoff.AddHours(-6),
        };

        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [stale3h, stale9h, stale6h],
            stamps,
            CurrentVersions(stale3h, stale9h, stale6h),
            Cutoff
        );

        due.Should().Equal(stale9h, stale6h, stale3h);
    }

    [Fact]
    public void StampExactlyAtCutoffIsNotDue()
    {
        // Boundary pin: the filter is strictly-before-cutoff, so a stamp equal
        // to the cutoff counts as fresh — a restart one recheck-window after a
        // check must not re-download that company.
        var atCutoff = Guid.NewGuid();

        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [atCutoff],
            new Dictionary<Guid, DateTime> { [atCutoff] = Cutoff },
            CurrentVersions(atCutoff),
            Cutoff
        );

        due.Should().BeEmpty();
    }

    [Fact]
    public void OlderImporterVersionIsDueEvenWhenFresh()
    {
        var outdated = Guid.NewGuid();
        var ordinaryStale = Guid.NewGuid();

        var due = FinancialFactsScraperWorker.SelectDueStocks(
            [ordinaryStale, outdated],
            new Dictionary<Guid, DateTime>
            {
                [ordinaryStale] = Cutoff.AddHours(-2),
                [outdated] = Now.AddMinutes(-1),
            },
            new Dictionary<Guid, int>
            {
                [ordinaryStale] = FinancialFactsImportService.CurrentImporterVersion,
                [outdated] = FinancialFactsImportService.CurrentImporterVersion - 1,
            },
            Cutoff
        );

        due.Should().Equal(outdated, ordinaryStale);
    }

    private static Dictionary<Guid, int> CurrentVersions(params Guid[] ids) =>
        ids.ToDictionary(id => id, _ => FinancialFactsImportService.CurrentImporterVersion);
}
