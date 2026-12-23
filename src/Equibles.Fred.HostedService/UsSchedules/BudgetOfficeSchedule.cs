using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// The Office of Management and Budget publishes each year's dates of the principal federal
/// indicators in one PDF the autumn before. It is the one public source of the Bureau of Labor
/// Statistics' dates this host can read, but it is never revised, so it is heard last and only
/// while its rows for the other agencies equal what those agencies state today.
/// </summary>
public static partial class BudgetOfficeSchedule
{
    public const string IndexPage =
        "https://www.whitehouse.gov/omb/information-resources/guidance/us-principal-federal-economic-indicators/";

    private const int MonthsPerYear = 12;

    // Points between the baselines of a row's title and its days; rows lie over ten points apart.
    private const double BaselineTolerance = 2;

    private static readonly string[] MonthHeaders =
    [
        "JAN",
        "FEB",
        "MAR",
        "APR",
        "MAY",
        "JUN",
        "JUL",
        "AUG",
        "SEP",
        "OCT",
        "NOV",
        "DEC",
    ];

    // The rows this schedule is read for. Industrial production is also a control row: it fills
    // only a month the Federal Reserve's own calendar leaves out.
    private static readonly IReadOnlyDictionary<string, int> Titles = new Dictionary<string, int>
    {
        ["Consumer Price Index"] = 10,
        ["Industrial Production and Capacity Utilization"] = 13,
        ["Producer Price Indexes"] = 46,
        ["The Employment Situation"] = 50,
    };

    // Rows whose agencies' own schedules are read too; they prove the file was read right.
    private static readonly IReadOnlyDictionary<string, int> ControlTitles = new Dictionary<
        string,
        int
    >
    {
        ["Advance Monthly Sales for Retail and Food Services"] = 9,
        ["Industrial Production and Capacity Utilization"] = 13,
        ["Manufacturing and Trade: Inventories and Sales"] = 25,
        ["New Residential Construction"] = 27,
        ["Gross Domestic Product"] = 53,
        ["Personal Income and Outlays"] = 54,
        ["New Residential Sales"] = 97,
    };

    /// <summary>The yearly files the index page links, from <paramref name="firstYear"/> on.</summary>
    public static IReadOnlyList<(int Year, Uri Address)> FindFiles(string html, int firstYear)
    {
        var index = new Uri(IndexPage);
        var files = YearLink()
            .Matches(html)
            .Select(link =>
                (
                    Year: int.Parse(link.Groups["year"].Value, CultureInfo.InvariantCulture),
                    Address: new Uri(index, WebUtility.HtmlDecode(link.Groups["address"].Value))
                )
            )
            .Where(file => file.Address.Scheme == Uri.UriSchemeHttps)
            .Where(file => file.Address.Host == index.Host)
            .ToList();
        return files.Count > 0
            ? files.Where(file => file.Year >= firstYear).OrderBy(file => file.Year).ToList()
            : throw new InvalidDataException(
                "The budget office's page links no schedule of release dates."
            );
    }

    /// <summary>
    /// The file's statements for the releases it is read for. Throws
    /// <see cref="InvalidDataException"/> unless every control row was read and equals the
    /// agencies' own schedules in each month those cover.
    /// </summary>
    public static IReadOnlyDictionary<int, ReleaseScheduleStatement> Read(
        byte[] pdf,
        int year,
        IReadOnlyDictionary<int, ReleaseScheduleStatement> agencies
    )
    {
        var rows = ParseRows(pdf, year);
        foreach (var (title, releaseId) in ControlTitles)
        {
            if (!rows.TryGetValue(title, out var dates))
                throw new InvalidDataException(
                    $"The budget office's {year} schedule holds no readable row \"{title}\"."
                );
            if (!agencies.TryGetValue(releaseId, out var agency) || !dates.Any(agency.Covers))
                throw new InvalidDataException(
                    $"The budget office's {year} row \"{title}\" cannot be checked against its agency's schedule."
                );
            var covered = dates.Where(agency.Covers);
            var stated = agency.Dates.Where(date => date.Year == year);
            if (!covered.ToHashSet().SetEquals(stated))
                throw new InvalidDataException(
                    $"The budget office's {year} row \"{title}\" differs from its agency's schedule."
                );
        }
        return Titles
            .Where(title => rows.ContainsKey(title.Key))
            .ToDictionary(
                title => title.Value,
                title => ReleaseScheduleStatement.Spanning(rows[title.Key])
            );
    }

    /// <summary>
    /// The mapped rows that state one day in each of the twelve months. A row with another count
    /// is quarterly or misread, and is left out.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<DateOnly>> ParseRows(
        byte[] pdf,
        int year
    )
    {
        var mapped = Titles.Keys.Union(ControlTitles.Keys).ToHashSet();
        var rows = new Dictionary<string, IReadOnlyList<DateOnly>>();
        using var document = Open(pdf);
        var pages = document
            .GetPages()
            .Select(page =>
                page.GetWords().Where(word => !string.IsNullOrWhiteSpace(word.Text)).ToList()
            )
            .Select(words => (Words: words, Columns: MonthColumns.Find(words)))
            .Where(page => page.Columns is not null);
        foreach (var (words, columns) in pages)
        {
            if (!StatesYear(words, year))
                throw new InvalidDataException(
                    $"The budget office's {year} schedule holds a page of another year."
                );
            var lines = columns
                .TitleLines(words)
                .Where(line => mapped.Contains(line.Title))
                .Select(line => (line.Title, Days: columns.Days(words, line.Baseline)))
                .Where(line => line.Days is not null);
            foreach (var (title, days) in lines)
            {
                if (!rows.TryAdd(title, Dates(title, year, days)))
                    throw new InvalidDataException(
                        $"The budget office's {year} schedule holds the row \"{title}\" twice."
                    );
            }
        }
        return rows;
    }

    private static PdfDocument Open(byte[] pdf)
    {
        try
        {
            return PdfDocument.Open(pdf);
        }
        // A body that is not a PDF. A damaged one fails with other types, here or while its pages
        // are read, and the reader reports those as faults.
        catch (PdfDocumentFormatException exception)
        {
            throw new InvalidDataException(
                "The budget office's schedule is not a readable PDF.",
                exception
            );
        }
    }

    private static bool StatesYear(List<Word> words, int year) =>
        words.Exists(word =>
            word.Text == year.ToString(CultureInfo.InvariantCulture)
            && words.Exists(heading =>
                heading.Text == "INDICATORS"
                && Math.Abs(heading.BoundingBox.Bottom - word.BoundingBox.Bottom)
                    <= BaselineTolerance
            )
        );

    private static List<DateOnly> Dates(string title, int year, IReadOnlyList<int> days)
    {
        var dates = new List<DateOnly>(MonthsPerYear);
        for (var month = 1; month <= MonthsPerYear; month++)
        {
            var day = days[month - 1];
            // No federal indicator is published on a weekend, so one here is a misread day.
            if (
                day < 1
                || day > DateTime.DaysInMonth(year, month)
                || new DateOnly(year, month, day).DayOfWeek
                    is DayOfWeek.Saturday
                        or DayOfWeek.Sunday
            )
                throw new InvalidDataException(
                    $"The budget office's {year} row \"{title}\" states day {day} of month {month}."
                );
            dates.Add(new DateOnly(year, month, day));
        }
        return dates;
    }

    // Where the twelve month columns stand on a page, and the titles left of them. The file is a
    // scan with recognised text: stray marks are read as words, so a cell counts only as a number
    // in its own column, and a title only between the department's rotated name and January.
    private sealed record MonthColumns(double[] Centers, double TitlesFrom)
    {
        private double HalfWidth => (Centers[^1] - Centers[0]) / (MonthsPerYear - 1) / 2;

        public static MonthColumns Find(List<Word> words)
        {
            var january = words.Find(word => word.Text == MonthHeaders[0]);
            var department = words.Find(word => word.Text == "DEPT");
            if (january is null || department is null)
                return null;
            var centers = MonthHeaders
                .Select(month =>
                    words.Find(word =>
                        word.Text == month && OnLine(word, january.BoundingBox.Bottom)
                    )
                )
                .TakeWhile(word => word is not null)
                .Select(Center)
                .ToArray();
            return centers.Length == MonthsPerYear
                ? new(centers, department.BoundingBox.Right)
                : null;
        }

        public IEnumerable<(string Title, double Baseline)> TitleLines(List<Word> words)
        {
            var titlesTo = Centers[0] - HalfWidth;
            var lines = new List<List<Word>>();
            foreach (
                var word in words
                    .Where(word => word.BoundingBox.Left > TitlesFrom && Center(word) < titlesTo)
                    .OrderByDescending(word => word.BoundingBox.Bottom)
            )
            {
                if (lines.Count > 0 && OnLine(word, lines[^1][0].BoundingBox.Bottom))
                    lines[^1].Add(word);
                else
                    lines.Add([word]);
            }
            return lines.Select(line =>
                (
                    string.Join(
                        ' ',
                        line.OrderBy(word => word.BoundingBox.Left).Select(word => word.Text)
                    ),
                    line[0].BoundingBox.Bottom
                )
            );
        }

        // One day in each column, or null.
        public IReadOnlyList<int> Days(List<Word> words, double baseline)
        {
            var cells = words
                .Where(word => OnLine(word, baseline) && DayNumber().IsMatch(word.Text))
                .ToList();
            var days = Centers
                .Select(center =>
                    cells
                        .Where(cell => Math.Abs(Center(cell) - center) < HalfWidth)
                        .Select(cell => int.Parse(cell.Text, CultureInfo.InvariantCulture))
                        .ToList()
                )
                .ToList();
            return days.TrueForAll(column => column.Count == 1)
                ? days.ConvertAll(column => column[0])
                : null;
        }

        private static bool OnLine(Word word, double baseline) =>
            Math.Abs(word.BoundingBox.Bottom - baseline) <= BaselineTolerance;

        private static double Center(Word word) =>
            (word.BoundingBox.Left + word.BoundingBox.Right) / 2;
    }

    [GeneratedRegex(@"^\d{1,2}\z")]
    private static partial Regex DayNumber();

    [GeneratedRegex(
        @"<a\b[^>]*\bhref=""(?<address>[^""]+\.pdf)""[^>]*>\s*Schedule of Release Dates for Principal Federal Economic Indicators for (?<year>20\d{2})\s*</a>",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex YearLink();
}
