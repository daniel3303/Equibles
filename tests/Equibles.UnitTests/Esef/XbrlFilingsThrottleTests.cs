using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.XbrlFilings;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Esef;

// The host's refusals on fake time: a 429 closes the host to every caller of the client, and nothing is sent
// until the gate reopens. Each test owns its gate, so the process-wide one is never closed here.
public class XbrlFilingsThrottleTests
{
    private const string LeiA = "549300HGBVWX4FC44K67";
    private const string LeiB = "969500XXRPGD7HCAFA90";

    private static readonly DateTimeOffset Start = new(2026, 12, 8, 1, 14, 0, TimeSpan.Zero);

    // The corpus read used to give up after its retries, and the scraper then read the corpus again from page 1.
    [Fact]
    public async Task GetFilings_NineRefusalsWithoutRetryAfter_WaitsEachClosureOutAndReadsTheSamePage()
    {
        var host = new Host((n, _) => Task.FromResult(n < 9 ? Refused() : Page()));
        var (client, _, time) = Client(host);

        var read = client.GetFilings(7, 100);

        for (var refusal = 1; refusal <= 9; refusal++)
        {
            var reopens = time.GetUtcNow() + XbrlFilingsClient.RefusalPause(refusal);
            await Eventually(() => host.Requests.Count == refusal && time.NextWake == reopens);
            time.Advance(reopens - time.GetUtcNow());
        }

        (await Settled(read)).Filings.Should().HaveCount(3);
        host.Requests.Should()
            .HaveCount(10)
            .And.OnlyContain(uri => uri == XbrlFilingsClient.IndexUrl(7, 100));
        var gaps = host.SentAt.Zip(host.SentAt.Skip(1), (before, after) => after - before);
        gaps.Should()
            .Contain(
                gap => gap >= TimeSpan.FromMinutes(8),
                "the host's limit has outlasted every shorter pause and is renewed by each refusal"
            );
    }

    [Fact]
    public async Task GetFilings_RefusalStatingRetryAfterSeconds_StaysClosedThatLongAndLogsIt()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0
                        ? Refused(new RetryConditionHeaderValue(TimeSpan.FromSeconds(45)))
                        : Page()
                )
        );
        var logger = new CapturingLogger();
        var (client, _, time) = Client(host, logger);

        var read = client.GetFilings(1, 100);

        await Eventually(() => host.Requests.Count == 1 && time.NextWake != null);
        time.NextWake.Should().Be(Start + TimeSpan.FromSeconds(45));
        time.Advance(TimeSpan.FromSeconds(45));
        (await Settled(read)).Filings.Should().HaveCount(3);
        host.SentAt[1].Should().Be(Start + TimeSpan.FromSeconds(45));
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("Retry-After 45");
    }

    [Fact]
    public async Task GetFilings_RefusalStatingRetryAfterDate_StaysClosedUntilThatDate()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0
                        ? Refused(new RetryConditionHeaderValue(Start + TimeSpan.FromSeconds(90)))
                        : Page()
                )
        );
        var (client, _, time) = Client(host);

        var read = client.GetFilings(1, 100);

        await Eventually(() => host.Requests.Count == 1 && time.NextWake != null);
        time.NextWake.Should().Be(Start + TimeSpan.FromSeconds(90));
        time.Advance(TimeSpan.FromSeconds(90));
        (await Settled(read)).Filings.Should().HaveCount(3);
        host.SentAt[1].Should().Be(Start + TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task GetFilings_RefusalStatingADay_IsCappedAtTheLongestClosure()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0 ? Refused(new RetryConditionHeaderValue(TimeSpan.FromDays(1))) : Page()
                )
        );
        var (client, _, time) = Client(host);
        var ceiling = TimeSpan.FromMinutes(XbrlFilingsClient.MaxThrottlePauseMinutes);

        var read = client.GetFilings(1, 100);

        await Eventually(() => host.Requests.Count == 1 && time.NextWake != null);
        time.NextWake.Should().Be(Start + ceiling);
        time.Advance(ceiling);
        (await Settled(read)).Filings.Should().HaveCount(3);
        host.SentAt[1].Should().Be(Start + ceiling);
    }

    // A stated wait is a floor, never the whole closure. A host that keeps refusing after the wait it states (zero,
    // a date already past, or less than its own cooldown) used to be asked again on every turn, or every minute,
    // for as long as it refused, and the corpus read never stopped on its own.
    [Theory]
    [InlineData("0", 0)]
    [InlineData("Tue, 08 Dec 2026 01:13:00 GMT", 0)]
    [InlineData("60", 60)]
    public async Task GetFilings_RefusalsStatingAShortRetryAfter_CloseForTheLongerOfItAndTheSchedule(
        string retryAfter,
        int statedSeconds
    )
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n < 7 ? Refused(RetryConditionHeaderValue.Parse(retryAfter)) : Page()
                )
        );
        var logger = new CapturingLogger();
        var (client, _, time) = Client(host, logger);
        var stated = TimeSpan.FromSeconds(statedSeconds);

        var read = client.GetFilings(7, 100);

        var closures = new List<TimeSpan>();
        for (var refusal = 1; refusal <= 7; refusal++)
        {
            var schedule = XbrlFilingsClient.RefusalPause(refusal);
            var closure = stated > schedule ? stated : schedule;
            var reopens = time.GetUtcNow() + closure;
            await Eventually(() => host.Requests.Count == refusal && time.NextWake == reopens);
            time.Advance(closure);
            closures.Add(closure);
        }

        (await Settled(read)).Filings.Should().HaveCount(3);
        host.SentAt.Zip(host.SentAt.Skip(1), (before, after) => after - before)
            .Should()
            .Equal(closures, "nothing is sent while the gate is closed");
        closures[5].Should().Be(TimeSpan.FromMinutes(10));
        closures[6].Should().Be(TimeSpan.FromMinutes(20));
        logger.Warnings.Should().HaveCount(7);
        logger
            .Warnings[5]
            .Should()
            .Contain($"Retry-After {retryAfter}")
            .And.Contain("for 00:10:00", "the log shows the schedule overriding the stated wait");
    }

    // With a short stated wait the schedule still reaches a closure longer than an item's budget, and from then on
    // each item fails at once, so a batch of them does not hold its lane a full budget apiece.
    [Theory]
    [InlineData("0")]
    [InlineData("60")]
    public async Task ItemReads_AfterSixRefusalsStatingAShortRetryAfter_FailAtOnceWithoutSending(
        string retryAfter
    )
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n < 6 ? Refused(RetryConditionHeaderValue.Parse(retryAfter)) : Page()
                )
        );
        var (client, gate, time) = Client(host);
        var corpus = client.GetFilings(7, 100);
        for (var refusal = 1; refusal <= 5; refusal++)
        {
            await Eventually(() => host.Requests.Count == refusal && time.NextWake != null);
            time.Advance(time.NextWake!.Value - time.GetUtcNow());
        }
        await Eventually(() => host.Requests.Count == 6 && gate.Waiting == 1);
        var closedAt = time.GetUtcNow();

        foreach (var lei in new[] { LeiA, LeiB })
        {
            var refused = await Record.ExceptionAsync(() =>
                Settled(client.GetFilingsOf(lei, 1, 100))
            );
            refused
                .Should()
                .BeOfType<HttpRequestException>()
                .Which.StatusCode.Should()
                .Be(HttpStatusCode.TooManyRequests);
        }

        host.Requests.Should().HaveCount(6, "neither item read was sent");
        time.GetUtcNow().Should().Be(closedAt, "neither item read waited");
        corpus.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromMinutes(10));
        (await Settled(corpus)).Filings.Should().HaveCount(3);
        host.SentAt[6].Should().Be(closedAt + TimeSpan.FromMinutes(10));
    }

    // A request already out when the gate closed is not a new refusal. A long wait it states still holds the gate
    // closed, but the next refusal takes the schedule up where it was, not a step further on.
    [Fact]
    public async Task ARefusalOfARequestSentBeforeTheClosure_ExtendsItWithoutAdvancingTheSchedule()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>();
        var straggler = new TaskCompletionSource<HttpResponseMessage>();
        var host = new Host(
            (n, _) =>
                n switch
                {
                    0 => first.Task,
                    1 => straggler.Task,
                    2 => Task.FromResult(Refused()),
                    _ => Task.FromResult(Page()),
                }
        );
        var logger = new CapturingLogger();
        var (client, _, time) = Client(host, logger);
        var corpus = client.GetFilings(1, 100);
        var lookup = client.GetFilingsOf(LeiA, 1, 100);
        await Eventually(() => host.Requests.Count == 2);

        first.SetResult(Refused());
        await Eventually(() => time.NextWake == Start + XbrlFilingsClient.RefusalPause(1));
        straggler.SetResult(Refused(new RetryConditionHeaderValue(TimeSpan.FromMinutes(5))));
        await Eventually(() =>
            lookup.IsCompleted && time.NextWake == Start + TimeSpan.FromMinutes(5)
        );

        time.Advance(TimeSpan.FromMinutes(5));
        var reopens = Start + TimeSpan.FromMinutes(5) + XbrlFilingsClient.RefusalPause(2);
        await Eventually(() => host.Requests.Count == 3 && time.NextWake == reopens);
        time.Advance(XbrlFilingsClient.RefusalPause(2));

        (await Settled(corpus)).Filings.Should().HaveCount(3);
        host.Requests.Should().HaveCount(4);
        host.Requests.Skip(2)
            .Should()
            .OnlyContain(uri => uri == XbrlFilingsClient.IndexUrl(1, 100));
        logger
            .Warnings.Should()
            .HaveCount(2, "the straggler's refusal is not a closure of its own");
    }

    // The scraper's corpus read and the normalization lane's issuer lookups share the host. While one waits out a
    // closure the other must not probe it, and the lookup must not hold its own lane for the long closures.
    [Fact]
    public async Task IssuerLookupBesideACorpusRead_NeitherSendsWhileClosed_TheLookupGivesUpWithinItsBudget()
    {
        var host = new Host((n, _) => Task.FromResult(n < 6 ? Refused() : Page()));
        var (client, gate, time) = Client(host);

        var corpus = client.GetFilings(3, 100);
        await Eventually(() => host.Requests.Count == 1 && gate.Waiting == 1);
        var lookup = client.GetFilingsOf(LeiA, 1, 100);
        await Eventually(() => gate.Waiting == 2);
        host.Requests.Should().HaveCount(1, "the lookup arrived at a closed gate");

        for (var refusal = 1; refusal <= 4; refusal++)
        {
            time.Advance(XbrlFilingsClient.RefusalPause(refusal));
            await Eventually(() => host.Requests.Count == refusal + 1 && gate.Waiting == 2);
            lookup.IsCompleted.Should().BeFalse("a short closure is within the lookup's budget");
        }
        time.Advance(XbrlFilingsClient.RefusalPause(5));
        await Eventually(() => host.Requests.Count == 6 && lookup.IsCompleted && gate.Waiting == 1);

        var refused = await Record.ExceptionAsync(() => Settled(lookup));
        refused
            .Should()
            .BeOfType<HttpRequestException>()
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.TooManyRequests);
        (time.GetUtcNow() - Start)
            .Should()
            .BeLessThanOrEqualTo(XbrlFilingsClient.ItemThrottlePatience);
        corpus.IsCompleted.Should().BeFalse("the corpus read waits the long closure out");

        time.Advance(XbrlFilingsClient.RefusalPause(6) - TimeSpan.FromSeconds(1));
        host.Requests.Should().HaveCount(6);
        time.Advance(TimeSpan.FromSeconds(1));
        (await Settled(corpus)).Filings.Should().HaveCount(3);
        host.Requests.Should().HaveCount(7);
        host.Requests.Last().Should().Be(XbrlFilingsClient.IndexUrl(3, 100));
    }

    // A lookup arriving during a closure longer than its budget sends nothing and fails at once, so the lane
    // behind it is not held for the closure.
    [Fact]
    public async Task GetFilingsOf_AtAGateClosedPastItsBudget_FailsAtOnceWithoutSending()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0
                        ? Refused(new RetryConditionHeaderValue(TimeSpan.FromMinutes(10)))
                        : Page()
                )
        );
        var (client, gate, _) = Client(host);
        var corpus = client.GetFilings(1, 100);
        await Eventually(() => host.Requests.Count == 1 && gate.Waiting == 1);

        var refused = await Record.ExceptionAsync(() => Settled(client.GetFilingsOf(LeiA, 1, 100)));

        refused
            .Should()
            .BeOfType<HttpRequestException>()
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.TooManyRequests);
        host.Requests.Should().HaveCount(1);
        corpus.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task AfterAClosure_OneRequestProbesAndARenewedRefusalClosesTheGateBeforeTheOthersSend()
    {
        var probe = new TaskCompletionSource<HttpResponseMessage>();
        var host = new Host(
            (n, _) =>
                n switch
                {
                    0 => Task.FromResult(Refused()),
                    1 => probe.Task,
                    _ => Task.FromResult(Page()),
                }
        );
        var (client, gate, time) = Client(host);

        var corpus = client.GetFilings(1, 100);
        await Eventually(() => host.Requests.Count == 1 && gate.Waiting == 1);
        var lookups = new[]
        {
            client.GetFilingsOf(LeiA, 1, 100),
            client.GetFilingsOf(LeiB, 1, 100),
        };
        await Eventually(() => gate.Waiting == 3);

        time.Advance(XbrlFilingsClient.RefusalPause(1));
        await Eventually(() => host.Requests.Count == 2 && gate.Waiting == 2);
        host.Requests.Should().HaveCount(2, "the others wait for the probe's answer");

        probe.SetResult(Refused());
        await Eventually(() => gate.Waiting == 3);
        host.Requests.Should()
            .HaveCount(2, "the renewed refusal closed the gate before the others sent");

        time.Advance(XbrlFilingsClient.RefusalPause(2));
        (await Settled(corpus)).Filings.Should().HaveCount(3);
        foreach (var lookup in lookups)
            (await Settled(lookup)).Filings.Should().HaveCount(3);
        host.Requests.Should().HaveCount(5);
        host.SentAt.Skip(2).Should().OnlyContain(sent => sent == Start + TimeSpan.FromSeconds(6));
    }

    // The probe decides for everyone, so one whose connection drops must hand its place on before it waits.
    [Fact]
    public async Task AProbeWhoseConnectionDrops_LetsAnotherCallerProbeBeforeItsOwnRetry()
    {
        var host = new Host(
            (n, _) =>
                n switch
                {
                    0 => Task.FromResult(Refused()),
                    1 => throw new HttpRequestException(
                        "The connection was cut.",
                        new IOException()
                    ),
                    _ => Task.FromResult(Page()),
                }
        );
        var (client, gate, time) = Client(host);
        var corpus = client.GetFilings(1, 100);
        await Eventually(() => host.Requests.Count == 1 && gate.Waiting == 1);
        time.Advance(XbrlFilingsClient.RefusalPause(1));
        await Eventually(() => host.Requests.Count == 2 && time.NextWake != null);

        (await Settled(client.GetFilingsOf(LeiA, 1, 100))).Filings.Should().HaveCount(3);

        corpus.IsCompleted.Should().BeFalse("the dropped page still waits its own pause");
        time.Advance(time.NextWake!.Value - time.GetUtcNow());
        (await Settled(corpus)).Filings.Should().HaveCount(3);
        host.Requests.Last().Should().Be(XbrlFilingsClient.IndexUrl(1, 100));
    }

    [Fact]
    public async Task GetFilings_CancelledWhileTheGateIsClosed_StopsWithoutSending()
    {
        var host = new Host((_, _) => Task.FromResult(Refused()));
        var (client, gate, _) = Client(host);
        using var stop = new CancellationTokenSource();

        var read = client.GetFilings(1, 100, stop.Token);
        await Eventually(() => host.Requests.Count == 1 && gate.Waiting == 1);
        await stop.CancelAsync();

        await FluentActions
            .Awaiting(() => Settled(read))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        host.Requests.Should().HaveCount(1);
    }

    private static (XbrlFilingsClient Client, ThrottleGate Gate, Clock Time) Client(
        Host host,
        ILogger<XbrlFilingsClient> logger = null
    )
    {
        var time = new Clock(Start);
        host.Time = time;
        var gate = new ThrottleGate(
            time,
            XbrlFilingsClient.RefusalPause,
            TimeSpan.FromMinutes(XbrlFilingsClient.MaxThrottlePauseMinutes)
        );
        var client = new XbrlFilingsClient(new HttpClient(host), logger)
        {
            Pace = new RateLimiter(1000, TimeSpan.FromSeconds(1)),
            Gate = gate,
        };
        return (client, gate, time);
    }

    // Waits for the client's continuations to reach a state; fake time stands still meanwhile, so nothing the
    // gate schedules can fire.
    private static async Task Eventually(Func<bool> condition)
    {
        var giveUp = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > giveUp)
                throw new TimeoutException("The client never reached the expected state.");
            await Task.Delay(1);
        }
    }

    // A read the gate holds on fake time never ends by itself, so a regression fails here instead of hanging.
    private static Task<T> Settled<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    private static HttpResponseMessage Refused(RetryConditionHeaderValue retryAfter = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = retryAfter;
        return response;
    }

    private static HttpResponseMessage Page() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                File.ReadAllText(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "Esef",
                        "filings-fr-page.json"
                    )
                )
            ),
        };

    // Answers each request in turn from a script, recording what was sent and when on the test's clock.
    private sealed class Host(Func<int, HttpRequestMessage, Task<HttpResponseMessage>> answer)
        : HttpMessageHandler
    {
        private readonly List<Uri> _requests = [];
        private readonly List<DateTimeOffset> _sentAt = [];

        public TimeProvider Time { get; set; }

        public IReadOnlyList<Uri> Requests
        {
            get
            {
                lock (_requests)
                    return [.. _requests];
            }
        }

        public IReadOnlyList<DateTimeOffset> SentAt
        {
            get
            {
                lock (_requests)
                    return [.. _sentAt];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            int n;
            lock (_requests)
            {
                n = _requests.Count;
                _requests.Add(request.RequestUri);
                _sentAt.Add(Time.GetUtcNow());
            }
            var response = await answer(n, request);
            response.RequestMessage = request;
            return response;
        }
    }

    // Fake time that also states when the earliest wake-up it holds is due. Once a caller waits at the gate that is
    // the moment the gate reopens, and nothing can run before it however the continuations are scheduled.
    private sealed class Clock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly List<Wake> _wakes = [];

        public DateTimeOffset? NextWake
        {
            get
            {
                var now = GetUtcNow();
                lock (_wakes)
                    return _wakes
                        .Where(wake => wake.Due > now)
                        .Select(wake => (DateTimeOffset?)wake.Due)
                        .Min();
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var wake = new Wake(this, base.CreateTimer(callback, state, dueTime, period));
            wake.Schedule(dueTime);
            return wake;
        }

        private sealed class Wake(Clock clock, ITimer timer) : ITimer
        {
            public DateTimeOffset Due { get; private set; } = DateTimeOffset.MaxValue;

            public void Schedule(TimeSpan dueTime)
            {
                lock (clock._wakes)
                {
                    clock._wakes.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan)
                        return;
                    Due = clock.GetUtcNow() + dueTime;
                    clock._wakes.Add(this);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Schedule(dueTime);
                return timer.Change(dueTime, period);
            }

            public void Dispose()
            {
                lock (clock._wakes)
                    clock._wakes.Remove(this);
                timer.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class CapturingLogger : ILogger<XbrlFilingsClient>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                    return [.. _warnings];
            }
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel != LogLevel.Warning)
                return;
            lock (_warnings)
                _warnings.Add(formatter(state, exception));
        }
    }
}
