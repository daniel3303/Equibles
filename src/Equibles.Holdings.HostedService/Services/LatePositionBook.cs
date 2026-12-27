using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

// The book lock orders writers. Filing date and accession order the sources, including when
// the later filing has no published holdings left to witness that it replaced the book.
internal static class LatePositionBook
{
    internal static async Task<List<LateCusipPosition>> Read(
        EquiblesFinancialDbContext db, string cik, DateOnly report, string accession,
        CancellationToken token
    )
    {
        var shortCik = cik.TrimStart('0');
        var padded = shortCik.PadLeft(10, '0');
        return await db.Set<LateCusipPosition>()
            .Where(p => p.AccessionNumber == accession
                || ((p.FilerCik == cik || p.FilerCik == padded || p.FilerCik == shortCik)
                    && p.ReportDate == report && p.SupersededBy == null))
            .ToListAsync(token);
    }

    internal static bool Later(LateCusipPosition p, DateOnly filed, string accession) =>
        p.FilingDate > filed || (p.FilingDate == filed
            && string.CompareOrdinal(p.AccessionNumber, accession) > 0);

    internal static void Store(
        EquiblesFinancialDbContext db, List<LateCusipPosition> existing,
        List<LateCusipPosition> next, string accession, DateOnly filed, bool addition,
        IReadOnlySet<Guid> incoming, bool applied
    )
    {
        foreach (var old in existing)
        {
            if (!applied && old.IsApplied)
                continue;
            if (old.AccessionNumber == accession)
            {
                if (!next.Any(p => p.Cusip == old.Cusip))
                    old.SupersededBy = accession;
                continue;
            }
            if (!Later(old, filed, accession) && (!addition || incoming.Contains(old.EquityIssuerId)))
                old.SupersededBy = accession;
        }
        foreach (var row in next)
        {
            var stored = existing.SingleOrDefault(p =>
                p.AccessionNumber == accession && p.Cusip == row.Cusip);
            if (stored?.IsApplied == true && !applied)
                continue;
            var replacement = existing.Where(p => Later(p, filed, accession)
                    && (!p.IsAddition || p.EquityIssuerId == row.EquityIssuerId))
                .OrderByDescending(p => p.FilingDate)
                .ThenByDescending(p => p.AccessionNumber, StringComparer.Ordinal).FirstOrDefault();
            row.SupersededBy ??= replacement?.AccessionNumber;
            if (stored == null)
                db.Add(row);
            else
            {
                row.Id = stored.Id;
                db.Entry(stored).CurrentValues.SetValues(row);
            }
        }
    }
}
