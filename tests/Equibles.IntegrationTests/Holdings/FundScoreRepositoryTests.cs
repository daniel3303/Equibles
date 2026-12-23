using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;

namespace Equibles.IntegrationTests.Holdings;

public class FundScoreRepositoryTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FundScoreRepository _repository;

    public FundScoreRepositoryTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration()
        );
        _repository = new FundScoreRepository(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task GetRankedByAlpha_OrdersDescendingAndFiltersWindowAndBenchmark()
    {
        var lowAlpha = MakeScore(alpha: 1.5m);
        var highAlpha = MakeScore(alpha: 9.0m);
        var otherWindow = MakeScore(alpha: 99.0m, windowYears: 5);
        var otherBenchmark = MakeScore(alpha: 88.0m, benchmark: "QQQ");
        _repository.Add(lowAlpha);
        _repository.Add(highAlpha);
        _repository.Add(otherWindow);
        _repository.Add(otherBenchmark);
        await _repository.SaveChanges();

        var ranked = _repository.GetRankedByAlpha(windowYears: 3, benchmarkTicker: "SPY").ToList();

        ranked.Select(s => s.Id).Should().Equal(highAlpha.Id, lowAlpha.Id);
    }

    [Fact]
    public async Task GetByHolder_WithWindowAndBenchmark_ReturnsMatchingScore()
    {
        var holder = new InstitutionalHolder { Cik = "0001234567", Name = "Test Capital" };
        var match = MakeScore(alpha: 4.2m);
        match.InstitutionalHolderId = holder.Id;
        var differentBenchmark = MakeScore(alpha: 5.0m, benchmark: "QQQ");
        differentBenchmark.InstitutionalHolderId = holder.Id;
        _repository.Add(match);
        _repository.Add(differentBenchmark);
        await _repository.SaveChanges();

        var result = await _repository.GetByHolder(holder, windowYears: 3, benchmarkTicker: "SPY");

        result.Should().NotBeNull();
        result.Id.Should().Be(match.Id);
        result.AlphaPercent.Should().Be(4.2m);
    }

    [Fact]
    public async Task CustomerQueries_ExcludeScoresFromAnOlderCalculationBasis()
    {
        var holder = new InstitutionalHolder { Cik = "0001234567", Name = "Test Capital" };
        var legacy = MakeScore(alpha: 99m);
        legacy.InstitutionalHolderId = holder.Id;
        legacy.CalculationVersion = FundScore.CurrentCalculationVersion - 1;
        _repository.Add(legacy);
        await _repository.SaveChanges();

        (await _repository.GetByHolder(holder, 3, "SPY")).Should().BeNull();
        _repository.GetByHolder(holder).Should().BeEmpty();
        _repository.GetRankedByAlpha(3, "SPY").Should().BeEmpty();
        (await _repository.GetByHolderForUpdate(holder, 3, "SPY")).Should().BeSameAs(legacy);
    }

    // Scores expire by the clock: scoring that stands still deletes none, and its old figures must
    // still leave every page. Only the last ranking, shown with its dates, reads them.
    [Theory]
    [InlineData(FundScoreRepository.MaxAgeDays, true)]
    [InlineData(FundScoreRepository.MaxAgeDays + 2, false)]
    public async Task CustomerQueries_ScoreOfAWindowEndedDaysAgo_AreReadUpToTheAgeLimit(
        int daysAgo,
        bool isRead
    )
    {
        var holder = new InstitutionalHolder { Cik = "0001234567", Name = "Test Capital" };
        var score = MakeScore(alpha: 9m);
        score.InstitutionalHolderId = holder.Id;
        score.WindowEnd = score.WindowEnd.AddDays(-daysAgo);
        _repository.Add(score);
        await _repository.SaveChanges();

        ((await _repository.GetByHolder(holder, 3, "SPY")) != null).Should().Be(isRead);
        _repository.GetByHolder(holder).Any().Should().Be(isRead);
        _repository.GetCurrent(3, "SPY").Any().Should().Be(isRead);
        _repository.GetRankedByAlpha(3, "SPY").Any().Should().Be(isRead);
        _repository.GetLatestRankedByAlpha(3, "SPY").Should().ContainSingle();
        (await _repository.GetByHolderForUpdate(holder, 3, "SPY")).Should().BeSameAs(score);
    }

    private static FundScore MakeScore(
        decimal alpha,
        int windowYears = 3,
        string benchmark = "SPY"
    ) =>
        new()
        {
            InstitutionalHolderId = Guid.NewGuid(),
            BenchmarkTicker = benchmark,
            WindowYears = windowYears,
            WindowStart = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-windowYears),
            WindowEnd = DateOnly.FromDateTime(DateTime.UtcNow),
            PortfolioCagrPercent = alpha + 8m,
            BenchmarkCagrPercent = 8m,
            AlphaPercent = alpha,
        };
}
