namespace Equibles.Sec.HostedService.Contracts;

/// <summary>
/// Process-wide word from the live filing scraper to background archive work: when it may run, and
/// which issuers it must leave alone. The live side only ever announces; it never waits here.
/// </summary>
public interface ISecArchiveWorkSignal
{
    /// <summary>Holds archive work back until <see cref="CompleteInitialFreshPass"/>.</summary>
    void BeginDiscovery();

    /// <summary>Every company the cycle first discovered has had its fresh pass.</summary>
    void CompleteInitialFreshPass();

    /// <summary>
    /// False until the first <see cref="CompleteInitialFreshPass"/>. A host that runs neither the
    /// filing scraper nor makes that call itself never admits archive work.
    /// </summary>
    bool IsInitialized { get; }

    /// <summary>Holds archive work back while later fresh filings are looked for and read.</summary>
    IDisposable EnterFreshWork();

    /// <summary>A full pass owns these issuers until disposed; their archive slices stop.</summary>
    IDisposable ClaimIssuer(IEnumerable<string> ciks);

    Task WaitUntilAvailableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Admits a slice of one issuer; null while a full pass owns it. The permit makes the slice
    /// wait through live work for up to <paramref name="longestPause"/>, then stop.
    /// </summary>
    SecArchiveWorkPermit TryEnterArchive(string cik, TimeSpan longestPause);
}
