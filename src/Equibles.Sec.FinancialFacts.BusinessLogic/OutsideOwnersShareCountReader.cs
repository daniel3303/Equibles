using Equibles.CorporateActions.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads which cover-page counts their own reports prove not to be the common stock of outside owners
/// (<see cref="OutsideOwnersShareCount"/>), and which stay unproven after such a proof (<see cref="CoverPageTrail"/>).
/// One statement answers up to <see cref="IssuerBatchSize"/> issuers.
/// </summary>
public sealed class OutsideOwnersShareCountReader(
    FinancialFactRepository facts,
    FinancialConceptRepository concepts,
    StockSplitRepository stockSplits
)
{
    private const int IssuerBatchSize = 100;

    private static readonly DocumentType[] Forms =
    [
        DocumentType.TenK,
        DocumentType.TenKa,
        DocumentType.TenQ,
        DocumentType.TenQa,
    ];

    /// <summary>
    /// The corrected and the unproven counts among <paramref name="counts"/>; a count that stands is absent.
    /// </summary>
    /// <param name="notCommon">
    /// The classes proven not to be common stock, as the counts leave them out. A count that differs from its report's
    /// other classes is not judged.
    /// </param>
    public async Task<IReadOnlyDictionary<CoverCount, ShareCountFinding>> Read(
        IEnumerable<CoverCount> counts,
        NonCommonShareClasses notCommon,
        CancellationToken cancellationToken = default
    )
    {
        var findings = new Dictionary<CoverCount, ShareCountFinding>();
        var issuers = counts
            .Where(count => count.Shares > 0 && Forms.Contains(count.Report.Form))
            .Distinct()
            .GroupBy(count => count.Report.IssuerId)
            // A statement reads back from its oldest count, so counts of one age share it: a count from last year would
            // make it read a year more of ninety-nine companies with a current one.
            .OrderBy(issuer => issuer.Min(count => count.AsOf))
            .ThenBy(issuer => issuer.Key);
        foreach (var batch in issuers.Chunk(IssuerBatchSize))
        {
            var reports = await ReadReports(
                batch.SelectMany(issuer => issuer).ToList(),
                cancellationToken
            );
            var trails = batch
                .SelectMany(issuer => issuer)
                .Select(count =>
                    (
                        Count: count,
                        Trail: CoverPageTrail.Of(
                            count,
                            reports[count.Report.IssuerId],
                            notCommon.In(count.Report)
                        )
                    )
                )
                .ToList();
            var splits = await new ShareCountSplitReader(stockSplits).Read(
                trails
                    .Where(line => line.Trail.ReachesBackToAProof)
                    .Select(line => line.Count.Report.IssuerId)
                    .Distinct()
                    .ToList(),
                cancellationToken
            );
            foreach (var (count, trail) in trails)
                if (trail.Finding(splits[count.Report.IssuerId]) is { } finding)
                    findings.Add(count, finding);
        }
        return findings;
    }

    private async Task<ILookup<Guid, ReportShareFigures>> ReadReports(
        List<CoverCount> counts,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = counts.Select(count => count.Report.IssuerId).Distinct().ToList();
        var oldest = counts.Min(count => count.AsOf).AddDays(-CoverPageTrail.HistoryDays);
        var newest = counts.Max(count => count.Report.FiledDate);
        var keys = await concepts.Resolve(
            [FactTaxonomy.Dei, FactTaxonomy.UsGaap],
            ReportShareFigures.Concepts,
            cancellationToken
        );
        var tagOf = keys.ToDictionary(key => key.Id, key => key.Tag);
        var conceptIds = tagOf.Keys.ToList();
        var members = facts.GetDimensionMembers();
        var rows = await (
            from fact in facts.GetByIssuerIds(issuerIds)
            where
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.PeriodEnd >= oldest
                && fact.FiledDate <= newest
                && Forms.Contains(fact.Form)
            from pair in members
                .Where(member => member.DimensionSetKey == fact.DimensionsKey)
                .DefaultIfEmpty()
            select new
            {
                fact.Id,
                fact.EquityIssuerId,
                fact.FinancialConceptId,
                fact.FiledDate,
                fact.Form,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.Value,
                fact.Unit,
                Axis = pair == null ? null : pair.Axis,
                Member = pair == null ? null : pair.Member,
            }
        ).ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.Id)
            .OrderBy(figure => figure.Key)
            .GroupBy(figure =>
            {
                var row = figure.First();
                return new ShareReport(row.EquityIssuerId, row.FiledDate, row.Form);
            })
            .ToLookup(
                report => report.Key.IssuerId,
                report => new ReportShareFigures(
                    report.Key,
                    report
                        .Select(figure => new ReportFigure(
                            tagOf[figure.First().FinancialConceptId],
                            figure.First().Value,
                            figure
                                .Where(row => row.Member != null)
                                .Select(row => (row.Axis, row.Member))
                                .ToList()
                        )
                        {
                            Unit = figure.First().Unit,
                            PeriodStart = figure.First().PeriodStart,
                            PeriodEnd = figure.First().PeriodEnd,
                        })
                        .ToList()
                )
            );
    }

    /// <summary>
    /// The common stock one report counts, and the day it is stated for: on its cover page or, where that states none,
    /// on its balance sheet (<see cref="NewerReportShareCountReader"/>).
    /// </summary>
    public sealed record CoverCount(ShareReport Report, DateOnly AsOf, decimal Shares)
    {
        public bool IsFromBalanceSheet { get; init; }
    }
}
