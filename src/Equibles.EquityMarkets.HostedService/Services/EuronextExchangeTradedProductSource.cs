using System.Text.Json;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Euronext;

namespace Equibles.EquityMarkets.HostedService.Services;

// Euronext's exchange-traded funds, commodities and notes, read from each market's own product list and reconciled
// under their own source key; FIRDS states the product and its issuer, the list states the line and its currency.
public class EuronextExchangeTradedProductSource(EuronextDirectoryClient directoryClient)
    : IExchangeTradedProductDirectorySource
{
    public const string Key = "euronext-etp";
    private const string CodePrefix = "euronext-";

    public string SourceKey => Key;

    public bool Supports(EquityMarket market) => Market(market) != null;

    public async Task<EquityMarketDirectorySnapshot> CaptureProducts(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        var euronext =
            Market(market)
            ?? throw new InvalidOperationException(
                $"{market?.Code} has no Euronext product list that is read."
            );
        var list = await directoryClient.GetExchangeTradedProducts(euronext, cancellationToken);
        var rows = new List<EquityMarketDirectoryRow>();
        // A row on a venue no read list claims is a line nobody carries, counted so the change shows in every pass.
        var excluded = list.UnclaimedRows;
        foreach (var listing in list.Listings)
        {
            // A venue the market's list covers but the catalog stores no line on (Amsterdam's ALXA) cannot be carried.
            if (!market.Contains(listing.MarketIdentifierCode))
            {
                excluded++;
                continue;
            }
            rows.Add(
                new EquityMarketDirectoryRow
                {
                    Isin = listing.Isin,
                    MarketIdentifierCode = listing.MarketIdentifierCode,
                    Symbol =
                        EquityMarketDirectorySymbol.Normalize(listing.Symbol)
                        ?? throw new InvalidDataException(
                            "Euronext product symbol has no valid listed spelling."
                        ),
                    Name = listing.Name,
                    // The list's own token, never FIRDS's notional currency, which can differ from the quoted line.
                    ReportedCurrency = listing.ReportedCurrency,
                    SourceUrl = listing.SourceUrl,
                }
            );
        }
        return new EquityMarketDirectorySnapshot
        {
            EvidenceSource = $"euronext-{euronext.Slug}-etf-list-v1",
            SourceUrl = list.SourceUrl,
            CapturedAt = list.CapturedAt,
            // Parsed rows only, without the capture time: evidence is stored once per distinct payload, and the served
            // pages carry live prices, so raw bodies or a timestamp would store the whole list again on every pass.
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    list.SourceUrl,
                    list.GatewayUrl,
                    list.TotalRecords,
                    list.SiblingMarketRows,
                    list.UnclaimedRows,
                    Excluded = excluded,
                    list.Listings,
                }
            ),
            Excluded = excluded,
            Rows = rows,
            // A complete list whose every row another read market's own list states proves this market lists no product
            // line, so its last lines may be withdrawn; one unclaimed row leaves the empty capture refused.
            ProvesNoListing =
                list.Listings.Count == 0 && list.UnclaimedRows == 0 && list.SiblingMarketRows > 0,
        };
    }

    // Euronext's issuer code names the fund's sponsor, shared by every fund it runs (three Amundi funds with three LEIs
    // all state 120277), so it cannot key an issuer; the fund's own LEI from FIRDS does, as on every product source.
    public Task<EquityMarketDirectoryProduct> Resolve(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        CancellationToken cancellationToken
    )
    {
        if (firds?.Lei == null)
            throw new InvalidDataException(
                "Euronext product rows carry no issuer identity; FIRDS must state the product issuer's LEI."
            );
        return Task.FromResult(
            new EquityMarketDirectoryProduct
            {
                SourceIssuerIdentifier = firds.Lei,
                Name = row.Name,
                SourceUrl = row.SourceUrl,
                ReportedCurrency = row.ReportedCurrency,
                Evidence = new
                {
                    row.Isin,
                    row.MarketIdentifierCode,
                    row.Symbol,
                    row.Name,
                    row.ReportedCurrency,
                    FirdsLei = firds.Lei,
                    FirdsCfi = firds.Cfi,
                },
            }
        );
    }

    private static EuronextMarket Market(EquityMarket market) =>
        market?.DirectorySource == EuronextEquityMarketDirectorySource.Key
        && market.Code.StartsWith(CodePrefix, StringComparison.Ordinal)
        && EuronextMarket.FromSlug(market.Code[CodePrefix.Length..])
            is { ListsProducts: true } euronext
            ? euronext
            : null;
}
