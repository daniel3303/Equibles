namespace Equibles.Integrations.EquiblesApi.Configuration;

// Where a self-hosted install reads its prices, dividends and splits: the user's Equibles account, reached with an
// API key or the access token the "Connect" sign-in stores.
public class EquiblesApiOptions
{
    public const string SectionName = "EquiblesApi";

    // The client id every self-hosted install signs in as; the account server knows no other for this flow.
    public const string SelfHostedClientId = "equibles-self-hosted";

    // Makes the install's Equibles account its price source in place of Yahoo.
    public bool Enabled { get; set; }

    public string ApiKey { get; set; }

    public string ApiBaseUrl { get; set; } = "https://api.equibles.com";

    // The account server that issues device codes and tokens (the OAuth issuer).
    public string AccountBaseUrl { get; set; } = "https://equibles.com";

    // The tickers to sync. Empty falls back to Worker:TickersToSync.
    public List<string> Tickers { get; set; } = [];

    // Requests left unspent each day, so the install never uses up the daily limit the account's own API and AI
    // assistant calls share with it.
    public int QuotaReserve { get; set; } = 10;
}
