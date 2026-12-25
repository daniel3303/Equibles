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
        var common = new HashSet<(ShareReport Report, string Member)>();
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
                if (figures.TryGetValue(count.Report, out var report))
                {
                    if (NonCommonShareClass.IsProven(count.Member, count.Value, report))
                        proven.Add((count.Report, count.Member));
                    else if (NonCommonShareClass.StatesAsCommon(count.Member, report))
                        common.Add((count.Report, count.Member));
                }
        }
        return new NonCommonShareClasses(proven, common);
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
    private readonly HashSet<(ShareReport Report, string Member)> _common;
    private readonly ILookup<Guid, KeyValuePair<ShareReport, HashSet<string>>> _byIssuer;
    private readonly DateOnly? _day;

    /// <param name="proven">The classes a report proves not to be common stock.</param>
    /// <param name="common">The classes a report states as common stock.</param>
    public NonCommonShareClasses(
        IEnumerable<(ShareReport Report, string Member)> proven,
        IEnumerable<(ShareReport Report, string Member)> common = null
    )
    {
        _byReport = proven
            .GroupBy(entry => entry.Report, entry => entry.Member)
            .ToDictionary(report => report.Key, report => report.ToHashSet(StringComparer.Ordinal));
        _common = common?.ToHashSet() ?? [];
    }

    private NonCommonShareClasses(NonCommonShareClasses classes, DateOnly? day)
    {
        _byReport = classes._byReport;
        _common = classes._common;
        _byIssuer = _byReport.ToLookup(report => report.Key.IssuerId);
        _day = day;
    }

    /// <summary>
    /// The same classes, each left out of every report of its issuer once one filed by <paramref name="day"/> proves
    /// it: a class keeps its member from report to report, but the figure that proves it may stand in one alone. A
    /// report that states the class as common stock keeps it.
    /// </summary>
    public NonCommonShareClasses InEveryReport(DateOnly day) => new(this, day);

    /// <summary>
    /// As <see cref="InEveryReport"/>, each report read on the day it was filed: for counts of many days at once, none of
    /// which may know what a later report proved.
    /// </summary>
    public NonCommonShareClasses InLaterReports() => new(this, day: null);

    public IReadOnlySet<string> In(ShareReport report)
    {
        var own = _byReport.GetValueOrDefault(report, NoMembers);
        if (_byIssuer == null)
            return own;
        var day = _day ?? report.FiledDate;
        return _byIssuer[report.IssuerId]
            .Where(proven => proven.Key.FiledDate <= day)
            .SelectMany(proven => proven.Value)
            .Where(member => !_common.Contains((report, member)))
            .Union(own)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Every proven class, and every report that keeps one as common stock, in a fixed order, for a fingerprint of the
    /// inputs.
    /// </summary>
    internal IReadOnlyList<string> Fingerprint()
    {
        var proven = _byReport
            .SelectMany(report =>
                report.Value.Select(member => (Report: report.Key, Member: member))
            )
            .ToList();
        return proven
            .Select(entry => Line("", entry))
            .Concat(
                _common
                    .Where(entry => proven.Exists(other => other.Member == entry.Member))
                    .Select(entry => Line("common ", entry))
            )
            .Order(StringComparer.Ordinal)
            .ToList();

        static string Line(string kind, (ShareReport Report, string Member) entry) =>
            $"{kind}{entry.Report.FiledDate:O} {entry.Report.Form.Value} {entry.Member}";
    }
}
