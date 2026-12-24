using System.Globalization;
using Equibles.Integrations.Lse.Models;
using Equibles.Integrations.Lse.Xlsx;

namespace Equibles.Integrations.Lse;

// Reads one sheet of the exchange's instrument list. Each sheet states its own as-at date and how many instruments it
// holds, so a truncated or re-shaped workbook is refused instead of read as a shorter market.
public static class LseInstrumentListParser
{
    public const string SharesSheet = "1.1 Shares";
    public const string ExchangeTradedFundsSheet = "1.3 ETFs";
    public const string ExchangeTradedCommoditiesSheet = "2.2 ETCs";
    public const string ExchangeTradedNotesSheet = "2.3 ETNs";
    private const string AsAtPrefix = "As at ";
    private const string CountPrefix = "Number of Instruments:";
    private const string SegmentCodeColumn = "Market Segment Code";

    private static readonly string[] Columns =
    [
        "TIDM",
        "Issuer Name",
        "Instrument Name",
        "ISIN",
        "MiFIR Identifier Code",
        "Trading Currency",
        "LSE Market",
    ];

    private static readonly string[] AsAtFormats = ["d MMMM yyyy", "dd MMMM yyyy"];

    public static LseInstrumentList Read(
        byte[] workbook,
        long maxPartBytes,
        string sheet = SharesSheet
    ) => Read(workbook, maxPartBytes, [sheet]);

    // Several sheets of one workbook as one list: each sheet must state and hold its own count, the list's count is
    // their sum, and its as-at date is the earliest any of them states, so a stale sheet is never read as current.
    public static LseInstrumentList Read(
        byte[] workbook,
        long maxPartBytes,
        IReadOnlyList<string> sheets
    )
    {
        if (sheets is not { Count: > 0 })
            throw new ArgumentException("Name at least one sheet.", nameof(sheets));
        using var document = XlsxWorkbook.Open(workbook, maxPartBytes);
        var lists = sheets.Select(sheet => ReadSheet(document.ReadSheet(sheet), sheet)).ToList();
        return new LseInstrumentList
        {
            AsAt = lists.Min(list => list.AsAt),
            StatedCount = lists.Sum(list => list.StatedCount),
            Instruments = lists.SelectMany(list => list.Instruments).ToList(),
        };
    }

    public static LseInstrumentList ReadDirectory(byte[] workbook, long maxPartBytes)
    {
        using var document = XlsxWorkbook.Open(workbook, maxPartBytes);
        return ReadDirectory(document, document.ReadSheet);
    }

    internal static LseInstrumentList ReadDirectory(
        XlsxWorkbook document,
        Func<string, IReadOnlyList<XlsxRow>> readReceiptSheet
    )
    {
        var shares = ReadSheet(document.ReadSheet(SharesSheet), SharesSheet);
        shares.ReceiptObservations = ObserveReceipts(document, readReceiptSheet);
        return shares;
    }

    private static LseReceiptObservations ObserveReceipts(
        XlsxWorkbook document,
        Func<string, IReadOnlyList<XlsxRow>> readReceiptSheet
    )
    {
        string sheet = null;
        try
        {
            var sheets = document.SheetNames().ToList();
            var receiptSheets = sheets.Where(IsReceiptSheet).ToList();
            if (receiptSheets.Count != 1)
                throw new InvalidDataException(
                    $"London instrument list has {receiptSheets.Count} depositary receipt sheets. "
                        + $"Workbook sheets: {string.Join(", ", sheets)}."
                );
            sheet = receiptSheets[0];
            var receipts = ReadSheet(readReceiptSheet(sheet), sheet, requireSegmentCode: true);
            return new LseReceiptObservations(sheet, receipts, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A missing or unreadable observation sheet must not prevent the shares refresh.
            return new LseReceiptObservations(sheet, null, exception.Message);
        }
    }

    private static bool IsReceiptSheet(string name)
    {
        var label = name.Trim();
        if (label.StartsWith("1.2 ", StringComparison.Ordinal))
            label = label[4..].TrimStart();
        return label.ToUpperInvariant()
            is "DRS"
                or "GDRS"
                or "DEPOSITARY RECEIPTS"
                or "DEPOSITORY RECEIPTS"
                or "GLOBAL DEPOSITARY RECEIPTS"
                or "GLOBAL DEPOSITORY RECEIPTS";
    }

    private static LseInstrumentList ReadSheet(
        IReadOnlyList<XlsxRow> rows,
        string sheet,
        bool requireSegmentCode = false
    )
    {
        var header =
            rows.FirstOrDefault(row =>
                Columns.All(column =>
                    row.Cells.Any(cell =>
                        string.Equals(cell?.Trim(), column, StringComparison.Ordinal)
                    )
                )
            )
            ?? throw new InvalidDataException(
                $"London instrument list has no header row on sheet {sheet}; the workbook has changed shape."
            );
        var headings = header.Cells.Select(cell => cell?.Trim()).ToList();
        var segmentCodeColumn = headings.IndexOf(SegmentCodeColumn);
        if (requireSegmentCode && segmentCodeColumn < 0)
            throw new InvalidDataException(
                $"London instrument list has no {SegmentCodeColumn} column on sheet {sheet}."
            );
        var columns = Columns.ToDictionary(
            column => column,
            column => headings.IndexOf(column),
            StringComparer.Ordinal
        );
        var preamble = rows.Where(row => row.Number < header.Number).ToList();
        var list = new LseInstrumentList
        {
            AsAt = ReadAsAt(preamble, sheet),
            StatedCount = ReadStatedCount(preamble, sheet),
        };
        list.Instruments = rows.Where(row => row.Number > header.Number)
            .Select(row => Instrument(row, columns, segmentCodeColumn))
            .Where(instrument => instrument.Isin.Length > 0)
            .ToList();
        if (list.Instruments.Count != list.StatedCount)
            throw new InvalidDataException(
                $"London instrument list states {list.StatedCount} instruments on sheet {sheet} and holds {list.Instruments.Count}."
            );
        return list;
    }

    private static LseInstrument Instrument(
        XlsxRow row,
        IReadOnlyDictionary<string, int> columns,
        int segmentCodeColumn
    )
    {
        var lseMarket = Text(row, columns, "LSE Market");
        return new LseInstrument
        {
            Tidm = Text(row, columns, "TIDM"),
            IssuerName = Text(row, columns, "Issuer Name"),
            InstrumentName = Text(row, columns, "Instrument Name"),
            Isin = Text(row, columns, "ISIN"),
            MifirIdentifier = Text(row, columns, "MiFIR Identifier Code"),
            MarketSegmentCode = segmentCodeColumn >= 0 ? row.Cell(segmentCodeColumn).Trim() : null,
            TradingCurrency = Text(row, columns, "Trading Currency"),
            LseMarket = lseMarket,
            MarketIdentifierCode = LseMarketSegments.TryResolve(lseMarket),
        };
    }

    private static string Text(
        XlsxRow row,
        IReadOnlyDictionary<string, int> columns,
        string column
    ) => row.Cell(columns[column]).Trim();

    private static DateOnly ReadAsAt(IEnumerable<XlsxRow> preamble, string sheet)
    {
        var stated = Find(preamble, AsAtPrefix);
        if (
            stated != null
            && DateOnly.TryParseExact(
                stated[AsAtPrefix.Length..].Trim(),
                AsAtFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var asAt
            )
        )
            return asAt;
        throw new InvalidDataException(
            $"London instrument list does not state a readable as-at date on sheet {sheet}."
        );
    }

    private static int ReadStatedCount(IEnumerable<XlsxRow> preamble, string sheet)
    {
        var stated = Find(preamble, CountPrefix);
        if (
            stated != null
            && int.TryParse(
                stated[CountPrefix.Length..].Trim(),
                NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out var count
            )
            && count > 0
        )
            return count;
        throw new InvalidDataException(
            $"London instrument list does not state how many instruments sheet {sheet} holds."
        );
    }

    private static string Find(IEnumerable<XlsxRow> rows, string prefix) =>
        rows.SelectMany(row => row.Cells)
            .Select(cell => cell?.Trim())
            .FirstOrDefault(cell =>
                cell != null && cell.StartsWith(prefix, StringComparison.Ordinal)
            );
}
