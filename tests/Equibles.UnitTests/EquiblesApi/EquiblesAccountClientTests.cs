using System.Net;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Models;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.EquiblesApi;

// The device sign-in (RFC 8628) against the account server, in the answers its endpoints send.
public class EquiblesAccountClientTests
{
    private readonly StubHttpHandler _handler = new();

    private EquiblesAccountClient Client() =>
        new(
            new HttpClient(_handler),
            Options.Create(
                new EquiblesApiOptions { AccountBaseUrl = "https://account.example.test" }
            )
        );

    [Fact]
    public async Task Starting_a_sign_in_asks_for_a_renewable_api_token_as_the_self_hosted_client()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"device_code":"dc-1","user_code":"ABCD-EFGH","verification_uri":"https://account.example.test/connect/verify","verification_uri_complete":"https://account.example.test/connect/verify?user_code=ABCD-EFGH","expires_in":600,"interval":5}"""
        );

        var grant = await Client().StartSignIn(CancellationToken.None);

        grant.DeviceCode.Should().Be("dc-1");
        grant.UserCode.Should().Be("ABCD-EFGH");
        grant.VerificationUriComplete.Should().EndWith("?user_code=ABCD-EFGH");
        grant.IntervalSeconds.Should().Be(5);
        grant.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(10), TimeSpan.FromMinutes(1));
        _handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be("https://account.example.test/connect/device");
        _handler
            .Bodies.Single()
            .Should()
            .Be("client_id=equibles-self-hosted&scope=api+offline_access");
    }

    [Theory]
    [InlineData("authorization_pending", DeviceSignInStatus.Pending)]
    [InlineData("slow_down", DeviceSignInStatus.SlowDown)]
    [InlineData("access_denied", DeviceSignInStatus.Denied)]
    [InlineData("expired_token", DeviceSignInStatus.Expired)]
    public async Task A_poll_before_approval_reports_where_the_sign_in_stands(
        string error,
        DeviceSignInStatus expected
    )
    {
        _handler.Answer(HttpStatusCode.BadRequest, $$"""{"error":"{{error}}"}""");

        var poll = await Client().PollSignIn("dc-1", CancellationToken.None);

        poll.Status.Should().Be(expected);
        poll.Tokens.Should().BeNull();
    }

    [Fact]
    public async Task An_approved_poll_carries_the_tokens()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"access_token":"at-1","token_type":"Bearer","expires_in":3600,"refresh_token":"rt-1"}"""
        );

        var poll = await Client().PollSignIn("dc-1", CancellationToken.None);

        poll.Status.Should().Be(DeviceSignInStatus.Approved);
        poll.Tokens.AccessToken.Should().Be("at-1");
        poll.Tokens.RefreshToken.Should().Be("rt-1");
        poll.Tokens.AccessTokenExpiresAt.Should()
            .BeCloseTo(DateTime.UtcNow.AddHours(1), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_refused_refresh_means_the_account_revoked_the_install()
    {
        _handler.Answer(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");

        (await Client().Refresh("rt-1", CancellationToken.None)).Should().BeNull();
    }

    // Only invalid_grant ends the connection; an outage or a challenge page is retried later.
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.Forbidden, "<html>blocked</html>")]
    public async Task A_refresh_the_server_could_not_answer_keeps_the_connection(
        HttpStatusCode status,
        string body
    )
    {
        _handler.Answer(status, body);

        var refresh = () => Client().Refresh("rt-1", CancellationToken.None);

        await refresh.Should().ThrowAsync<HttpRequestException>();
    }
}
