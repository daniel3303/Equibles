using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Loads the counts <see cref="CoverPageShareScale"/> judges one issuer's cover pages by. The weighted
/// averages are read only where a cover page doubts another.
/// </summary>
public class CoverPageShareScaleReader(
    FinancialFactRepository facts,
    FinancialConceptRepository concepts
)
{
    private const string SharesUnit = "shares";

    public async Task<CoverPageShareScale> Read(
        Guid issuerId,
        IReadOnlyCollection<StockSplit> splits,
        CancellationToken cancellationToken = default
    ) =>
        await Read(
            issuerId,
            await ReadCovers(issuerId, cancellationToken),
            splits,
            cancellationToken
        );

    // For a caller that has loaded the issuer's cover-page counts already.
    internal async Task<CoverPageShareScale> Read(
        Guid issuerId,
        List<FiledShareStatement> covers,
        IReadOnlyCollection<StockSplit> splits,
        CancellationToken cancellationToken
    )
    {
        var scale = new CoverPageShareScale(covers, [], splits);
        return covers.Exists(scale.IsDoubted)
            ? new CoverPageShareScale(
                covers,
                await ReadWeightedAverages(issuerId, cancellationToken),
                splits
            )
            : scale;
    }

    private async Task<List<FiledShareStatement>> ReadCovers(
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = await ResolveConceptIds(
            ["shares-outstanding"],
            FactTaxonomy.Dei,
            cancellationToken
        );
        if (conceptIds.Count == 0)
            return [];
        var members = facts.GetDimensionMembers();
        var counts = await facts
            .GetByIssuerId(issuerId)
            .Where(CurrentShareEvidenceDates.Eligible)
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.Unit == SharesUnit
                && fact.Value > 0
            )
            .OrderBy(fact => fact.Id)
            .AsSingleQuery()
            .Select(fact => new
            {
                fact.AccessionNumber,
                fact.PeriodEnd,
                fact.FiledDate,
                fact.Form,
                fact.Value,
                fact.DimensionsKey,
                Members = members
                    .Where(member => member.DimensionSetKey == fact.DimensionsKey)
                    .Select(member => new { member.Axis, member.Member })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var coverPages = counts
            .Select(count => new CoverPageCount(
                count.AccessionNumber,
                count.PeriodEnd,
                new ShareReport(issuerId, count.FiledDate, count.Form),
                count.Value,
                count.DimensionsKey,
                count.Members.Select(member => (member.Axis, member.Member)).ToList()
            ))
            .ToList();
        return OnePerFiling(coverPages, await ReadNotCommon(coverPages, cancellationToken));
    }

    // The classes among the counts that any of the issuer's reports proves not to be common stock. An older cover page
    // that still counted one would make the newest look like a collapse.
    internal async Task<NonCommonShareClasses> ReadNotCommon(
        IEnumerable<CoverPageCount> counts,
        CancellationToken cancellationToken
    ) =>
        (
            await new NonCommonShareClassReader(facts, concepts).Read(
                counts
                    .Where(count => count.IsShareClass)
                    .Select(count => new NonCommonShareClassReader.ClassCount(
                        count.Report,
                        count.Members[0].Member,
                        count.Value
                    )),
                cancellationToken
            )
        ).InEveryReport(DateOnly.MaxValue);

    internal sealed record CoverPageCount(
        string AccessionNumber,
        DateOnly AsOf,
        ShareReport Report,
        decimal Value,
        string DimensionsKey,
        IReadOnlyList<(string Axis, string Member)> Members
    )
    {
        public bool IsConsolidated => DimensionsKey == "";

        public bool IsShareClass =>
            Members.Count == 1
            && SharesOutstandingProvider.ClassOfStockAxes.Contains(Members[0].Axis);
    }

    // The consolidated count, or the sum of the common classes the filing states apart.
    internal static List<FiledShareStatement> OnePerFiling(
        IEnumerable<CoverPageCount> counts,
        NonCommonShareClasses notCommon
    )
    {
        var covers = new List<FiledShareStatement>();
        foreach (var filing in counts.GroupBy(count => count.AccessionNumber))
        {
            var left = notCommon.In(filing.First().Report);
            var current = filing
                .Where(count => count.IsConsolidated || count.IsShareClass)
                .GroupBy(count => count.AsOf)
                .Where(group =>
                    group.Any(count =>
                        count.IsConsolidated || !left.Contains(count.Members[0].Member)
                    )
                )
                .MaxBy(group => group.Key);
            if (current == null)
                continue;
            var shares =
                current.FirstOrDefault(count => count.IsConsolidated)?.Value
                ?? ShareClassTotal.Of(
                    current
                        .GroupBy(count => count.Members[0].Axis)
                        .MinBy(axis =>
                            Array.IndexOf(SharesOutstandingProvider.ClassOfStockAxes, axis.Key)
                        )
                        .Select(count => (count.Members[0].Member, count.Value)),
                    left
                );
            if (shares is { } total)
                covers.Add(
                    new FiledShareStatement(
                        filing.Key,
                        current.Key,
                        current.Max(count => count.Report.FiledDate),
                        total
                    )
                );
        }
        return covers;
    }

    // The basic and diluted averages, quarter and year to date, of each filing's own latest period.
    private async Task<List<FiledShareStatement>> ReadWeightedAverages(
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = await ResolveConceptIds(
            ["weighted-average-shares-basic", "weighted-average-shares-diluted"],
            null,
            cancellationToken
        );
        var averages = await facts
            .GetConsolidatedByIssuerId(issuerId)
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.Unit == SharesUnit
                && fact.Value > 0
            )
            .Select(fact => new FiledShareStatement(
                fact.AccessionNumber,
                fact.PeriodEnd,
                fact.FiledDate,
                fact.Value
            ))
            .ToListAsync(cancellationToken);
        return averages
            .GroupBy(average => average.AccessionNumber)
            .SelectMany(filing =>
            {
                var latest = filing.Max(average => average.AsOf);
                return filing.Where(average => average.AsOf == latest).Distinct();
            })
            .ToList();
    }

    private async Task<List<Guid>> ResolveConceptIds(
        string[] aliases,
        FactTaxonomy? taxonomy,
        CancellationToken cancellationToken
    )
    {
        var references = aliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var resolved) ? resolved : []
            )
            .Where(reference => taxonomy == null || reference.Taxonomy == taxonomy)
            .ToList();
        var keys = await concepts.Resolve(
            references.Select(reference => reference.Taxonomy).Distinct().ToList(),
            references.Select(reference => reference.Tag).Distinct().ToList(),
            cancellationToken
        );
        return keys.Select(key => key.Id).ToList();
    }
}
