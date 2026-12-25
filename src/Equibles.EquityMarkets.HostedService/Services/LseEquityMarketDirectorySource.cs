using System.Globalization;
using System.Text.Json;
using Equibles.CommonStocks.Repositories;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Lse;
using Equibles.Integrations.Lse.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services;

// London publishes one workbook that is both the directory and the product; the issuer identity comes from FIRDS.
public class LseEquityMarketDirectorySource(
    LseInstrumentListClient client,
    EquityDirectorySourceRecordRepository records
) : IEquityMarketDirectorySource
{
    public const string Key = "lse";
    private const int MappingVersion = 2;
    private const string ReceiptAdmissionReason =
        "Observation only. Receipt admission awaits verification of the exchange classifications.";

    public string SourceKey => Key;

    public bool Supports(EquityMarket market) =>
        market?.DirectorySource == Key && market.Contains("XLON");

    public async Task<EquityMarketDirectorySnapshot> Capture(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        var previous = await records
            .GetSnapshotStates()
            .AsNoTracking()
            .Where(row =>
                row.Source == Key
                && row.SourceRecordKey == LseInstrumentListClient.PublisherPage.AbsoluteUri
            )
            .Select(row => row.SourceRecord.PayloadJson)
            .SingleOrDefaultAsync(cancellationToken);
        var list = await client.GetDirectoryInstruments(cancellationToken);
        // The file's address no longer changes per publication, so a stale copy would otherwise reconcile an older
        // market and withdraw every share admitted since.
        if (PreviousAsAt(previous) is { } committed && list.AsAt < committed)
            throw new InvalidDataException(
                $"London instrument list as at {list.AsAt:yyyy-MM-dd} is older than the committed {committed:yyyy-MM-dd}."
            );
        var shares = list
            .Instruments.Where(row =>
                row.MifirIdentifier == "SHRS"
                && market.Contains(row.MarketIdentifierCode)
                && !string.IsNullOrWhiteSpace(row.Isin)
            )
            .ToList();
        var rows = new List<EquityMarketDirectoryRow>();
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        // A share line the adapter cannot carry is absent from the snapshot, and absence withdraws a listing, so
        // the count travels with the capture rather than living only in its payload.
        var excluded = list.Instruments.Count(row =>
            row.MifirIdentifier == "SHRS" && !market.Contains(row.MarketIdentifierCode)
        );
        foreach (var group in shares.GroupBy(row => (row.Isin, row.MarketIdentifierCode)))
        {
            var line = Primary(market, group.ToList());
            var symbol = line == null ? null : EquityMarketDirectorySymbol.Normalize(line.Tidm);
            if (symbol == null)
            {
                excluded += group.Count();
                continue;
            }
            if (!symbols.Add(line.MarketIdentifierCode + ":" + symbol))
                throw new InvalidDataException(
                    "London instrument list gives one symbol multiple security identities."
                );
            rows.Add(
                new EquityMarketDirectoryRow
                {
                    Isin = line.Isin,
                    MarketIdentifierCode = line.MarketIdentifierCode,
                    Symbol = symbol,
                    Name = line.IssuerName,
                    ReportedCurrency = line.TradingCurrency,
                    SourceUrl = RowUrl(list.PageUrl, line),
                }
            );
        }
        if (rows.Count == 0)
            throw new InvalidDataException(
                "London instrument list names no shares of this market."
            );
        var receipts = list.ReceiptObservations;
        return new EquityMarketDirectorySnapshot
        {
            EvidenceSource = "lse-instrument-list-v1",
            SourceUrl = list.PageUrl,
            CapturedAt = list.CapturedAt,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    MappingVersion,
                    list.PageUrl,
                    list.SourceUrl,
                    PublishedOn = list.PublishedOn.ToString("yyyy-MM-dd"),
                    AsAt = list.AsAt.ToString("yyyy-MM-dd"),
                    list.StatedCount,
                    list.CapturedAt,
                    Rows = list.Instruments.Count,
                    Shares = shares,
                    Listed = rows.Count,
                    Excluded = excluded,
                    ReceiptObservations = new
                    {
                        receipts.Sheet,
                        AsAt = receipts.List?.AsAt.ToString("yyyy-MM-dd"),
                        StatedCount = receipts.List?.StatedCount,
                        receipts.ReadError,
                        Rows = receipts.List?.Instruments.Select(instrument => new
                        {
                            Instrument = instrument,
                            AdmissionReason = ReceiptAdmissionReason,
                        }),
                    },
                }
            ),
            Rows = rows,
            Excluded = excluded,
        };
    }

    internal static DateOnly? PreviousAsAt(string payload)
    {
        if (payload == null)
            return null;
        using var document = JsonDocument.Parse(payload);
        return
            document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("AsAt", out var value)
            && value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(
                value.GetString(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var asAt
            )
            ? asAt
            : throw new InvalidDataException(
                "Stored London directory does not state the as-at date it was published for."
            );
    }

    public Task<EquityMarketDirectoryProduct> Resolve(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        CancellationToken cancellationToken
    )
    {
        if (firds?.Lei == null)
            throw new InvalidDataException(
                "London rows carry no issuer code; FIRDS must state the issuer LEI."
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
                },
            }
        );
    }

    // One security can hold several lines on one venue, a currency line per quotation and a line per share
    // register. The line quoted in the venue's own currency is the one its market data and the price provider
    // mean; when none or several are, the security is left out rather than resolved by preference.
    private static LseInstrument Primary(EquityMarket market, List<LseInstrument> lines)
    {
        if (lines.Count == 1)
            return lines[0];
        var quoted = lines
            .Where(row =>
                EquityQuotationUnits.TryResolve(row.TradingCurrency, out var currency, out _)
                && currency == market.Currency
            )
            .ToList();
        return quoted.Count == 1 ? quoted[0] : null;
    }

    // The workbook has no per-row page and its address carries an edition number, so a row is identified by the
    // publisher's stable page plus its ISIN and venue; the edition is kept in the snapshot payload.
    private static Uri RowUrl(Uri page, LseInstrument row) =>
        new(page, $"#{row.Isin}-{row.MarketIdentifierCode}");
}
