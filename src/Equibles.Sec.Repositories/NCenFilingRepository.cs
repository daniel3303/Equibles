using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class NCenFilingRepository : SecFilingRepositoryBase<NCenFiling>
{
    public NCenFilingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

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
}
