using Equibles.CommonStocks.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Contracts;

/// <summary>
/// Optional reader of the insider dealings disclosed outside the US, for <c>GetInsiderTransactions</c> on a listing
/// outside the US. SEC Forms 4 and 5 cover US listings only; a deployment that holds other regimes' registers
/// registers one source, which picks the regimes a listing reads (by the listing's country, or by the company's
/// identity for a register that identifies companies by LEI or ISIN, wherever the listing trades) and answers a
/// listing no regime covers itself, naming what is covered. The ticker or the company name never picks a regime.
///
/// Nothing is registered by default and none is required: without a source, a <c>MIC:TICKER</c> symbol is answered
/// that only US listings are covered, never with an empty list that would read as no dealings.
/// </summary>
public interface IListingInsiderSource
{
    /// <summary>
    /// The answer for one listing outside the US, in Markdown: its transactions as each regime that covers it states
    /// them, newest first and naming the regime, or the monthly totals when <see cref="ListingInsiderQuery.MonthlyTotals"/>
    /// asks for them. A filter or a request a regime cannot answer is refused in the answer, never ignored.
    /// </summary>
    Task<string> Read(ListingInsiderQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// A sentence naming the company's listings outside the US that a covered regime reads, for a US read that finds no
    /// Form 4 or 5 rows (a foreign private issuer files none), or <c>null</c> when it has none. The listings come from the
    /// listing registry, never from the ticker text.
    /// </summary>
    Task<string> ListingsElsewhere(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    );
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
/// <param name="MonthlyTotals">
/// <c>true</c> to read the monthly totals per reporting body a regime states, paged by <paramref name="MaxResults"/> and
/// <paramref name="Offset"/>, instead of the transactions.
/// </param>
public sealed record ListingInsiderQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int MaxResults,
    int Offset,
    DateOnly? FromDate,
    DateOnly? ToDate,
    string TransactionType,
    string InsiderName,
    bool MonthlyTotals = false
);
