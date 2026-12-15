using System.Text.Json;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Lse;
using Equibles.Integrations.Lse.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services;

// London's exchange-traded products, read from sheets of the instrument list its shares come from and reconciled under
// the source's own key; FIRDS states the product, its kind and its issuer, the sheet states the line. London quotes one
// product in several currencies (IWDA in dollars, SWDA in pence) and an investor holds one of them, so each currency
// line is its own listing, identified by ISIN, venue and the currency the sheet states, never collapsed as shares are.
public abstract class LseInstrumentListProductSource(
    LseInstrumentListClient client,
    EquityDirectorySourceRecordRepository records
) : IExchangeTradedProductDirectorySource
{
    public abstract string SourceKey { get; }

    // The sheets the source reads, from one download; every one must be present and count itself correctly.
    protected abstract IReadOnlyList<string> Sheets { get; }

    protected abstract string EvidenceSource { get; }

    // The products' name in messages and the payload property that holds the sheets' lines.
    protected abstract string Noun { get; }
    protected abstract string PayloadLines { get; }

    // Whether the sheets are the exchange's own commodity and note lists, which its rows then state.
    protected virtual bool ListsCommoditiesAndNotes => false;

    public bool Supports(EquityMarket market) =>
        market?.DirectorySource == LseEquityMarketDirectorySource.Key && market.Contains("XLON");

    public async Task<EquityMarketDirectorySnapshot> CaptureProducts(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        var previous = await CommittedPayload(cancellationToken);
        var list = await client.GetInstruments(Sheets, cancellationToken);
        // The file's address never changes, so a stale copy would reconcile an older list and withdraw newer lines.
        if (
            LseEquityMarketDirectorySource.PreviousAsAt(previous) is { } committed
            && list.AsAt < committed
        )
            throw new InvalidDataException(
                $"London {Noun} list as at {list.AsAt:yyyy-MM-dd} is older than the committed {committed:yyyy-MM-dd}."
            );
        // A capture states the whole list or throws; a malformed row never degrades into a shorter list.
        if (
            list.Instruments.Any(line =>
                !InternationalSecurityIdentifiers.IsValidIsin(line.Isin)
                || string.IsNullOrWhiteSpace(line.InstrumentName)
                || line.InstrumentName.Length > 500
            )
        )
            throw new InvalidDataException($"London {Noun} row has an unexpected shape.");
        // A line on a venue the catalog does not store, quoted in a currency no unit resolves, or stated twice in one
        // currency (no single line to key) cannot be carried; it is counted so the change shows in every pass.
        var keyed = list
            .Instruments.Where(line =>
                market.Contains(line.MarketIdentifierCode)
                && EquityQuotationUnits.TryResolve(line.TradingCurrency, out _, out _)
            )
            .GroupBy(LineIdentifier, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
        var excluded = list.Instruments.Count - keyed.Count;
        var rows = new List<EquityMarketDirectoryRow>();
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in keyed)
        {
            var symbol =
                EquityMarketDirectorySymbol.Normalize(line.Tidm)
                ?? throw new InvalidDataException(
                    $"London {Noun} mnemonic has no valid listed spelling."
                );
            if (!symbols.Add(line.MarketIdentifierCode + ":" + symbol))
                throw new InvalidDataException(
                    $"London {Noun} list gives one symbol multiple security identities."
                );
            var identifier = LineIdentifier(line);
            rows.Add(
                new EquityMarketDirectoryRow
                {
                    Isin = line.Isin,
                    MarketIdentifierCode = line.MarketIdentifierCode,
                    Symbol = symbol,
                    // The product the line trades; the issuer column names the company every product of it shares.
                    Name = line.InstrumentName,
                    ReportedCurrency = line.TradingCurrency,
                    SourceUrl = new(list.PageUrl, "#" + identifier),
                    SourceSecurityIdentifier = line.Isin,
                    SourceListingIdentifier = identifier,
                    ListedAsCommodityOrNote = ListsCommoditiesAndNotes,
                }
            );
        }
        if (rows.Count == 0)
            throw new InvalidDataException(
                $"London instrument list names no {Noun} of this market."
            );
        return new EquityMarketDirectorySnapshot
        {
            EvidenceSource = EvidenceSource,
            SourceUrl = list.PageUrl,
            CapturedAt = list.CapturedAt,
            // Without the capture time: evidence is stored once per distinct payload, so an unchanged list is kept once.
            PayloadJson = JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    ["PageUrl"] = list.PageUrl,
                    ["SourceUrl"] = list.SourceUrl,
                    ["PublishedOn"] = list.PublishedOn.ToString("yyyy-MM-dd"),
                    ["AsAt"] = list.AsAt.ToString("yyyy-MM-dd"),
                    ["StatedCount"] = list.StatedCount,
                    [PayloadLines] = list.Instruments,
                    ["Listed"] = rows.Count,
                    ["Excluded"] = excluded,
                }
            ),
            Rows = rows,
            Excluded = excluded,
        };
    }

    // The committed list, not a new download: the register's debt rows are then kept for exactly the lines a directory
    // pass reads next.
    public async Task<IReadOnlyCollection<string>> GetCommodityAndNoteIsins(
        CancellationToken cancellationToken
    )
    {
        if (
            !ListsCommoditiesAndNotes
            || await CommittedPayload(cancellationToken) is not { } committed
        )
            return [];
        using var payload = JsonDocument.Parse(committed);
        return
        [
            .. payload
                .RootElement.GetProperty(PayloadLines)
                .EnumerateArray()
                .Select(line => line.GetProperty(nameof(LseInstrument.Isin)).GetString())
                .Distinct(StringComparer.Ordinal),
        ];
    }

    private Task<string> CommittedPayload(CancellationToken cancellationToken) =>
        records
            .GetSnapshotStates()
            .AsNoTracking()
            .Where(row =>
                row.Source == SourceKey
                && row.SourceRecordKey == LseInstrumentListClient.PublisherPage.AbsoluteUri
            )
            .Select(row => row.SourceRecord.PayloadJson)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<EquityMarketDirectoryProduct> Resolve(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        CancellationToken cancellationToken
    )
    {
        if (firds?.Lei == null)
            throw new InvalidDataException(
                $"London {Noun} rows carry no issuer code; FIRDS must state the product's LEI."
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
                    row.SourceListingIdentifier,
                    FirdsLei = firds.Lei,
                    FirdsCfi = firds.Cfi,
                },
            }
        );
    }

    // The list never states one product twice in one currency on a venue, and a line keeps its ISIN, venue and currency
    // through a change of mnemonic; the stated token is kept as written, so a pence line and a pound line stay apart.
    internal static string LineIdentifier(LseInstrument line) =>
        $"{line.Isin}-{line.MarketIdentifierCode}-{line.TradingCurrency}";
}
