using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>The US listing a request named by its <see cref="UsListingId"/>, with the days that are its own.</summary>
public sealed record NamedUsLine(EquityIssuer Stock, EquityListing Listing, UsListingDays Days);
