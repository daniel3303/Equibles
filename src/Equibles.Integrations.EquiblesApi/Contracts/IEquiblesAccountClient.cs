using Equibles.Integrations.EquiblesApi.Models;

namespace Equibles.Integrations.EquiblesApi.Contracts;

// The OAuth device authorization grant (RFC 8628) against the Equibles account server.
public interface IEquiblesAccountClient
{
    Task<DeviceCodeGrant> StartSignIn(CancellationToken cancellationToken);

    Task<DeviceSignInPoll> PollSignIn(string deviceCode, CancellationToken cancellationToken);

    // Null when the account server no longer honours the refresh token (revoked, expired or already rolled).
    Task<AccountTokens> Refresh(string refreshToken, CancellationToken cancellationToken);
}
