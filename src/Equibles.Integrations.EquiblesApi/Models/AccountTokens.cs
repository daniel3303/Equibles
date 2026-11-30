namespace Equibles.Integrations.EquiblesApi.Models;

public class AccountTokens
{
    public string AccessToken { get; set; }
    public DateTime AccessTokenExpiresAt { get; set; }

    // Rolls on every refresh: the previous one stops working once the new one is issued.
    public string RefreshToken { get; set; }
}
