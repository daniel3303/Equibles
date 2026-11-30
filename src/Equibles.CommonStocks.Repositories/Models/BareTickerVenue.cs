using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>
/// A verified listing outside the US that uses a bare ticker no US listing answers, with the MIC:TICKER spelling
/// that reads it and its issuer's name, since a short ticker often belongs to different companies abroad.
/// </summary>
public sealed record BareTickerVenue(string Symbol, string IssuerName, EquityListing Listing);
