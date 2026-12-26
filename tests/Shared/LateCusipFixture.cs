using System.Globalization;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.Data.Models;
using Microsoft.VisualBasic.FileIO;

namespace Equibles.TestSupport;

/// <summary>
/// Rows of the SEC 13F archives for some replaced numbers and those after them, with the stored split
/// ratios of their issuers and the figures they must give.
/// </summary>
internal static class LateCusipFixture
{
    public sealed record Candidate(string Key, LateCusipCandidate Number);

    public sealed record SplitRow(string Key, string Ticker, StockSplit Split);

    public static List<CusipArchiveFiling> Filings() =>
        Read("rows.csv")
            .Select(row => new CusipArchiveFiling
            {
                Cusip = row["Cusip"],
                AccessionNumber = row["AccessionNumber"],
                FilerCik = row["FilerCik"],
                ReportDate = Day(row["ReportDate"]),
                FilingDate = Day(row["FilingDate"]),
                IsAmendment = bool.Parse(row["IsAmendment"]),
                IsRestated = bool.Parse(row["IsRestated"]),
                PositionsRead = bool.Parse(row["PositionsRead"]),
                Shares = Count(row["Shares"]),
                FiledValue = Count(row["FiledValue"]),
                TitleOfClass = row["TitleOfClass"] == "" ? null : row["TitleOfClass"],
            })
            .ToList();

    public static List<Candidate> Candidates() =>
        Read("candidates.csv")
            .Select(row => new Candidate(
                row["Key"],
                new LateCusipCandidate(
                    row["Cusip"],
                    Day(row["LastSettledOn"]),
                    Day(row["QuarterBefore"]),
                    Day(row["QuarterAfter"]),
                    row["Chain"]
                        .Split(' ')
                        .Select(number => number.Split('@'))
                        .Select(number => new ChainedCusip(number[0], Day(number[1])))
                        .ToList()
                )
            ))
            .ToList();

    /// <summary>The split events the rule receives, by candidate.</summary>
    public static ILookup<string, LateCusipSplitEvent> SplitEvents() =>
        Read("splits.csv")
            .ToLookup(
                row => row["Key"],
                row => new LateCusipSplitEvent(
                    Day(row["EffectiveDate"]),
                    Number(row["Numerator"]) / Number(row["Denominator"]),
                    row["Evidence"] == "Confirmed"
                )
            );

    /// <summary>The split rows those events are read from, on no listing yet.</summary>
    public static List<SplitRow> SplitRows() =>
        Read("stock_splits.csv")
            .Select(row => new SplitRow(
                row["Key"],
                row["Ticker"],
                new StockSplit
                {
                    EffectiveDate = Day(row["EffectiveDate"]),
                    Numerator = Number(row["Numerator"]),
                    Denominator = Number(row["Denominator"]),
                    Source = Enum.Parse<StockSplitSource>(row["Source"]),
                    ShareCountEvidence =
                        row["ShareCountEvidence"] == ""
                            ? null
                            : Enum.Parse<StockSplitShareCountEvidence>(row["ShareCountEvidence"]),
                }
            ))
            .ToList();

    /// <summary>One text for each quarter-end expected, every column by name.</summary>
    public static List<string> Expected() =>
        Read("expected.csv").Select(row => Line(column => row[column], row.Keys)).ToList();

    /// <summary>A quarter-end found, in the form of <see cref="Expected"/>.</summary>
    /// <param name="value">The value found for a column.</param>
    public static string Line(string key, string cusip, Func<string, object> value) =>
        Line(
            column =>
                column switch
                {
                    "Key" => key,
                    "Cusip" => cusip,
                    _ => Text(value(column)),
                },
            Read("expected.csv")[0].Keys
        );

    private static string Line(Func<string, string> text, IEnumerable<string> columns) =>
        string.Join(' ', columns.Select(column => $"{column}={text(column)}"));

    private static string Text(object value) =>
        value switch
        {
            null => "",
            bool flag => flag ? "true" : "false",
            decimal number => ((double)number).ToString("F4", CultureInfo.InvariantCulture),
            DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

    private static DateOnly Day(string text) =>
        DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static long? Count(string text) =>
        text == "" ? null : long.Parse(text, CultureInfo.InvariantCulture);

    private static List<Dictionary<string, string>> Read(string name)
    {
        using var parser = new TextFieldParser(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Holdings", "LateCusip", name)
        );
        parser.SetDelimiters(",");
        var columns = parser.ReadFields();
        var rows = new List<Dictionary<string, string>>();
        while (!parser.EndOfData)
            rows.Add(
                columns
                    .Zip(parser.ReadFields())
                    .ToDictionary(field => field.First, field => field.Second)
            );
        return rows;
    }
}
