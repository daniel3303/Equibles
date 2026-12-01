namespace Equibles.Core.Contracts;

/// <summary>What an issuer's recent filings say about dividends on its common shares.</summary>
public enum FiledDividends
{
    /// <summary>No statement of the issuer is on record for the period read, so nothing is known.</summary>
    NoStatements,

    /// <summary>Its statements are on record and report no dividend on its common shares.</summary>
    NoneFiled,

    /// <summary>Its statements report a dividend on its common shares.</summary>
    CommonDividendsFiled,
}
