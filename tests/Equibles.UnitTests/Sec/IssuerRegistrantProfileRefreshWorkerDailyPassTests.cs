using Equibles.Sec.HostedService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The departed filers' pass runs once a UTC day, and an interrupted one waits out its own pause
/// instead of riding the profile queue's thirty-second continuation.
/// </summary>
public class IssuerRegistrantProfileRefreshWorkerDailyPassTests
{
    private static readonly DateTime Noon = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _clock = new();
    private readonly Guid _cursor = Guid.NewGuid();
    private readonly List<Guid?> _reviews = [];
    private int _passes;

    private readonly IssuerRegistrantProfileRefreshWorker.DailyPass _pass = new(
        TimeSpan.FromHours(1)
    );

    [Fact]
    public void CompletedPass_IsDueAgainOnlyOnTheNextDay()
    {
        _pass.IsDue(Noon).Should().BeTrue();

        _pass.Record(completed: true, Noon);

        _pass.IsDue(Noon.AddHours(11)).Should().BeFalse();
        _pass.IsDue(Noon.AddHours(12)).Should().BeTrue();
    }

    [Fact]
    public void InterruptedPass_WaitsOutItsPauseAndThenRunsTheSameDay()
    {
        _pass.Record(completed: false, Noon);

        _pass.IsDue(Noon.AddSeconds(30)).Should().BeFalse();
        _pass.IsDue(Noon.AddMinutes(59)).Should().BeFalse();
        _pass.IsDue(Noon.AddHours(1)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("invalid")]
    public async Task RunDailyPass_WithoutOptIn_CompletesOnlyTheYearEnds(string setting)
    {
        var config = new ConfigurationManager();
        if (setting != null)
            config["ClassDistributionReview:Enabled"] = setting;
        var scopes = Substitute.For<IServiceScopeFactory>();
        using var worker = new IssuerRegistrantProfileRefreshWorker(null, scopes, null, config);

        await Cycle(worker);
        await Cycle(worker);

        _passes.Should().Be(1);
        _reviews.Should().BeEmpty();
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task RunDailyPass_OptedIn_ReviewsOnlyAfterSuccessAndResumesFromLastCursor()
    {
        var config = new ConfigurationManager { ["ClassDistributionReview:Enabled"] = "true" };
        using var services = new ServiceCollection().BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var worker = new IssuerRegistrantProfileRefreshWorker(null, scopes, null, config);
        using var stopping = new CancellationTokenSource();

        await Cycle(worker, completed: false);
        _clock.Advance(TimeSpan.FromMinutes(59));
        await Cycle(worker);
        _passes.Should().Be(1);
        _reviews.Should().BeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Cycle(worker, stoppingToken: stopping.Token);
        await Cycle(worker);
        _passes.Should().Be(2);
        _reviews.Should().Equal(new Guid?[] { null });

        config["ClassDistributionReview:Enabled"] = "false";
        _clock.Advance(TimeSpan.FromDays(1));
        await Cycle(worker);
        config["ClassDistributionReview:Enabled"] = "true";
        _clock.Advance(TimeSpan.FromDays(1));
        await Cycle(worker);
        _passes.Should().Be(4);
        _reviews.Should().Equal(new Guid?[] { null, _cursor });
    }

    private Task Cycle(
        IssuerRegistrantProfileRefreshWorker worker,
        bool completed = true,
        CancellationToken stoppingToken = default
    ) =>
        worker.RunDailyPass(
            _clock,
            token =>
            {
                token.Should().Be(stoppingToken);
                _passes++;
                return Task.FromResult(completed);
            },
            (_, after, token) =>
            {
                token.Should().Be(stoppingToken);
                _reviews.Add(after);
                return Task.FromResult<Guid?>(_cursor);
            },
            stoppingToken
        );
}
