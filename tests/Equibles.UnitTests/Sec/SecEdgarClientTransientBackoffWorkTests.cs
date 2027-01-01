using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

// What a caller may run while one of its requests waits out a transient failure, and when it may not.
public class SecEdgarClientTransientBackoffWorkTests
{
    private const string Cik = "0001234567";
    private const string Accession = "0001234567-24-000001";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly double[] NineRequests = [0, 2, 6, 14, 30, 62, 126, 254, 510];

    private readonly BackoffClock _clock = new(
        new DateTimeOffset(2026, 1, 14, 17, 0, 0, TimeSpan.Zero)
    );
    private readonly ILogger<SecEdgarClient> _logger = Substitute.For<ILogger<SecEdgarClient>>();
    private readonly List<double> _runs = [];

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(null)]
    public async Task Request_EightTransientFailures_RunsTheWorkInEveryWaitAndKeepsEachBackoff(
        HttpStatusCode? status
    )
    {
        var handler = new Handler(_clock) { Fail = n => n <= 8 ? Failure(status) : null };

        using (Scope(Record))
            (await Read(handler)).Should().Be("body");

        handler.At.Should().Equal(NineRequests);
        // At once in every wait, then every ten seconds while more than that is left.
        _runs.Take(12).Should().Equal(0, 2, 6, 14, 24, 30, 40, 50, 60, 62, 72, 82);
        _runs.Zip(_runs.Skip(1), (a, b) => b - a).Max().Should().Be(10);
        _runs.Should().HaveCount(NineRequests.Zip(NineRequests.Skip(1), Waits).Sum());

        static int Waits(double from, double to) => (int)Math.Ceiling((to - from) / 10);

        // The scope is over, so the next failure waits alone.
        _runs.Clear();
        await Read(new Handler(_clock) { Fail = n => n <= 2 ? Failure(status) : null });
        _runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Request_FailedResponse_IsDisposedBeforeTheWorkRuns()
    {
        var failed = new TrackedResponse();
        var handler = new Handler(_clock) { Fail = n => n == 1 ? failed : null };
        var disposed = false;

        using (
            Scope(() =>
            {
                disposed = failed.IsDisposed;
                return Task.CompletedTask;
            })
        )
            await Read(handler);

        disposed.Should().BeTrue();
    }

    // The poll and the reads the work makes hit the same outage. They wait as usual, one after the other,
    // and never start the work a second time.
    [Fact]
    public async Task Request_TheWorksOwnRequestsFail_TheyWaitWithoutRunningIt()
    {
        var nested = new Handler(_clock) { Fail = n => n <= 3 ? Failure() : null };
        var handler = new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null };

        using (
            Scope(async () =>
            {
                _runs.Add(_clock.Elapsed.TotalSeconds);
                await Read(nested);
            })
        )
            await Read(handler);

        nested.At.Should().Equal(0, 2, 6, 14);
        _runs.Should().Equal(0);
        // The work outlasted the two-second wait. The retry follows it at once, with no second wait.
        handler.At.Should().Equal(0, 14);
    }

    [Fact]
    public async Task Request_TheWorkThrows_IsLoggedAndTheRequestKeepsItsAttemptsAndWaits()
    {
        var handler = new Handler(_clock) { Fail = n => n <= 4 ? Failure() : null };

        using (Scope(() => throw new InvalidOperationException("poll failed")))
            (await Read(handler)).Should().Be("body");

        handler.At.Should().Equal(0, 2, 6, 14, 30);
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Is<InvalidOperationException>(failure => failure != null),
                Arg.Any<Func<object, Exception, string>>()
            );
    }

    // A time-out inside the work is no shutdown. Only the request's own tokens end its wait.
    [Fact]
    public async Task Request_TheWorkTimesOut_TheRequestGoesOn()
    {
        var handler = new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null };

        using (Scope(() => throw new TaskCanceledException("timeout")))
            (await Read(handler)).Should().Be("body");
    }

    // Nothing may carry on after the process ran out of memory, so that failure is never logged away.
    [Fact]
    public async Task Request_TheWorkRunsOutOfMemory_EndsWithThatFailureAndFreesTheScope()
    {
        // Thrown by hand, so no memory is exhausted.
        var outOfMemory = new OutOfMemoryException("simulated");
        var handler = new Handler(_clock) { Fail = _ => Failure() };
        var isOutOfMemory = true;

        using var work = Scope(() => isOutOfMemory ? throw outOfMemory : Record());
        var read = () => Read(handler);

        (await read.Should().ThrowAsync<OutOfMemoryException>())
            .Which.Should()
            .BeSameAs(outOfMemory);
        handler.At.Should().Equal(0);

        isOutOfMemory = false;
        await Read(new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null });
        _runs.Should().Equal(0);
    }

    [Fact]
    public async Task Request_TheWorkFailsAsTheCallerStops_IsStoppedWithoutAWarningAndFreesTheScope()
    {
        using var caller = new CancellationTokenSource();
        var handler = new Handler(_clock) { Fail = _ => Failure() };

        using var work = Scope(() =>
        {
            if (caller.IsCancellationRequested)
                return Record();
            caller.Cancel();
            throw new InvalidOperationException("poll failed");
        });
        var read = () => Read(handler, caller: caller.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.At.Should().Equal(0);
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Is<InvalidOperationException>(failure => failure != null),
                Arg.Any<Func<object, Exception, string>>()
            );

        await Read(new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null });
        _runs.Should().Equal(0);
    }

    [Fact]
    public async Task Request_TheWorkIsCancelledByAStop_EndsWithThatCancellation()
    {
        using var caller = new CancellationTokenSource();
        var cancelled = new OperationCanceledException("stopped");
        var handler = new Handler(_clock) { Fail = _ => Failure() };

        using var work = Scope(() =>
        {
            caller.Cancel();
            throw cancelled;
        });
        var read = () => Read(handler, caller: caller.Token);

        (await read.Should().ThrowAsync<OperationCanceledException>())
            .Which.Should()
            .BeSameAs(cancelled);
        handler.At.Should().Equal(0);
    }

    public enum Stop
    {
        Host,
        Caller,
        Scope,
    }

    [Theory]
    [InlineData(Stop.Host)]
    [InlineData(Stop.Caller)]
    [InlineData(Stop.Scope)]
    public async Task Request_StoppedWhileTheWorkRetries_EndsBothAtOnce(Stop stop)
    {
        using var host = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var scope = new CancellationTokenSource();
        var source = stop switch
        {
            Stop.Host => host,
            Stop.Caller => caller,
            _ => scope,
        };
        var handler = new Handler(_clock) { Fail = _ => Failure() };
        var nested = new Handler(_clock)
        {
            Fail = n =>
            {
                if (n == 2)
                    source.Cancel();
                return Failure();
            },
        };

        using var work = SecEdgarClient.RunDuringTransientBackoffs(
            () => Read(nested, host.Token),
            Interval,
            scope.Token
        );
        var read = () => Read(handler, host.Token, caller.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.At.Should().ContainSingle();
        nested.At.Should().HaveCount(2);
    }

    [Fact]
    public async Task Request_StoppedDuringTheWait_EndsWithoutAnotherRequest()
    {
        using var caller = new CancellationTokenSource();
        var handler = new Handler(_clock) { Fail = _ => Failure() };
        _clock.OnWait = () =>
        {
            if (_clock.Elapsed >= TimeSpan.FromSeconds(24))
                caller.Cancel();
        };

        using var work = Scope(Record);
        var read = () => Read(handler, caller: caller.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.At.Should().Equal(0, 2, 6, 14);
    }

    [Fact]
    public async Task Request_StoppedWhileItsFailedResponseIsDisposed_NeverStartsTheWork()
    {
        using var caller = new CancellationTokenSource();
        var failed = new TrackedResponse(caller.Cancel);
        var handler = new Handler(_clock) { Fail = _ => failed };

        using var work = Scope(Record);
        var read = () => Read(handler, caller: caller.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        _runs.Should().BeEmpty();
        handler.At.Should().ContainSingle();
    }

    // The 16-second wait begins at 14 s. The work takes 5.999 s of it, and the ten-second timer after it
    // wakes 2 ms late, 1 ms past the deadline.
    [Fact]
    public async Task Request_TimerWakesPastTheDeadline_RetriesAtOnceInsteadOfRunningTheWork()
    {
        var handler = new Handler(_clock) { Fail = n => n <= 4 ? Failure() : null };
        _clock.OnWait = () =>
        {
            if (_clock.Elapsed == TimeSpan.FromSeconds(29.999))
                _clock.Advance(TimeSpan.FromMilliseconds(2));
        };

        using (
            Scope(() =>
            {
                Record();
                if (_clock.Elapsed == TimeSpan.FromSeconds(14))
                    _clock.Advance(TimeSpan.FromSeconds(5.999));
                return Task.CompletedTask;
            })
        )
            await Read(handler);

        _runs.Should().Equal(0, 2, 6, 14);
        handler.At.Should().Equal(0, 2, 6, 14, 30.001);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Request_RateLimited_NeverRunsTheWork(HttpStatusCode status)
    {
        var handler = new Handler(_clock)
        {
            Fail = n =>
            {
                if (n > 1)
                    return null;
                var response = Failure(status);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(
                    TimeSpan.FromMilliseconds(1000)
                );
                response.Content = new StringContent("Request Rate Threshold Exceeded");
                return response;
            },
        };

        using (Scope(Record))
            await Read(handler);

        handler.At.Should().HaveCount(2);
        _runs.Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveSlice_ServerErrorInsideAStoppedScope_NeitherRunsTheWorkNorStops()
    {
        using var stopping = new CancellationTokenSource();
        var handler = new Handler(_clock)
        {
            Fail = n =>
            {
                if (n > 1)
                    return null;
                var response = Failure();
                response.Headers.RetryAfter = new RetryConditionHeaderValue(
                    TimeSpan.FromSeconds(1)
                );
                return response;
            },
            Body =
                "{\"cik\":\"1234567\",\"filings\":{\"recent\":{\"accessionNumber\":[],\"filingDate\":[],\"reportDate\":[],\"form\":[],\"primaryDocument\":[]},\"files\":[]}}",
        };

        using (SecEdgarClient.RunDuringTransientBackoffs(Record, Interval, stopping.Token))
        {
            stopping.Cancel();
            await Client(handler)
                .EnumerateArchiveSlice(
                    new([Cik], ["10-K"], new(2024, 1, 1), new(2024, 12, 31)),
                    new SecArchiveSliceOptions(),
                    new(),
                    Substitute.For<ISecArchiveSliceStorage>()
                );
            // The slice's own opt-out ends with it.
            var read = () => Read(new Handler(_clock) { Fail = _ => null });
            await read.Should().ThrowAsync<OperationCanceledException>();
        }

        handler.At.Count.Should().BeGreaterThan(1);
        _runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Request_NoWaitAsked_NeverRunsTheWork()
    {
        var handler = new Handler(_clock)
        {
            Fail = n =>
            {
                if (n > 1)
                    return null;
                var response = Failure();
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return response;
            },
        };

        using (Scope(Record))
            await Read(handler);

        handler.At.Should().Equal(0, 0);
        _runs.Should().BeEmpty();
    }

    // Work the caller left running keeps the captured scope. Once that is disposed it waits like anyone else.
    [Fact]
    public async Task Request_LeftRunningPastItsScope_NeverRunsTheWork()
    {
        var release = new TaskCompletionSource();
        var handler = new Handler(_clock) { Fail = n => n <= 2 ? Failure() : null };
        Task<string> leaked;

        using (Scope(Record))
            leaked = ReadAfter(release.Task, handler);
        release.SetResult();

        (await leaked).Should().Be("body");
        handler.At.Should().Equal(0, 2, 6);
        _runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Request_LeftRunningByTheWork_NeverRunsTheWork()
    {
        var release = new TaskCompletionSource();
        var leakedHandler = new Handler(_clock) { Fail = n => n <= 2 ? Failure() : null };
        Task<string> leaked = null;

        using var work = Scope(() =>
        {
            _runs.Add(_clock.Elapsed.TotalSeconds);
            leaked ??= ReadAfter(release.Task, leakedHandler);
            return Task.CompletedTask;
        });
        await Read(new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null });
        release.SetResult();

        (await leaked).Should().Be("body");
        _runs.Should().Equal(0);
    }

    [Fact]
    public async Task Scope_DisposedInsideAnother_GivesTheOuterWorkBack()
    {
        var outer = 0;
        var inner = 0;

        using (Scope(() => Task.FromResult(outer++)))
        {
            using (Scope(() => Task.FromResult(inner++)))
                await Read(new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null });
            await Read(new Handler(_clock) { Fail = n => n <= 1 ? Failure() : null });
        }

        (outer, inner).Should().Be((1, 1));
    }

    // What tells a filing processor that another pass may have stored its filing meanwhile.
    [Fact]
    public async Task TransientBackoffRuns_CountsOnlyTheRunsOfTheCallersOwnScope()
    {
        var inside = -1;

        using (
            Scope(() =>
            {
                inside = SecEdgarClient.TransientBackoffRuns;
                return Task.CompletedTask;
            })
        )
        {
            await Read(new Handler(_clock) { Fail = _ => null });
            SecEdgarClient.TransientBackoffRuns.Should().Be(0);

            await Read(new Handler(_clock) { Fail = n => n <= 2 ? Failure() : null });
            SecEdgarClient.TransientBackoffRuns.Should().Be(2);
        }

        inside.Should().Be(0);
        await Read(new Handler(_clock) { Fail = n => n <= 2 ? Failure() : null });
        SecEdgarClient.TransientBackoffRuns.Should().Be(0);
    }

    [Fact]
    public void Scope_Disposed_ACapturedContextNoLongerHoldsTheWork()
    {
        var (context, owner) = CaptureInsideAScope();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        owner.IsAlive.Should().BeFalse();
        GC.KeepAlive(context);
    }

    // On its own frame, so no local of the test keeps the owner alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ExecutionContext Context, WeakReference Owner) CaptureInsideAScope()
    {
        var owner = new List<string>();
        using (Scope(() => Task.FromResult(owner.Count)))
            return (ExecutionContext.Capture(), new WeakReference(owner));
    }

    // The date EDGAR names is read against the client's own clock, which runs months behind the real one here.
    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Request_RetryAfterADate_WaitsUntilThatDateOnTheClientsClock(
        HttpStatusCode status
    )
    {
        var handler = new Handler(_clock)
        {
            Fail = n =>
            {
                if (n > 1)
                    return null;
                var response = Failure(status);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(
                    _clock.GetUtcNow().AddSeconds(7)
                );
                return response;
            },
        };

        await Read(handler);

        handler.At.Should().Equal(0, 7);
    }

    // A clock set back mid-wait must not stretch the wait.
    [Fact]
    public async Task Request_WallClockSetBackDuringTheWait_KeepsTheBackoff()
    {
        var handler = new Handler(_clock) { Fail = n => n <= 5 ? Failure() : null };
        _clock.OnWait = () => _clock.WallOffset = TimeSpan.FromHours(-1);

        using (Scope(Record))
            await Read(handler);

        handler.At.Should().Equal(0, 2, 6, 14, 30, 62);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RunDuringTransientBackoffs_IntervalThatWouldSpin_IsRefused(int seconds)
    {
        var open = () =>
            SecEdgarClient.RunDuringTransientBackoffs(
                () => Task.CompletedTask,
                TimeSpan.FromSeconds(seconds),
                CancellationToken.None
            );

        open.Should().Throw<ArgumentOutOfRangeException>();
    }

    private Task Record()
    {
        _runs.Add(_clock.Elapsed.TotalSeconds);
        return Task.CompletedTask;
    }

    private static IDisposable Scope(Func<Task> work) =>
        SecEdgarClient.RunDuringTransientBackoffs(work, Interval, CancellationToken.None);

    private static HttpResponseMessage Failure(
        HttpStatusCode? status = HttpStatusCode.BadGateway
    ) =>
        status is { } code
            ? new HttpResponseMessage(code)
            : throw new HttpRequestException("reset", new SocketException());

    private async Task<string> ReadAfter(Task signal, Handler handler)
    {
        await signal;
        return await Read(handler);
    }

    // Each read has a client of its own, as each DI scope does.
    private Task<string> Read(
        Handler handler,
        CancellationToken host = default,
        CancellationToken caller = default
    ) => Client(handler, host).GetDocumentContent(Accession, Cik, caller);

    private SecEdgarClient Client(Handler handler, CancellationToken host = default)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(host);
        return new SecEdgarClient(
            new RateLimiter(_clock, 10_000, TimeSpan.FromSeconds(1)),
            new HttpClient(handler),
            _logger,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "1",
                        ["Sec:ArchiveRequestsPerSecond"] = "1000",
                    }
                )
                .Build(),
            lifetime,
            _clock
        );
    }

    private sealed class Handler(BackoffClock clock) : HttpMessageHandler
    {
        /// <summary>The failure of the nth request, null when it succeeds.</summary>
        public Func<int, HttpResponseMessage> Fail { get; init; }
        public string Body { get; init; } = "body";
        public List<double> At { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            At.Add(clock.Elapsed.TotalSeconds);
            return Task.FromResult(
                Fail(At.Count)
                    ?? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(Body, Encoding.UTF8, "application/json"),
                    }
            );
        }
    }

    private sealed class TrackedResponse(Action onDispose = null)
        : HttpResponseMessage(HttpStatusCode.BadGateway)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            onDispose?.Invoke();
            base.Dispose(disposing);
        }
    }
}
