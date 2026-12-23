using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.InsiderTrading.Mcp.Paging;

// Pages of matching transactions, each holding whole trade days. A page owns the days that begin among the rows asked
// for and reads past its edge to finish the last of them; a page asked inside a day an earlier page finished starts
// after that day. Both reach at most WholeDayRows past an edge, so paging by the stated offset or by any fixed step
// shows every row once, and a day longer than that runs on across pages.
internal static class InsiderTransactionPages
{
    public const int WholeDayRows = 200;

    public static async Task<InsiderTransactionPage> Read(
        IQueryable<InsiderTransaction> matching,
        int offset,
        int size
    )
    {
        var before = offset > 0 ? 1 : 0;
        var window = await matching
            .OrderNewestFirst()
            .Skip(offset - before)
            .Take(before + size + 1)
            .ToListAsync();

        var start = offset;
        var startsMidDay = false;
        DateOnly? finished = null;
        if (
            before == 1
            && window.Count > 1
            && window[0].TransactionDate == window[1].TransactionDate
        )
        {
            // The page that ended just before this offset finished this day when its rest fits.
            var day = window[1].TransactionDate;
            var dayEnd = await End(matching, day);
            if (dayEnd - offset <= WholeDayRows)
            {
                start = dayEnd;
                finished = day;
            }
            else
            {
                startsMidDay = true;
            }
        }

        // The edge stays where the caller asked, so a fixed step never repeats a day this page owns.
        var edge = offset + size;
        var rows = window.Skip(before + start - offset).Take(edge - start).ToList();
        var endsMidDay = false;
        if (
            rows.Count > 0
            && window.Count > before + size
            && window[before + size - 1].TransactionDate == window[before + size].TransactionDate
        )
        {
            var day = window[before + size].TransactionDate;
            var dayEnd = await End(matching, day);
            if (dayEnd - edge <= WholeDayRows)
            {
                rows.AddRange(
                    await matching.OrderNewestFirst().Skip(edge).Take(dayEnd - edge).ToListAsync()
                );
            }
            else
            {
                endsMidDay = true;
            }
        }

        return new InsiderTransactionPage(rows, start, startsMidDay, endsMidDay, finished);
    }

    // Rows sort by trade day first, so a day's rows end where the rows of that day and later ones do.
    private static Task<int> End(IQueryable<InsiderTransaction> matching, DateOnly day) =>
        matching.CountAsync(t => t.TransactionDate >= day);
}
