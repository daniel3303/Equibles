using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// Reads the Schedule 13D and 13G filings that name a number no record holds. It takes the
/// repositories, which every host registers; not every host that reads them scans this assembly.
/// </summary>
public static class CusipOwnershipFilings
{
    /// <summary>
    /// The stored filings and the search hits, each accession once: the stored copy says whom it is
    /// about, and the filers are those of both. With them, the numbers whose search was read whole.
    /// </summary>
    /// <param name="numbers">The numbers whose filings are read.</param>
    /// <param name="lastDays">The last day of each number, which its search has to reach.</param>
    public static async Task<(
        ILookup<string, OwnershipFiling> Filings,
        IReadOnlySet<string> Searched
    )> Load(
        BeneficialOwnershipFilingDetailRepository ownershipFilings,
        CusipSubjectFilingRepository subjectFilings,
        CusipSubjectReadRepository subjectReads,
        IReadOnlyCollection<string> numbers,
        IReadOnlyDictionary<string, DateOnly> lastDays,
        CancellationToken cancellationToken
    )
    {
        var ended = lastDays.Keys.ToList();
        var stored = await ownershipFilings
            .GetAll()
            .Where(row =>
                row.IssuerCik != null
                && row.FilerCik != null
                && numbers.Contains(row.IssuerCusip.ToUpper())
            )
            .Select(row => new
            {
                Cusip = row.IssuerCusip.ToUpper(),
                row.AccessionNumber,
                row.IssuerCik,
                row.FilerCik,
                row.FilingDate,
            })
            .ToListAsync(cancellationToken);
        var hits = await subjectFilings
            .GetAll()
            .AsNoTracking()
            .Where(row => numbers.Contains(row.Cusip))
            .ToListAsync(cancellationToken);
        var reads = await subjectReads
            .GetAll()
            .AsNoTracking()
            .Where(row => row.ReadThrough != null && ended.Contains(row.Cusip))
            .Select(row => new { row.Cusip, row.ReadThrough })
            .ToListAsync(cancellationToken);

        var filings = new List<(string Cusip, OwnershipFiling Filing)>();
        var byAccession = stored
            .GroupBy(row => (row.Cusip, row.AccessionNumber))
            .ToDictionary(rows => rows.Key, rows => rows.ToList());
        foreach (var hit in hits)
        {
            if (hit.Ciks is not [var subject, .. var filers])
                continue;
            if (!byAccession.ContainsKey((hit.Cusip, hit.AccessionNumber)))
                filings.Add(
                    (
                        hit.Cusip,
                        new(
                            hit.FilingDate,
                            subject,
                            filers.ToHashSet(StringComparer.Ordinal),
                            IsStored: false
                        )
                    )
                );
        }
        var named = hits.ToLookup(hit => (hit.Cusip, hit.AccessionNumber), hit => hit.Ciks);
        foreach (var (key, rows) in byAccession)
        foreach (var subject in rows.GroupBy(row => row.IssuerCik.TrimStart('0')))
            filings.Add(
                (
                    key.Cusip,
                    new(
                        subject.Min(row => row.FilingDate),
                        subject.Key,
                        subject
                            .Select(row => row.FilerCik.TrimStart('0'))
                            .Concat(
                                named[key].SelectMany(ciks => ciks).Where(cik => cik != subject.Key)
                            )
                            .ToHashSet(StringComparer.Ordinal),
                        IsStored: true
                    )
                )
            );
        return (
            filings.ToLookup(row => row.Cusip, row => row.Filing, StringComparer.Ordinal),
            // A read made while the number still traded says nothing about how it ended.
            reads
                .Where(row => row.ReadThrough >= lastDays[row.Cusip])
                .Select(row => row.Cusip)
                .ToHashSet(StringComparer.Ordinal)
        );
    }
}
