using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

namespace Equibles.Fred.HostedService.NewYorkFed;

internal static partial class NewYorkFedNowcastWorkbook
{
    internal const string StaffNowcast =
        "https://www.newyorkfed.org/medialibrary/Research/Interactives/Data/NowCast/downloads/New-York-Fed-Staff-Nowcast_download_data.xlsx";

    // This edition resumed live publication on September 8, 2023. Earlier dates in the workbook
    // are not evidence of publication. See https://libertystreeteconomics.newyorkfed.org/2023/09/reintroducing-the-new-york-fed-staff-nowcast/
    private static readonly DateOnly FirstLiveForecast = new(2023, 9, 8);

    static NewYorkFedNowcastWorkbook() =>
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    // The publisher's FAQ identifies this chart as the annualized quarterly rate of real GDP
    // growth in percent: https://www.newyorkfed.org/research/policy/nowcast#/FAQ
    internal static IReadOnlyList<NowcastVintage> Read(Stream workbook)
    {
        using var sheets = ExcelReaderFactory.CreateOpenXmlReader(
            workbook,
            new ExcelReaderConfiguration { LeaveOpen = true }
        );
        if (
            sheets.Name != "New York Fed Nowcast"
            || !ReadThrough(sheets, 8)
            || sheets.FieldCount < 2
            || sheets.GetValue(1) is not string title
            || title.Trim() != "New York Fed Staff Nowcast"
        )
        {
            throw new InvalidDataException(
                "The workbook is missing the New York Fed Staff Nowcast cover."
            );
        }

        if (
            !sheets.NextResult()
            || sheets.Name != "Forecasts By Quarter"
            || !ReadThrough(sheets, 6)
            || sheets.FieldCount < 2
            || !Equals(sheets.GetValue(0), "Forecast Date")
        )
        {
            throw new InvalidDataException(
                "The workbook is missing its Forecasts By Quarter sheet or Forecast Date header."
            );
        }

        var quarters = new List<DateOnly>();
        for (var column = 1; column < sheets.FieldCount; column++)
        {
            if (
                sheets.GetValue(column) is not string header
                || Quarter().Match(header) is not { Success: true } match
            )
                throw new InvalidDataException(
                    $"The nowcast workbook has an invalid quarter header in column {column + 1}."
                );

            var year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
            var ordinal = match.Groups["quarter"].Value[0] - '1';
            var quarter = new DateOnly(year, ordinal * 3 + 1, 1);
            if (quarters.Count > 0 && quarter <= quarters[^1])
                throw new InvalidDataException(
                    $"The nowcast workbook has a repeated or out-of-order quarter in column {column + 1}."
                );
            quarters.Add(quarter);
        }

        var entries = new List<NowcastVintage>();
        var dates = new HashSet<DateOnly>();
        while (sheets.Read())
        {
            if (
                sheets.GetValue(0) is not DateTime timestamp
                || timestamp.TimeOfDay != TimeSpan.Zero
            )
                throw new InvalidDataException(
                    $"The nowcast workbook has an invalid forecast date in row {sheets.Depth + 1}."
                );
            var date = DateOnly.FromDateTime(timestamp);
            if (!dates.Add(date))
                throw new InvalidDataException(
                    $"The nowcast workbook repeats forecast date {date:yyyy-MM-dd}."
                );

            var cells = new List<(DateOnly Quarter, decimal Value)>();
            var evidence = new StringBuilder(date.ToString("O", CultureInfo.InvariantCulture));
            var populated = Enumerable
                .Range(1, sheets.FieldCount - 1)
                .Select(column => (Column: column, Cell: sheets.GetValue(column)))
                .Where(entry => entry.Cell != null);
            foreach (var (column, cell) in populated)
            {
                if (cell is not double number || !double.IsFinite(number))
                    throw new InvalidDataException(
                        $"The nowcast workbook has a non-numeric forecast in row {sheets.Depth + 1}, column {column + 1}."
                    );

                var quarter = quarters[column - 1];
                var value = decimal.Parse(
                    number.ToString("R", CultureInfo.InvariantCulture),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture
                );
                cells.Add((quarter, value));
                evidence.Append(CultureInfo.InvariantCulture, $"|{quarter:O}:{number:R}");
            }

            if (cells.Count == 0)
                throw new InvalidDataException(
                    $"The nowcast workbook has no forecasts on {date:yyyy-MM-dd}."
                );
            if (date >= FirstLiveForecast)
            {
                var fingerprint = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(evidence.ToString()))
                );
                entries.AddRange(
                    cells.Select(cell => new NowcastVintage(
                        date,
                        cell.Quarter,
                        cell.Value,
                        fingerprint
                    ))
                );
            }
        }

        if (entries.Count == 0)
            throw new InvalidDataException(
                "The nowcast workbook has no forecasts from the current publication."
            );

        return entries;
    }

    private static bool ReadThrough(IExcelDataReader sheet, int row)
    {
        for (var index = 0; index < row; index++)
        {
            if (!sheet.Read())
                return false;
        }
        return true;
    }

    [GeneratedRegex(@"^(?<year>[12][0-9]{3})Q(?<quarter>[1-4])$", RegexOptions.CultureInvariant)]
    private static partial Regex Quarter();
}
