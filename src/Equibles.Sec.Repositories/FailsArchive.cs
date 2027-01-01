using System.Globalization;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>
/// The SEC fails-to-deliver archive's files, how a sweep's place in it is kept in
/// <see cref="BackfillState"/>, and whether the sweep that writes every
/// <see cref="FailToDeliverCusipSpan"/> has read it through.
/// </summary>
public static class FailsArchive
{
    /// <summary>The state of the sweep that dates every number and symbol pair of the archive.</summary>
    public const string SettlementSweepCursorName = "Ftd.ListedCusipSettlementSweep";

    /// <summary>
    /// Prefixes the state naming a ticker whose archive rows an import left out, with the oldest file
    /// to read again. The fails import goes back to that file once the ticker names one US listing.
    /// </summary>
    public const string SkippedTickerPrefix = "Ftd.SkippedTicker:";

    // Oldest FTD file available on SEC EDGAR is cnsfails201706b.zip (second half of June 2017).
    // Some individual files within the range answer 404.
    public static readonly DateOnly OldestFileDate = new(2017, 6, 1);

    /// <summary>
    /// Whether every span the archive can give is stored. Before that, a symbol's spans may be cut
    /// short or missing.
    /// </summary>
    public static async Task<bool> IsSettlementSweepComplete(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var frontier = await dbContext
            .Set<BackfillState>()
            .Where(state => state.Name == SettlementSweepCursorName)
            .Select(state => state.Floor)
            .SingleOrDefaultAsync(cancellationToken);
        return frontier is { } floor && IsReadThrough(floor);
    }

    // The frontier is stored as the swept file's own timestamp so the cursor round-trips
    // through BackfillState's DateTime column: the month at midnight, plus a day for the
    // second-half ("b") file so the two halves of one month stay ordered.
    public static DateTime FrontierOf(string fileName)
    {
        var yearMonth = fileName["cnsfails".Length..];
        var month = DateTime.ParseExact(
            yearMonth[..6],
            "yyyyMM",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
        );
        return yearMonth[6] == 'b' ? month.AddDays(1) : month;
    }

    public static string FileNameOf(DateTime frontier)
    {
        var half = frontier.Day > 1 ? "b" : "a";
        return $"cnsfails{frontier:yyyyMM}{half}.zip";
    }

    /// <summary>
    /// Whether a sweep whose frontier is <paramref name="frontier"/> read the whole archive: only
    /// files the SEC may not have published yet are left. A frontier no file name matches says nothing.
    /// </summary>
    public static bool IsReadThrough(DateTime frontier)
    {
        var fileNames = GetFileNames(OldestFileDate);
        var index = fileNames.IndexOf(FileNameOf(frontier));
        return index >= 0 && fileNames.Skip(index + 1).All(IsRecentFile);
    }

    /// <summary>
    /// Generates FTD file names from a start date to now.
    /// Format: cnsfails{YYYYMM}{a|b}.zip (a = first half, b = second half)
    /// </summary>
    public static List<string> GetFileNames(DateOnly startDate) =>
        GetFileNames(startDate, DateOnly.FromDateTime(DateTime.UtcNow));

    public static List<string> GetFileNames(DateOnly startDate, DateOnly asOf)
    {
        var fileNames = new List<string>();

        if (startDate < OldestFileDate)
            startDate = OldestFileDate;

        var current = new DateOnly(startDate.Year, startDate.Month, 1);

        while (current <= asOf)
        {
            var yearMonth = current.ToString("yyyyMM", CultureInfo.InvariantCulture);

            // The 'a' file for June 2017 doesn't exist — only 'b' is available
            if (current != OldestFileDate)
                fileNames.Add($"cnsfails{yearMonth}a.zip");

            fileNames.Add($"cnsfails{yearMonth}b.zip");

            current = current.AddMonths(1);
        }

        return fileNames;
    }

    /// <summary>
    /// Returns true if the FTD file is for a month within the last 2 months (404 is expected — SEC has 45 days to publish).
    /// </summary>
    public static bool IsRecentFile(string fileName)
    {
        // Format: cnsfails{YYYYMM}{a|b}.zip — "cnsfails" is 8 chars
        if (
            fileName.Length >= 17
            && int.TryParse(fileName.AsSpan(8, 4), out var year)
            && year is >= 1 and <= 9999
            && int.TryParse(fileName.AsSpan(12, 2), out var month)
            && month is >= 1 and <= 12
        )
        {
            var fileMonth = new DateOnly(year, month, 1);
            var twoMonthsAgo = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-2);
            return fileMonth >= twoMonthsAgo;
        }
        return false;
    }
}
