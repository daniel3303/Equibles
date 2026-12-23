using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>What stored verdicts keep of EDGAR's filing lists, so a second judgement needs no request.</summary>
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

    /// <summary>
    /// A day the issuer's first report is known to be no earlier than. The date itself is not stored,
    /// but this proof says it came after the last settlement the verdict saw, so the proof holds until
    /// the number settles again. Null when the verdict says nothing about it.
    /// </summary>
    public static DateOnly? FirstReportNoEarlierThan(CusipHandoverVerdict verdict) =>
        verdict.WithdrawalProof == CusipWithdrawalProof.BeforeFirstReport
            ? verdict.LastSettledOn?.AddDays(1)
            : null;
}
