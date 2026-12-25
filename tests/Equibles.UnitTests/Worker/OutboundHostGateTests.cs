using Equibles.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.Worker;

public class OutboundHostGateTests
{
    private static OutboundHostGate Gate(int minIntervalMs = 0, int cooldownMinutes = 180) =>
        new(
            Options.Create(
                new OutboundHostGateOptions
                {
                    MinIntervalMilliseconds = minIntervalMs,
                    CooldownMinutes = cooldownMinutes,
                }
            ),
            NullLogger<OutboundHostGate>.Instance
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
}
