using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Equibles.Integrations.EquiblesApi;

// Signs a self-hosted install in to an Equibles account with a device code: the install shows a code, the user
// approves it on equibles.com, and the install's poll then receives a renewable, read-only access token. No redirect
// reaches the install, so it works from any LAN or http address.
public class EquiblesAccountClient : IEquiblesAccountClient
{
    private const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private const string Scope = "api offline_access";

    private readonly HttpClient _httpClient;
    private readonly EquiblesApiOptions _options;

    public EquiblesAccountClient(HttpClient httpClient, IOptions<EquiblesApiOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<DeviceCodeGrant> StartSignIn(CancellationToken cancellationToken)
    {
        var (ok, body) = await Post(
            "/connect/device",
            new Dictionary<string, string>
            {
                ["client_id"] = EquiblesApiOptions.SelfHostedClientId,
                ["scope"] = Scope,
            },
            cancellationToken
        );
        var response = EquiblesApiClient.Parse<TokenEndpointResponse>(body);
        if (!ok || string.IsNullOrEmpty(response?.DeviceCode))
            throw new EquiblesApiException(
                400,
                response?.ErrorDescription ?? "The account server refused to start the sign-in."
            );
        return new DeviceCodeGrant
        {
            DeviceCode = response.DeviceCode,
            UserCode = response.UserCode,
            VerificationUri = response.VerificationUri,
            VerificationUriComplete = response.VerificationUriComplete ?? response.VerificationUri,
            ExpiresAt = DateTime.UtcNow.AddSeconds(
                response.ExpiresIn > 0 ? response.ExpiresIn : 600
            ),
            IntervalSeconds = response.Interval > 0 ? response.Interval : 5,
        };
    }

    public async Task<DeviceSignInPoll> PollSignIn(
        string deviceCode,
        CancellationToken cancellationToken
    )
    {
        var (ok, body) = await Post(
            "/connect/token",
            new Dictionary<string, string>
            {
                ["grant_type"] = DeviceCodeGrantType,
                ["device_code"] = deviceCode,
                ["client_id"] = EquiblesApiOptions.SelfHostedClientId,
            },
            cancellationToken
        );
        var response = EquiblesApiClient.Parse<TokenEndpointResponse>(body);
        if (ok && !string.IsNullOrEmpty(response?.AccessToken))
            return new DeviceSignInPoll(DeviceSignInStatus.Approved, Tokens(response));
        return new DeviceSignInPoll(
            response?.Error switch
            {
                "authorization_pending" => DeviceSignInStatus.Pending,
                "slow_down" => DeviceSignInStatus.SlowDown,
                "access_denied" => DeviceSignInStatus.Denied,
                // An unknown or used device code can't be approved any more either.
                _ => DeviceSignInStatus.Expired,
            }
        );
    }

    public async Task<AccountTokens> Refresh(
        string refreshToken,
        CancellationToken cancellationToken
    )
    {
        var (ok, body) = await Post(
            "/connect/token",
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = EquiblesApiOptions.SelfHostedClientId,
            },
            cancellationToken
        );
        var response = EquiblesApiClient.Parse<TokenEndpointResponse>(body);
        if (ok && !string.IsNullOrEmpty(response?.AccessToken))
            return Tokens(response);
        // invalid_grant is final; anything else (a 5xx) is worth retrying later.
        if (response?.Error == "invalid_grant")
            return null;
        throw new HttpRequestException(
            $"The account server could not refresh the sign-in: {response?.Error ?? "no answer"}."
        );
    }

    private static AccountTokens Tokens(TokenEndpointResponse response) =>
        new()
        {
            AccessToken = response.AccessToken,
            AccessTokenExpiresAt = DateTime.UtcNow.AddSeconds(
                response.ExpiresIn > 0 ? response.ExpiresIn : 3600
            ),
            RefreshToken = response.RefreshToken,
        };

    private async Task<(bool Ok, string Body)> Post(
        string path,
        Dictionary<string, string> form,
        CancellationToken cancellationToken
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.AccountBaseUrl + path)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.UserAgent.ParseAdd(EquiblesApiClient.UserAgent);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode >= 500)
            throw new HttpRequestException(
                $"The account server answered {(int)response.StatusCode}.",
                null,
                response.StatusCode
            );
        return (
            response.IsSuccessStatusCode,
            await response.Content.ReadAsStringAsync(cancellationToken)
        );
    }

    // The device authorization and token endpoint answers (RFC 8628, RFC 6749), in their snake_case wire names.
    private class TokenEndpointResponse
    {
        [JsonProperty("device_code")]
        public string DeviceCode { get; set; }

        [JsonProperty("user_code")]
        public string UserCode { get; set; }

        [JsonProperty("verification_uri")]
        public string VerificationUri { get; set; }

        [JsonProperty("verification_uri_complete")]
        public string VerificationUriComplete { get; set; }

        [JsonProperty("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonProperty("interval")]
        public int Interval { get; set; }

        [JsonProperty("access_token")]
        public string AccessToken { get; set; }

        [JsonProperty("refresh_token")]
        public string RefreshToken { get; set; }

        [JsonProperty("error")]
        public string Error { get; set; }

        [JsonProperty("error_description")]
        public string ErrorDescription { get; set; }
    }
}
