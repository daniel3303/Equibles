using Equibles.Data;
using Equibles.InsiderTrading.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services.Signals;

/// <summary>
/// The quarters whose insider filings are not all read at the parser version that stores their
/// signers and notes. Counting such a quarter would mix two readings, so its insider figures wait.
/// </summary>
internal static class PendingInsiderFilings
{
    // While a parser-version pass runs, millions of rows are pending and every quarter waits; near
    // its end the few left are read to tell which quarters they belong to. The number only chooses
    // between the two: no quarter with a pending filing is ever let through.
    private const int ReadOneByOne = 10_000;

    public static async Task<HashSet<DateOnly>> Quarters(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<DateOnly> quarters,
        CancellationToken cancellationToken
    )
    {
        // An ingest marker stands for a filing that reports nothing and is never read again.
        var filed = await dbContext
            .Set<InsiderTransaction>()
            .IgnoreQueryFilters()
            .Where(row =>
                row.ParserVersion < InsiderTransaction.HoldingAttributionParserVersion
                && row.TransactionCode != TransactionCode.IngestMarker
            )
            .Select(row => row.FilingDate)
            .Take(ReadOneByOne + 1)
            .ToListAsync(cancellationToken);
        if (filed.Count > ReadOneByOne)
            return quarters.ToHashSet();
        var days = filed.Distinct().ToList();
        return quarters
            .Where(quarter =>
                days.Any(day =>
                    day <= quarter
                    && day > quarter.AddMonths(-InsiderSharesAsOfLoader.MaximumAgeMonths)
                )
            )
            .ToHashSet();
    }
}
