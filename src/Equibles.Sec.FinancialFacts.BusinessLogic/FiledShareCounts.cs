using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>Share counts of some filings, each stated in total or for one share class.</summary>
internal sealed class FiledShareCounts
{
    private readonly IReadOnlyCollection<FinancialFact> _facts;
    private readonly IReadOnlyDictionary<string, (string Axis, string Member)> _classOf;

    private FiledShareCounts(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<string, (string Axis, string Member)> classOf
    )
    {
        _facts = facts;
        _classOf = classOf;
        Totals = facts.Where(fact => fact.DimensionsKey == "").ToList();
        ByClass = facts
            .Where(fact =>
                classOf.TryGetValue(fact.DimensionsKey, out var line)
                && !ShareClassTotal.ExcludedMembers.Contains(line.Member)
            )
            .ToList();
    }

    /// <summary>The counts stated without a dimension.</summary>
    public IReadOnlyList<FinancialFact> Totals { get; }

    /// <summary>
    /// The counts of one explicit dimension, on a class-of-stock axis. One cut otherwise (segment, equity component),
    /// or on several axes, is no count of a class and stands in neither list.
    /// </summary>
    public IReadOnlyList<FinancialFact> ByClass { get; }

    public FiledShareCounts Where(Func<FinancialFact, bool> isWanted) =>
        new(_facts.Where(isWanted).ToList(), _classOf);

    public string MemberOf(FinancialFact fact) => _classOf[fact.DimensionsKey].Member;

    public string AxisOf(FinancialFact fact) => _classOf[fact.DimensionsKey].Axis;

    /// <summary>Loads the facts with their documents, and the class each is stated for.</summary>
    public static async Task<FiledShareCounts> Read(
        FinancialFactRepository repository,
        IQueryable<FinancialFact> counts,
        CancellationToken cancellationToken
    )
    {
        var facts = await counts
            .Include(fact => fact.Document)
            // Ties between same-day filings and repeated class rows resolve to the lowest fact id.
            .OrderBy(fact => fact.Id)
            .ToListAsync(cancellationToken);
        var keys = facts
            .Select(fact => fact.DimensionsKey)
            .Where(key => key != "")
            .Distinct()
            .ToArray();
        if (keys.Length == 0)
            return new FiledShareCounts(facts, new Dictionary<string, (string, string)>());
        var pairs = await repository
            .GetDimensionMembers()
            .Where(member => keys.Contains(member.DimensionSetKey))
            .Select(member => new
            {
                member.DimensionSetKey,
                member.Axis,
                member.Member,
            })
            .ToListAsync(cancellationToken);
        return new FiledShareCounts(
            facts,
            pairs
                .GroupBy(pair => pair.DimensionSetKey, StringComparer.Ordinal)
                .Where(set =>
                    set.Count() == 1
                    && SharesOutstandingProvider.ClassOfStockAxes.Contains(set.First().Axis)
                )
                .ToDictionary(
                    set => set.Key,
                    set => (set.First().Axis, set.First().Member),
                    StringComparer.Ordinal
                )
        );
    }

    public FinancialFact Latest(IEnumerable<FinancialFact> facts) =>
        facts
            .OrderByDescending(fact => fact.PeriodEnd)
            .ThenBy(fact => Array.IndexOf(SharesOutstandingProvider.ClassOfStockAxes, AxisOf(fact)))
            .FirstOrDefault();

    // Comparative classes may repeat, but a class stated only at another date cannot
    // silently disappear from the purported entity total.
    public FinancialFact LatestDated(IEnumerable<FinancialFact> facts)
    {
        FinancialFact amended = null;
        foreach (
            var filing in facts
                .GroupBy(fact => fact.AccessionNumber)
                .OrderByDescending(group => group.Max(fact => fact.FiledDate))
        )
        {
            var latest = Latest(filing);
            if (!CurrentShareEvidenceDates.IsEligible(latest))
                continue;
            var axisFacts = filing.Where(fact => AxisOf(fact) == AxisOf(latest)).ToList();
            var currentMembers = axisFacts
                .Where(fact => fact.PeriodEnd == latest.PeriodEnd)
                .Select(MemberOf)
                .ToHashSet(StringComparer.Ordinal);
            if (axisFacts.Exists(fact => !currentMembers.Contains(MemberOf(fact))))
                continue;
            if (
                amended != null
                && (
                    latest.PeriodEnd <= amended.PeriodEnd
                    || latest.Document?.ReportingForDate <= amended.Document?.ReportingForDate
                )
            )
                continue;
            if (!CurrentShareEvidenceDates.MayRepeatAnOlderCoverPage(latest.Form))
                return latest;
            amended = latest;
        }
        return amended;
    }
}
