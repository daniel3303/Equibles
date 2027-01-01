using Equibles.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Worker;

public class OutboundHostGateTests
{
    private static OutboundHostGate Gate(
        int minIntervalMs = 0,
        int cooldownMinutes = 180,
        TimeProvider timeProvider = null
    ) =>
        new(
            Options.Create(
                new OutboundHostGateOptions
                {
                    MinIntervalMilliseconds = minIntervalMs,
                    CooldownMinutes = cooldownMinutes,
                }
            ),
            NullLogger<OutboundHostGate>.Instance,
            timeProvider ?? TimeProvider.System
        );

    [Fact]
    public async Task NoCooldown_WaitForTurn_Completes()
    {
        var gate = Gate();

        gate.IsCoolingDown("https://acme.com/investors").Should().BeFalse();
        await gate.WaitForTurn("https://acme.com/investors", CancellationToken.None);
    }

    [Fact]
    public async Task AfterRateLimited_WaitForTurn_ThrowsCoolingDown()
    {
        var gate = Gate();
        gate.RecordRateLimited("https://acme.com/investors");

        var act = () => gate.WaitForTurn("https://acme.com/ir", CancellationToken.None);

        await act.Should().ThrowAsync<HostCoolingDownException>();
    }

    [Fact]
    public void Cooldown_IsKeyedByRegistrableDomain_SoSubdomainsShareIt()
    {
        // A 1015 ban is per Cloudflare zone (apex), so cooling down a subdomain must cool down the
        // apex and its other subdomains too.
        var gate = Gate();
        gate.RecordRateLimited("https://investors.bjs.com/events");

        gate.IsCoolingDown("https://bjs.com/anything").Should().BeTrue();
        gate.IsCoolingDown("https://ir.bjs.com/x").Should().BeTrue();
        gate.IsCoolingDown("https://other.com/x").Should().BeFalse();
    }

    [Theory]
    [InlineData(
        "http://www.amada.co.jp/english/index.html",
        "https://ir.amada.co.jp/ir/",
        "https://www.toei-anim.co.jp/"
    )]
    [InlineData(
        "https://www.example.com.cn/",
        "https://ir.example.com.cn/",
        "https://www.another.com.cn/"
    )]
    [InlineData("https://home.kepco.co.kr/", "https://kepco.co.kr/", "https://www.kt.co.kr/")]
    [InlineData(
        "https://www.hdfc.bank.in/",
        "https://hdfc.bank.in/investors",
        "https://www.icici.bank.in/"
    )]
    [InlineData(
        "https://www.acme.com.au/investors",
        "https://acme.com.au/",
        "https://www.other.com.au/"
    )]
    public void Cooldown_UnderACountryCodeSecondLevel_ParksOnlyThatCompany(
        string blocked,
        string sameCompany,
        string neighbour
    )
    {
        // Keyed on the shared public suffix, one walled Japanese site parked every .co.jp issuer.
        var gate = Gate();
        gate.RecordRateLimited(blocked);

        gate.IsCoolingDown(sameCompany).Should().BeTrue();
        gate.IsCoolingDown(neighbour).Should().BeFalse();
    }

    [Fact]
    public void Cooldown_OnAHostingPlatform_ParksThePlatform()
    {
        // The platform's own servers refused us, whichever customer's name they answered under.
        var gate = Gate();
        gate.RecordRateLimited("https://d2ghdaxqb194v2.cloudfront.net/deck.pdf");

        gate.IsCoolingDown("https://dd7pmep5szm19.cloudfront.net/call.mp3").Should().BeTrue();
    }

    [Fact]
    public void Cooldown_OnATwoLetterTopLevelDomain_StillCoversTheSiteAndItsSubdomains()
    {
        var gate = Gate();
        gate.RecordRateLimited("https://www.investis.co/ir");

        gate.IsCoolingDown("https://ir.investis.co/x").Should().BeTrue();
        gate.IsCoolingDown("https://www.other.co/x").Should().BeFalse();
    }

    [Fact]
    public async Task ParkUntil_ParksTheHostAndItsSubdomainsUntilThatTime()
    {
        var gate = Gate();
        var until = DateTimeOffset.UtcNow.AddMinutes(20);

        gate.ParkUntil("https://www.acme.com/", until);

        gate.IsCoolingDown("https://ir.acme.com/x").Should().BeTrue();
        gate.IsCoolingDown("https://other.com/x").Should().BeFalse();
        (await CooldownEnd(gate, "https://acme.com/")).Should().Be(until);
    }

    [Fact]
    public async Task ParkUntil_KeepsALongerCooldownAlreadyInForce()
    {
        var gate = Gate(cooldownMinutes: 180);
        gate.RecordRateLimited("https://acme.com/");
        var rateLimitedUntil = await CooldownEnd(gate, "https://acme.com/");

        gate.ParkUntil("https://acme.com/", DateTimeOffset.UtcNow.AddMinutes(20));

        (await CooldownEnd(gate, "https://acme.com/")).Should().Be(rateLimitedUntil);
    }

    [Fact]
    public async Task ParkUntil_ExtendsAShorterPark()
    {
        var gate = Gate();
        var later = DateTimeOffset.UtcNow.AddMinutes(60);
        gate.ParkUntil("https://acme.com/", DateTimeOffset.UtcNow.AddMinutes(20));

        gate.ParkUntil("https://acme.com/", later);

        (await CooldownEnd(gate, "https://acme.com/")).Should().Be(later);
    }

    [Fact]
    public async Task RecordRateLimited_KeepsALongerPark()
    {
        var gate = Gate(cooldownMinutes: 30);
        var restored = DateTimeOffset.UtcNow.AddMinutes(120);
        gate.ParkUntil("https://acme.com/", restored);

        gate.RecordRateLimited("https://acme.com/");

        (await CooldownEnd(gate, "https://acme.com/")).Should().Be(restored);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ParkUntil_ATimeNotInTheFuture_ParksNothing(int minutesFromNow)
    {
        var gate = Gate();

        gate.ParkUntil("https://acme.com/", DateTimeOffset.UtcNow.AddMinutes(minutesFromNow));

        gate.IsCoolingDown("https://acme.com/").Should().BeFalse();
    }

    [Fact]
    public void ParkUntil_UnparseableUrl_DoesNotThrow()
    {
        var gate = Gate();

        gate.ParkUntil("not a url", DateTimeOffset.UtcNow.AddMinutes(20));

        gate.IsCoolingDown("not a url").Should().BeFalse();
    }

    // The end a parked host refuses requests until, as the refusal states it.
    private static async Task<DateTimeOffset> CooldownEnd(OutboundHostGate gate, string url)
    {
        var act = () => gate.WaitForTurn(url, CancellationToken.None);
        return (await act.Should().ThrowAsync<HostCoolingDownException>()).Which.Until;
    }

    [Fact]
    public void RecordRateLimited_ZeroOrUnparseableUrl_DoesNotThrow()
    {
        var gate = Gate();

        gate.RecordRateLimited("not a url");
        gate.IsCoolingDown("not a url").Should().BeFalse();
    }

    [Fact]
    public async Task WaitForTurn_RateLimitedDuringThrottleDelay_ThrowsCoolingDown()
    {
        var clock = new FakeTimeProvider();
        var gate = Gate(minIntervalMs: 200, cooldownMinutes: 180, timeProvider: clock);
        await gate.WaitForTurn("https://ir.acme.com/events", CancellationToken.None);

        var secondTurn = gate.WaitForTurn("https://www.acme.com/news", CancellationToken.None);
        secondTurn.IsCompleted.Should().BeFalse();

        gate.RecordRateLimited("https://ir.acme.com/events");
        var cooldownEnd = clock.GetUtcNow().AddMinutes(180);
        clock.Advance(TimeSpan.FromMilliseconds(200));

        (await RefusalOf(secondTurn)).Until.Should().Be(cooldownEnd);
    }

    [Fact]
    public async Task WaitForTurn_ParkedDuringThrottleDelay_ThrowsCoolingDownWithoutAdvancingLastRequest()
    {
        var clock = new FakeTimeProvider();
        var gate = Gate(minIntervalMs: 800, cooldownMinutes: 180, timeProvider: clock);
        await gate.WaitForTurn("https://ir.acme.com/events", CancellationToken.None);

        var secondTurn = gate.WaitForTurn("https://www.acme.com/news", CancellationToken.None);
        secondTurn.IsCompleted.Should().BeFalse();

        var parkUntil = clock.GetUtcNow().AddMilliseconds(1200);
        gate.ParkUntil("https://ir.acme.com/events", parkUntil);

        clock.Advance(TimeSpan.FromMilliseconds(799));
        secondTurn.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        (await RefusalOf(secondTurn)).Until.Should().Be(parkUntil);

        clock.Advance(TimeSpan.FromMilliseconds(399));
        gate.IsCoolingDown("https://www.acme.com/after").Should().BeTrue();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        gate.IsCoolingDown("https://www.acme.com/after").Should().BeFalse();

        // Only 400ms after the refusal: had the refused turn advanced LastRequest, this one would wait.
        var thirdTurn = gate.WaitForTurn("https://www.acme.com/after", CancellationToken.None);
        thirdTurn.IsCompletedSuccessfully.Should().BeTrue();
        await thirdTurn;
    }

    // Bounded in real time, so a turn that never ends fails the test instead of hanging the run.
    private static async Task<HostCoolingDownException> RefusalOf(Task turn)
    {
        var act = () => turn.WaitAsync(TimeSpan.FromSeconds(10));
        return (await act.Should().ThrowAsync<HostCoolingDownException>()).Which;
    }

    [Fact]
    public async Task ConcurrentExtendAndCooldownChecks_PreserveMonotonicCooldown()
    {
        var gate = Gate(minIntervalMs: 0, cooldownMinutes: 1);
        var baseUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        var maxUntil = baseUntil.AddSeconds(500);
        gate.ParkUntil("https://acme.com/", baseUntil);

        using var cts = new CancellationTokenSource();

        var writers = Enumerable
            .Range(0, 4)
            .Select(worker =>
                Task.Run(() =>
                {
                    for (var step = 1; step <= 500; step++)
                    {
                        gate.ParkUntil("https://ir.acme.com/events", baseUntil.AddSeconds(step));
                        gate.ParkUntil("https://www.acme.com/news", baseUntil.AddSeconds(-30));
                        if (step % 25 == worker)
                            gate.RecordRateLimited("https://acme.com/");
                    }
                })
            )
            .ToArray();

        var readers = Enumerable
            .Range(0, 4)
            .Select(_ =>
                Task.Run(async () =>
                {
                    var lastSeen = baseUntil;
                    while (!cts.IsCancellationRequested)
                    {
                        gate.IsCoolingDown("https://acme.com/").Should().BeTrue();

                        var ex = await Assert.ThrowsAsync<HostCoolingDownException>(() =>
                            gate.WaitForTurn("https://www.acme.com/", CancellationToken.None)
                        );
                        ex.Until.Offset.Should().Be(TimeSpan.Zero);
                        ex.Until.Should().BeOnOrAfter(lastSeen);
                        ex.Until.Should().BeOnOrBefore(maxUntil);
                        lastSeen = ex.Until;
                    }
                })
            )
            .ToArray();

        await Task.WhenAll(writers);
        cts.Cancel();
        await Task.WhenAll(readers);

        (await CooldownEnd(gate, "https://acme.com/")).Should().Be(maxUntil);
    }
}
