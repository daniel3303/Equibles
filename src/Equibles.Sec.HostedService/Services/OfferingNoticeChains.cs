using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Keeps <c>IsLatestNotice</c> true on exactly one notice per SEC file number: the newest one that
/// states the offering's terms. Amendments and updates restate an offering, so readers that count
/// only flagged notices never count an amount twice. Every writer recomputes the chains it touched
/// after saving, so a notice backfilled behind a newer one never takes the flag. A withdrawal never
/// takes the flag either; its date is carried onto the latest notice instead.
/// </summary>
internal static class OfferingNoticeChains
{
    public static async Task RecomputeCrowdfunding(
        CrowdfundingOfferingRepository repository,
        IReadOnlyCollection<string> fileNumbers,
        CancellationToken cancellationToken
    )
    {
        if (fileNumbers.Count == 0)
            return;

        var notices = await repository.GetByFileNumbers(fileNumbers).ToListAsync(cancellationToken);
        foreach (var chain in notices.GroupBy(n => n.FileNumber))
        {
            var latest = Newest(
                chain.Where(n => CrowdfundingNoticeParser.StatesOfferingTerms(n.FormType)),
                n => n.FilingDate,
                n => n.AccessionNumber
            );
            // A withdrawal ends the offering it follows; terms restated after it start again.
            var withdrawnOn = chain
                .Where(n => n.FormType == DocumentType.FormCw)
                .Where(n => latest == null || n.FilingDate >= latest.FilingDate)
                .Select(n => (DateOnly?)n.FilingDate)
                .Max();
            foreach (var notice in chain)
            {
                notice.IsLatestNotice = ReferenceEquals(notice, latest);
                notice.WithdrawnOn = notice.IsLatestNotice ? withdrawnOn : null;
            }
        }

        await repository.SaveChanges();
    }

    public static async Task RecomputeFormD(
        FormDFilingRepository repository,
        IReadOnlyCollection<string> fileNumbers,
        CancellationToken cancellationToken
    )
    {
        if (fileNumbers.Count == 0)
            return;

        var notices = await repository.GetByFileNumbers(fileNumbers).ToListAsync(cancellationToken);
        foreach (var chain in notices.GroupBy(n => n.FileNumber))
        {
            var latest = Newest(chain, n => n.FilingDate, n => n.AccessionNumber);
            foreach (var notice in chain)
                notice.IsLatestNotice = ReferenceEquals(notice, latest);
        }

        await repository.SaveChanges();
    }

    // Same-day notices order by accession number, which EDGAR assigns in sequence per filer agent.
    private static T Newest<T>(
        IEnumerable<T> notices,
        Func<T, DateOnly> filingDate,
        Func<T, string> accessionNumber
    ) =>
        notices
            .OrderByDescending(filingDate)
            .ThenByDescending(accessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
}
