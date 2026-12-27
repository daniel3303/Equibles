using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class NCenFilingRepository : SecFilingRepositoryBase<NCenFiling>
{
    public NCenFilingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// The per-share values of these reports, by accession number. A report is filed for a whole
    /// registrant, so its values count only for the fund with <paramref name="seriesId"/>, or for the
    /// only fund it covers. A report is missing from the result when SEC's quarterly data set has not
    /// published it yet or when it covers several funds and none is the one asked for.
    /// </summary>
    public async Task<Dictionary<string, NCenPerShareValues>> GetPerShareValues(
        IReadOnlyCollection<string> accessionNumbers,
        string seriesId,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(seriesId))
            seriesId = null;
        var rows = await DbContext
            .Set<NCenRegistrantReport>()
            .Where(report => accessionNumbers.Contains(report.AccessionNumber))
            .SelectMany(
                report =>
                    report.Funds.Where(fund =>
                        seriesId != null && fund.SeriesId == seriesId
                        || (seriesId == null || fund.SeriesId == null) && report.Funds.Count == 1
                    ),
                (report, fund) =>
                    new
                    {
                        report.AccessionNumber,
                        fund.NavPerShare,
                        fund.MarketPricePerShare,
                    }
            )
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.AccessionNumber, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(
                group => group.Key,
                group => new NCenPerShareValues(
                    group.Single().NavPerShare,
                    group.Single().MarketPricePerShare
                ),
                StringComparer.Ordinal
            );
    }
}
