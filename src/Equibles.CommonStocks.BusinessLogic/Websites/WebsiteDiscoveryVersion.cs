namespace Equibles.CommonStocks.BusinessLogic.Websites;

/// <summary>
/// Version of the website discovery rules. Bump it when a source's rules change in a way that
/// makes websites it stored earlier suspect: every stored website below it is re-checked once
/// through <see cref="IWebsiteSource.FindReplacements"/>.
/// </summary>
public static class WebsiteDiscoveryVersion
{
    // 1: filing website extraction stopped taking a third party's site named next to the
    // company's own ("our website and Amazon.com", a transfer agent's "Its website is").
    // 2: a website whose registrable domain another issuer's website shares is re-read, as a
    // proxy-voting platform or a retailer can be: the company's own annual report naming its site
    // on another domain moves it, and its own filings disowning it without naming another clear it
    // once the host's other holders moved away.
    // 3: filing extraction skips an address a chunk's end cuts off, and Wikidata moves a stored
    // site it lists only in other languages to the English one of the same name on another host.
    public const int Current = 3;

    /// <summary>
    /// The oldest version whose stored website the current rules change only when it shares its
    /// host (<see cref="WebsiteSourceStock.SharesWebsiteHost"/>): one judged at or after it that
    /// holds its host alone is stamped <see cref="Current"/> without asking a source. Set it to
    /// <see cref="Current"/> when a bump changes the rules for every website.
    /// </summary>
    public const int UnsharedSettledFrom = 3;
}
