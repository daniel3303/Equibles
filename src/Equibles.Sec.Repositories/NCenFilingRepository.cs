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
    /// Exact SEC series only. A missing series id never identifies a standalone fund. For a
    /// profile or a listing, use NCenPerShareReader to verify its owner and share class.
    /// </summary>
    public Task<Dictionary<string, NCenPerShareValues>> GetPerShareValues(
        IReadOnlyCollection<string> accessionNumbers,
        string seriesId,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(seriesId))
            return Task.FromResult(new Dictionary<string, NCenPerShareValues>());

        return ReadValues(
            DbContext
                .Set<NCenFundReport>()
                .Where(fund =>
                    accessionNumbers.Contains(fund.RegistrantReport.AccessionNumber)
                    && fund.SeriesId == seriesId
                ),
            cancellationToken
        );
    }

    // Match the primary filing, including superseded originals. An amendment can state a different pair.
    internal IQueryable<NCenFundReport> ReportedFunds(IQueryable<NCenFiling> filings) =>
        from filing in filings
        join report in DbContext.Set<NCenRegistrantReport>()
            on filing.AccessionNumber equals report.AccessionNumber
        where filing.ReportEndingPeriod == report.ReportEndingPeriod
        from fund in report.Funds
        where
            fund.AccessionNumber == report.AccessionNumber
            && fund.ReportEndingPeriod == report.ReportEndingPeriod
        select fund;

    internal static async Task<Dictionary<string, NCenPerShareValues>> ReadValues(
        IQueryable<NCenFundReport> funds,
        CancellationToken cancellationToken
    )
    {
        var rows = await funds
            .Select(fund => new
            {
                fund.RegistrantReport.AccessionNumber,
                fund.NavPerShare,
                fund.MarketPricePerShare,
            })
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
