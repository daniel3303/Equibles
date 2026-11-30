using Equibles.Core.AutoWiring;
using Equibles.EquiblesApi.Data.Models;
using Equibles.EquiblesApi.Repositories;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.BusinessLogic;

// Signs the install in to an Equibles account with a device code and keeps its access token current. The web starts
// and completes the sign-in; only the worker refreshes, because a refresh token rolls on use and a second refresher
// would spend the token the first one stored.
[Service]
public class EquiblesAccountConnectionManager
{
    public const string RevokedMessage =
        "Your Equibles account no longer accepts this install's sign-in. Connect it again on this page.";

    // Refreshed this long before it expires, so a token never lapses in the middle of a sync.
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly EquiblesAccountConnectionRepository _repository;
    private readonly IEquiblesAccountClient _accountClient;

    public EquiblesAccountConnectionManager(
        EquiblesAccountConnectionRepository repository,
        IEquiblesAccountClient accountClient
    )
    {
        _repository = repository;
        _accountClient = accountClient;
    }

    public Task<EquiblesAccountConnection> Get(CancellationToken cancellationToken = default) =>
        _repository
            .GetAll()
            .OrderBy(connection => connection.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<DeviceCodeGrant> StartSignIn(CancellationToken cancellationToken)
    {
        var grant = await _accountClient.StartSignIn(cancellationToken);
        var connection = await Get(cancellationToken);
        if (connection == null)
        {
            connection = new EquiblesAccountConnection();
            _repository.Add(connection);
        }
        connection.PendingDeviceCode = grant.DeviceCode;
        connection.PendingUserCode = grant.UserCode;
        connection.PendingVerificationUri = grant.VerificationUriComplete;
        connection.PendingExpiresAt = grant.ExpiresAt;
        connection.PendingIntervalSeconds = grant.IntervalSeconds;
        connection.LastError = null;
        connection.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChanges();
        return grant;
    }

    // Asks the account server once whether the waiting code was answered; null when no sign-in is waiting.
    public async Task<DeviceSignInStatus?> CompleteSignIn(CancellationToken cancellationToken)
    {
        var connection = await Get(cancellationToken);
        if (connection?.PendingDeviceCode == null)
            return null;

        var status = DeviceSignInStatus.Expired;
        if (connection.PendingExpiresAt > DateTime.UtcNow)
        {
            var poll = await _accountClient.PollSignIn(
                connection.PendingDeviceCode,
                cancellationToken
            );
            status = poll.Status;
            if (status == DeviceSignInStatus.Approved)
                Store(connection, poll.Tokens);
        }
        if (
            status
            is DeviceSignInStatus.Approved
                or DeviceSignInStatus.Denied
                or DeviceSignInStatus.Expired
        )
        {
            connection.PendingDeviceCode = null;
            connection.PendingUserCode = null;
            connection.PendingVerificationUri = null;
            connection.PendingExpiresAt = null;
            connection.UpdatedAt = DateTime.UtcNow;
            await _repository.SaveChanges();
        }
        return status;
    }

    // Forgets the sign-in here; the account still lists the install on Connected Apps until it is revoked there.
    public async Task Disconnect(CancellationToken cancellationToken)
    {
        var connections = await _repository.GetAll().ToListAsync(cancellationToken);
        _repository.Delete(connections);
        await _repository.SaveChanges();
    }

    // The bearer for the next API call, refreshed when close to expiry; null when the install is not signed in or the
    // account revoked it.
    public async Task<string> GetAccessToken(CancellationToken cancellationToken)
    {
        var connection = await Get(cancellationToken);
        if (connection is not { IsConnected: true })
            return null;
        if (
            connection.AccessToken != null
            && connection.AccessTokenExpiresAt > DateTime.UtcNow.Add(RefreshMargin)
        )
            return connection.AccessToken;

        var tokens = await _accountClient.Refresh(connection.RefreshToken, cancellationToken);
        if (tokens == null)
        {
            connection.AccessToken = null;
            connection.AccessTokenExpiresAt = null;
            connection.RefreshToken = null;
            connection.LastError = RevokedMessage;
        }
        else
        {
            Store(connection, tokens);
        }
        connection.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChanges();
        return connection.AccessToken;
    }

    // Drops a rejected access token so the next call refreshes it.
    public async Task ForgetAccessToken(CancellationToken cancellationToken)
    {
        var connection = await Get(cancellationToken);
        if (connection == null)
            return;
        connection.AccessToken = null;
        connection.AccessTokenExpiresAt = null;
        connection.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChanges();
    }

    private static void Store(EquiblesAccountConnection connection, AccountTokens tokens)
    {
        connection.AccessToken = tokens.AccessToken;
        connection.AccessTokenExpiresAt = tokens.AccessTokenExpiresAt;
        // A refresh answer may omit the refresh token when the server does not roll it.
        connection.RefreshToken = tokens.RefreshToken ?? connection.RefreshToken;
        connection.ConnectedAt ??= DateTime.UtcNow;
        connection.LastError = null;
    }
}
