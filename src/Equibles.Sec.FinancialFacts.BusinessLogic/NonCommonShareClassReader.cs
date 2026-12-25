using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads which classes of the given cover pages their own reports prove not to be common stock
/// (<see cref="NonCommonShareClass"/>). Nothing is read where every class is common by definition, and
/// otherwise one statement answers up to <see cref="IssuerBatchSize"/> issuers.
/// </summary>
public sealed class NonCommonShareClassReader(
    FinancialFactRepository facts,
    FinancialConceptRepository concepts
)
{
    private const int IssuerBatchSize = 100;

    public async Task<NonCommonShareClasses> Read(
        IEnumerable<ClassCount> coverPageCounts,
        CancellationToken cancellationToken = default
    )
    {
        var proven = new HashSet<(ShareReport Report, string Member)>();
        var inDoubt = coverPageCounts
            .Where(count => NonCommonShareClass.IsInDoubt(count.Member))
            .Distinct()
            .GroupBy(count => count.Report.IssuerId)
            .OrderBy(issuer => issuer.Key);
        foreach (var batch in inDoubt.Chunk(IssuerBatchSize))
        {
            var counts = batch.SelectMany(issuer => issuer).ToList();
            var figures = await ReadFigures(counts, cancellationToken);
            foreach (var count in counts)
                if (
                    figures.TryGetValue(count.Report, out var report)
                    && NonCommonShareClass.IsProven(count.Member, count.Value, report)
                )
                    proven.Add((count.Report, count.Member));
        }
        return new NonCommonShareClasses(proven);
    }

    // Only the figures that name a class in doubt or repeat its number.
    private async Task<Dictionary<ShareReport, List<ReportFigure>>> ReadFigures(
        List<ClassCount> counts,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = counts.Select(count => count.Report.IssuerId).Distinct().ToList();
        var filedDates = counts.Select(count => count.Report.FiledDate).Distinct().ToList();
        var classes = counts.Select(count => count.Member).Distinct().ToList();
        var numbers = counts
            .SelectMany(count => NonCommonShareClass.StatedAs(count.Value))
            .Distinct()
            .ToList();
        var evidence = concepts.GetMatching(
            [NonCommonShareClass.EvidenceTaxonomy],
            NonCommonShareClass.EvidenceConcepts
        );
        var members = facts.GetDimensionMembers();
        var rows = await (
            from fact in facts.GetByIssuerIds(issuerIds)
            where filedDates.Contains(fact.FiledDate)
            join concept in evidence on fact.FinancialConceptId equals concept.Id
            from pair in members
                .Where(member => member.DimensionSetKey == fact.DimensionsKey)
                .DefaultIfEmpty()
            where
                classes.Contains(pair.Member)
                || (
                    NonCommonShareClass.CountConcepts.Contains(concept.Tag)
                    && numbers.Contains(fact.Value)
                )
            select new
            {
                fact.Id,
                fact.EquityIssuerId,
                fact.FiledDate,
                fact.Form,
                concept.Tag,
                fact.Value,
                Axis = pair == null ? null : pair.Axis,
                Member = pair == null ? null : pair.Member,
            }
        ).ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.Id)
            .GroupBy(figure =>
            {
                var row = figure.First();
                return new ShareReport(row.EquityIssuerId, row.FiledDate, row.Form);
            })
            .ToDictionary(
                report => report.Key,
                report =>
                    report
                        .Select(figure => new ReportFigure(
                            figure.First().Tag,
                            figure.First().Value,
                            figure
                                .Where(row => row.Member != null)
                                .Select(row => (row.Axis, row.Member))
                                .ToList()
                        ))
                        .ToList()
            );
    }

    /// <summary>One class's count on a cover page.</summary>
    public sealed record ClassCount(ShareReport Report, string Member, decimal Value);
}

/// <summary>
/// A report by what the facts' covering index carries. The accession is not in it, and reading that for an
/// issuer's whole history would visit the table once per fact.
/// </summary>
public sealed record ShareReport(Guid IssuerId, DateOnly FiledDate, DocumentType Form);

/// <summary>The classes proven not to be common stock, by report.</summary>
public sealed class NonCommonShareClasses
{
    public static readonly NonCommonShareClasses None = new([]);

    private static readonly HashSet<string> NoMembers = [];

    private readonly Dictionary<ShareReport, HashSet<string>> _byReport;

    public NonCommonShareClasses(IEnumerable<(ShareReport Report, string Member)> proven) =>
        _byReport = proven
            .GroupBy(entry => entry.Report, entry => entry.Member)
            .ToDictionary(report => report.Key, report => report.ToHashSet(StringComparer.Ordinal));

    public IReadOnlySet<string> In(ShareReport report) =>
        _byReport.GetValueOrDefault(report, NoMembers);

    /// <summary>Every proven class in a fixed order, for a fingerprint of the inputs.</summary>
    internal IReadOnlyList<string> Fingerprint() =>
        _byReport
            .SelectMany(report =>
                report.Value.Select(member =>
                    $"{report.Key.FiledDate:O} {report.Key.Form.Value} {member}"
                )
            )
            .Order(StringComparer.Ordinal)
            .ToList();
}
