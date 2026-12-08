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
    /// Flags the newest C or C/A of <paramref name="notice"/>'s offering; an update, report,
    /// termination or withdrawal never states the terms, so it never takes the flag.
    /// </summary>
    public static async Task Stage(
        CrowdfundingOfferingRepository repository,
        CrowdfundingOffering notice,
        CancellationToken cancellationToken
    )
    {
        var statesTerms = CrowdfundingOfferingRepository.OfferingForms.Contains(notice.FormType);
        if (notice.FileNumber == null || !statesTerms)
        {
            notice.IsLatestNotice = statesTerms;
            return;
        }

        var siblings = await repository
            .GetByFileNumber(notice.FileNumber)
            .Where(offering =>
                offering.Id != notice.Id
                && CrowdfundingOfferingRepository.OfferingForms.Contains(offering.FormType)
            )
            .ToListAsync(cancellationToken);
        Flag(
            [.. siblings, notice],
            offering => offering.FilingDate,
            offering => offering.AccessionNumber,
            (offering, latest) => offering.IsLatestNotice = latest
        );
    }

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
