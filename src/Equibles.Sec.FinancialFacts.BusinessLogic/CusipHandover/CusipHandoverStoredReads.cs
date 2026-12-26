using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>What stored verdicts keep of EDGAR's filing lists, so a second judgement needs no request.</summary>
/// <remarks>
/// A stored read does not say which CIKs it was made for, so nothing that moves a number rests on one.
/// </remarks>
public static class CusipHandoverStoredReads
{
    private const int BankruptcyReachDays = 400;

    /// <summary>
    /// The periods whose 8-K items were read and held no Item 1.03. A stretch checked once is read again
    /// only when it grows. One where Item 1.03 was found keeps no list of its dates, so it is read again.
    /// </summary>
    public static List<BankruptcyListRead> Bankruptcies(
        IEnumerable<CusipHandoverVerdict> verdicts
    ) =>
        verdicts
            .Where(verdict =>
                verdict.BankruptcyOn == null
                && verdict.BankruptcyCheckedThrough != null
                && verdict.FirstSettledOn != null
            )
            .Select(verdict =>
            {
                var through = verdict.BankruptcyCheckedThrough.Value;
                var reach = through.AddDays(-BankruptcyReachDays);
                return new BankruptcyListRead(
                    verdict.FirstSettledOn.Value > reach ? verdict.FirstSettledOn.Value : reach,
                    through,
                    []
                );
            })
            .ToList();
}
