using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;

namespace Equibles.IntegrationTests.Helpers;

internal static class NCenTestReader
{
    internal static NCenPerShareReader Create(EquiblesFinancialDbContext context) =>
        new(
            new NCenFilingRepository(context),
            new FundSeriesRepository(context),
            new EquityIssuerRepository(context),
            new IssuerSecurityRegistrationRepository(context)
        );
}
