using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads which cover-page counts their own reports prove not to be the common stock of outside owners
/// (<see cref="OutsideOwnersShareCount"/>). One statement answers up to <see cref="IssuerBatchSize"/> issuers.
/// </summary>
public sealed class OutsideOwnersShareCountReader(
    FinancialFactRepository facts,
    FinancialConceptRepository concepts
)
{
    private const int IssuerBatchSize = 100;

    // The two years in which an earlier cover page still tells how a company counts, and the quarter before a cover.
    private const int HistoryDays = 860;

    private static readonly DocumentType[] Forms =
    [
        DocumentType.TenK,
        DocumentType.TenKa,
        DocumentType.TenQ,
        DocumentType.TenQa,
    ];

    /// <summary>The corrections among <paramref name="counts"/>; a count that stands is absent.</summary>
    public async Task<IReadOnlyDictionary<CoverCount, ShareCountCorrection>> Read(
        IEnumerable<CoverCount> counts,
        CancellationToken cancellationToken = default
    )
    {
        var corrections = new Dictionary<CoverCount, ShareCountCorrection>();
        var issuers = counts
            .Where(count => count.Shares > 0 && Forms.Contains(count.Report.Form))
            .Distinct()
            .GroupBy(count => count.Report.IssuerId)
            .OrderBy(issuer => issuer.Key);
        foreach (var batch in issuers.Chunk(IssuerBatchSize))
        {
            var reports = await ReadReports(
                batch.SelectMany(issuer => issuer).ToList(),
                cancellationToken
            );
            var stated = batch
                .SelectMany(issuer => issuer)
                .Where(count => reports[count.Report.IssuerId].Any(r => r.Report == count.Report))
                .ToList();
            var notCommon = await ReadNotCommon(stated, reports, cancellationToken);
            foreach (var count in stated)
                if (
                    ShareReportHistory.Of(
                        count.Report,
                        reports[count.Report.IssuerId],
                        notCommon.In(count.Report)
                    )
                        is { } history
                    && history.Current.CoverDate == count.AsOf
                    && OutsideOwnersShareCount.Of(history, count.Shares) is { } correction
                )
                    corrections.Add(count, correction);
        }
        return corrections;
    }

    private async Task<ILookup<Guid, ReportShareFigures>> ReadReports(
        List<CoverCount> counts,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = counts.Select(count => count.Report.IssuerId).Distinct().ToList();
        var oldest = counts.Min(count => count.AsOf).AddDays(-HistoryDays);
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

    // Asked only of a cover page whose classes do not add up to the count: something was left out of it.
    private Task<NonCommonShareClasses> ReadNotCommon(
        List<CoverCount> counts,
        ILookup<Guid, ReportShareFigures> reports,
        CancellationToken cancellationToken
    ) =>
        new NonCommonShareClassReader(facts, concepts).Read(
            counts
                .Select(count =>
                    (
                        count.Report,
                        count.Shares,
                        Classes: reports[count.Report.IssuerId]
                            .First(report => report.Report == count.Report)
                            .Cover(NonCommonShareClasses.None.In(count.Report))
                    )
                )
                .Where(cover => cover.Classes.Values.Sum() != cover.Shares)
                .SelectMany(cover =>
                    cover.Classes.Select(line => new NonCommonShareClassReader.ClassCount(
                        cover.Report,
                        line.Key,
                        line.Value
                    ))
                ),
            cancellationToken
        );

    /// <summary>The common stock one report's cover page counts, and the day it is stated for.</summary>
    public sealed record CoverCount(ShareReport Report, DateOnly AsOf, decimal Shares);
}
