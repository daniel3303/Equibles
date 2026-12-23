using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Moves an offering's <c>IsLatestNotice</c> flag as a notice is staged, so the notice and the flag
/// commit in one save and market-wide readers serve each offering (SEC file number) exactly once.
/// </summary>
internal static class OfferingNoticeChain
{
    /// <summary>Flags the newest of <paramref name="notice"/> and the stored notices of its offering.</summary>
    public static async Task Stage(
        FormDFilingRepository repository,
        FormDFiling notice,
        CancellationToken cancellationToken
    )
    {
        if (notice.FileNumber == null)
        {
            notice.IsLatestNotice = true;
            return;
        }

        var siblings = await repository
            .GetByFileNumber(notice.FileNumber)
            .Where(filing => filing.Id != notice.Id)
            .ToListAsync(cancellationToken);
        Flag(
            [.. siblings, notice],
            filing => filing.FilingDate,
            filing => filing.AccessionNumber,
            (filing, latest) => filing.IsLatestNotice = latest
        );
    }

    /// <summary>
    /// Flags the newest C or C/A of <paramref name="notice"/>'s offering and dates its withdrawal;
    /// an update, report, termination or withdrawal never states the terms, so it never takes the
    /// flag. Notices arrive in either order (the backfill reads newest first), so every stage
    /// recomputes the whole chain.
    /// </summary>
    public static async Task Stage(
        CrowdfundingOfferingRepository repository,
        CrowdfundingOffering notice,
        CancellationToken cancellationToken
    )
    {
        if (notice.FileNumber == null)
        {
            notice.IsLatestNotice = StatesTerms(notice);
            notice.WithdrawalDate = null;
            return;
        }

        var siblings = await repository
            .GetByFileNumber(notice.FileNumber)
            .Where(offering => offering.Id != notice.Id)
            .ToListAsync(cancellationToken);
        List<CrowdfundingOffering> chain = [.. siblings, notice];
        foreach (var offering in chain.Where(offering => !StatesTerms(offering)))
        {
            offering.IsLatestNotice = false;
            offering.WithdrawalDate = null;
        }

        var terms = chain.Where(StatesTerms).ToList();
        if (terms.Count == 0)
            return;

        Flag(
            terms,
            offering => offering.FilingDate,
            offering => offering.AccessionNumber,
            (offering, latest) => offering.IsLatestNotice = latest
        );
        // A C-W ends the terms it follows; a C or C/A filed after it states the offering anew.
        var latestTerms = terms.Single(offering => offering.IsLatestNotice);
        foreach (var offering in terms)
            offering.WithdrawalDate = ReferenceEquals(offering, latestTerms)
                ? chain
                    .Where(withdrawal =>
                        withdrawal.FormType == DocumentType.FormCw
                        && withdrawal.FilingDate >= latestTerms.FilingDate
                    )
                    .Select(withdrawal => (DateOnly?)withdrawal.FilingDate)
                    .Min()
                : null;
    }

    private static bool StatesTerms(CrowdfundingOffering offering) =>
        CrowdfundingOfferingRepository.OfferingForms.Contains(offering.FormType);

    // The newest filing date wins and the higher accession breaks a tie; every other notice loses the flag.
    internal static void Flag<T>(
        IReadOnlyList<T> chain,
        Func<T, DateOnly> filingDate,
        Func<T, string> accessionNumber,
        Action<T, bool> setLatest
    )
        where T : class
    {
        var newest = chain
            .OrderByDescending(filingDate)
            .ThenByDescending(accessionNumber, StringComparer.Ordinal)
            .First();
        foreach (var notice in chain)
            setLatest(notice, ReferenceEquals(notice, newest));
    }
}
