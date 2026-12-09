using Equibles.CommonStocks.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Contracts;

/// <summary>
/// Optional reader of the insider dealings one country's own regime discloses, for <c>GetInsiderTransactions</c> on a
/// listing outside the US. SEC Forms 4 and 5 cover US listings only; a deployment that holds another country's insider
/// register registers one source for it. The listing's country picks the source, never its ticker or name.
///
/// Nothing is registered by default and none is required: a <c>MIC:TICKER</c> symbol in a country no source covers is
/// answered that no insider regime is covered there, never with an empty list that would read as no dealings.
/// </summary>
public interface IListingInsiderSource
{
    /// <summary>The country whose listings this regime covers, as a listing stores it (ISO 3166 alpha-2, such as <c>CA</c>).</summary>
    string CountryCode { get; }

    /// <summary>
    /// The regime in a few words, such as <c>Canada (SEDI)</c>, which an answer for an uncovered country lists among
    /// what is covered.
    /// </summary>
    string RegimeName { get; }

    /// <summary>
    /// The answer for one listing in <see cref="CountryCode"/>: its transactions as the regime states them, newest
    /// first, in Markdown, naming the regime. A filter the regime cannot apply is refused in the answer, never ignored.
    /// </summary>
    Task<string> Read(ListingInsiderQuery query, CancellationToken cancellationToken = default);
}

/// <summary>One call for a listing outside the US, its arguments already validated and clamped as the US read clamps them.</summary>
/// <param name="Issuer">The company.</param>
/// <param name="Listing">The listing the caller named, active and verified.</param>
/// <param name="Symbol">The listing as <c>MIC:TICKER</c>.</param>
/// <param name="MaxResults">Rows per page.</param>
/// <param name="Offset">Rows to skip.</param>
/// <param name="FromDate">First transaction day, or <c>null</c>.</param>
/// <param name="ToDate">Last transaction day, or <c>null</c>.</param>
/// <param name="TransactionType">The caller's type filter as sent, or <c>null</c>; its words are the SEC codes.</param>
/// <param name="InsiderName">Words the insider's name must contain, or <c>null</c>.</param>
public sealed record ListingInsiderQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int MaxResults,
    int Offset,
    DateOnly? FromDate,
    DateOnly? ToDate,
    string TransactionType,
    string InsiderName
);
