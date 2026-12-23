namespace Equibles.Integrations.EquiblesApi.Models;

public record DeviceSignInPoll(DeviceSignInStatus Status, AccountTokens Tokens = null);
