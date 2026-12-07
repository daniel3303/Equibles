namespace Equibles.Integrations.EquiblesApi.Configuration;

// Where a self-hosted install reads its prices, dividends and splits: the user's Equibles account, reached with an
// API key or the access token the "Connect" sign-in stores.
public class EquiblesApiOptions
{
    public const string SectionName = "EquiblesApi";

    // The client id every self-hosted install signs in as; the account server knows no other for this flow.
    public const string SelfHostedClientId = "equibles-self-hosted";

    // Syncs prices, dividends and splits from the install's Equibles account; false turns the sync off.
    public bool Enabled { get; set; } = true;

    public string ApiKey { get; set; }

    // Docker Compose passes an unset variable as an empty string, which reads as the default here.
    public string ApiBaseUrl
    {
        get => OrDefault(_apiBaseUrl, "https://api.equibles.com");
        set => _apiBaseUrl = value;
    }

    // The account server that issues device codes and tokens (the OAuth issuer).
    public string AccountBaseUrl
    {
        get => OrDefault(_accountBaseUrl, "https://equibles.com");
        set => _accountBaseUrl = value;
    }

    // The tickers to sync. Empty falls back to Worker:TickersToSync.
    public List<string> Tickers { get; set; } = [];

    // Mirrors every US listing of the install, from the market's daily file, in place of the tickers above. Needs the
    // Pro plan; on another plan the install keeps syncing its tickers.
    public bool WholeMarket { get; set; }

    // Other markets the whole-market sync mirrors as well, as ISO country codes such as GB or JP: every verified
    // listing of the install's catalog in each, from that market's daily file. Each country's first sync reads every
    // listing's history, so name only the markets wanted.
    public List<string> WholeMarketCountries { get; set; } = [];

    // The most requests the whole-market sync spends in one UTC day. Its first sync reads each listing's history,
    // about 8 requests a listing, so it takes a few days at this pace; later days cost a few thousand.
    public int WholeMarketDailyRequests { get; set; } = 20_000;

    // Requests left unspent each day, so the install never uses up the daily limit the account's own API and AI
    // assistant calls share with it.
    public int QuotaReserve { get; set; } = 10;

    private string _apiBaseUrl;
    private string _accountBaseUrl;

    private static string OrDefault(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().TrimEnd('/');
}
