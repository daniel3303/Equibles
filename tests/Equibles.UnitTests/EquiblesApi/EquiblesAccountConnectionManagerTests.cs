using Equibles.Data;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.EquiblesApi.Data;
using Equibles.EquiblesApi.Data.Models;
using Equibles.EquiblesApi.Repositories;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;

namespace Equibles.UnitTests.EquiblesApi;

// The install's sign-in to its Equibles account: completing a device code, and keeping the access token current.
public class EquiblesAccountConnectionManagerTests : IDisposable
{
    private static readonly InMemoryDatabaseRoot Root = new();
    private readonly EquiblesFinancialDbContext _context = new(
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), Root)
            .Options,
        new IModuleConfiguration[]
        {
            new Equibles.CommonStocks.Data.CommonStocksModuleConfiguration(),
            new EquiblesApiModuleConfiguration(),
        }
    );
    private readonly IEquiblesAccountClient _accountClient =
        Substitute.For<IEquiblesAccountClient>();

    public void Dispose() => _context.Dispose();

    private EquiblesAccountConnectionManager Manager() =>
        new(new EquiblesAccountConnectionRepository(_context), _accountClient);

    private async Task<EquiblesAccountConnection> Seed(EquiblesAccountConnection connection)
    {
        _context.Add(connection);
        await _context.SaveChangesAsync();
        return connection;
    }

    [Fact]
    public async Task An_approved_code_stores_the_tokens_and_ends_the_wait()
    {
        await Seed(
            new EquiblesAccountConnection
            {
                PendingDeviceCode = "dc-1",
                PendingUserCode = "ABCD-EFGH",
                PendingExpiresAt = DateTime.UtcNow.AddMinutes(9),
            }
        );
        _accountClient
            .PollSignIn("dc-1", Arg.Any<CancellationToken>())
            .Returns(
                new DeviceSignInPoll(
                    DeviceSignInStatus.Approved,
                    new AccountTokens
                    {
                        AccessToken = "at-1",
                        AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1),
                        RefreshToken = "rt-1",
                    }
                )
            );

        var status = await Manager().CompleteSignIn(CancellationToken.None);

        status.Should().Be(DeviceSignInStatus.Approved);
        var connection = await _context.Set<EquiblesAccountConnection>().SingleAsync();
        connection.IsConnected.Should().BeTrue();
        connection.AccessToken.Should().Be("at-1");
        connection.ConnectedAt.Should().NotBeNull();
        connection.PendingDeviceCode.Should().BeNull();
        connection.PendingUserCode.Should().BeNull();
    }

    [Fact]
    public async Task A_code_past_its_expiry_ends_without_asking_the_account_server()
    {
        await Seed(
            new EquiblesAccountConnection
            {
                PendingDeviceCode = "dc-1",
                PendingExpiresAt = DateTime.UtcNow.AddSeconds(-1),
            }
        );

        var status = await Manager().CompleteSignIn(CancellationToken.None);

        status.Should().Be(DeviceSignInStatus.Expired);
        await _accountClient.DidNotReceiveWithAnyArgs().PollSignIn(default, default);
        (await _context.Set<EquiblesAccountConnection>().SingleAsync())
            .PendingDeviceCode.Should()
            .BeNull();
    }

    [Fact]
    public async Task A_token_close_to_expiry_is_refreshed_and_the_rolled_refresh_token_kept()
    {
        await Seed(
            new EquiblesAccountConnection
            {
                AccessToken = "at-old",
                AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(2),
                RefreshToken = "rt-old",
                ConnectedAt = DateTime.UtcNow.AddDays(-3),
            }
        );
        _accountClient
            .Refresh("rt-old", Arg.Any<CancellationToken>())
            .Returns(
                new AccountTokens
                {
                    AccessToken = "at-new",
                    AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1),
                    RefreshToken = "rt-new",
                }
            );

        var token = await Manager().GetAccessToken(CancellationToken.None);

        token.Should().Be("at-new");
        var connection = await _context.Set<EquiblesAccountConnection>().SingleAsync();
        connection
            .RefreshToken.Should()
            .Be("rt-new", "the account server stops honouring the previous one");
    }

    [Fact]
    public async Task A_current_token_is_used_without_a_refresh()
    {
        await Seed(
            new EquiblesAccountConnection
            {
                AccessToken = "at-1",
                AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(40),
                RefreshToken = "rt-1",
            }
        );

        (await Manager().GetAccessToken(CancellationToken.None)).Should().Be("at-1");
        await _accountClient.DidNotReceiveWithAnyArgs().Refresh(default, default);
    }

    [Fact]
    public async Task A_refused_refresh_disconnects_the_install_and_says_why()
    {
        await Seed(
            new EquiblesAccountConnection
            {
                AccessToken = "at-old",
                AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(-5),
                RefreshToken = "rt-old",
            }
        );
        _accountClient.Refresh("rt-old", Arg.Any<CancellationToken>()).Returns((AccountTokens)null);

        var token = await Manager().GetAccessToken(CancellationToken.None);

        token.Should().BeNull();
        var connection = await _context.Set<EquiblesAccountConnection>().SingleAsync();
        connection.IsConnected.Should().BeFalse();
        connection.LastError.Should().Be(EquiblesAccountConnectionManager.RevokedMessage);
    }
}
