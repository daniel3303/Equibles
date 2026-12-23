namespace Equibles.Core.Contracts;

/// <summary>What an issuer's recent filings say about dividends on the common shares a listing trades.</summary>
public enum FiledDividends
{
    /// <summary>
    /// Nothing is known: no operating report of the issuer is on record for the period read, or the
    /// listing is not shown to trade its common shares.
    /// </summary>
    Unknown,

    /// <summary>Its reports are on record and state no dividend on its common shares.</summary>
    NoneFiled,

    /// <summary>Its reports state a dividend on its common shares.</summary>
    CommonDividendsFiled,
}
