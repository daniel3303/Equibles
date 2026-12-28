using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Mcp.Helpers;

/// <summary>
/// Whether the earliest filing on record that states a value is the report on that period or a later one: structured
/// data can begin years after the first report. Only the period the stored filing says it covers settles it. How long
/// after the period it was filed, or how late its other figures end, proves nothing.
/// </summary>
internal sealed class SourceReports
{
    public const string Header = " Source Report |";
    public const string Separator = "---------------|";

    public const string Note =
        "Each value is from the earliest filing on record that states the period, with that filing's own form and date. "
        + "Source Report: 'own period' is the report on that period; 'own period, amended' is an amendment of it; "
        + "'later report' covers a later period and repeats this one; 'earliest available' means the filing's own "
        + "period does not settle which it is, so an earlier report may state another figure.";

    public const string CardNote =
        "Values are the earliest available. Some come from a later or unconfirmed report.";

    private readonly Dictionary<FinancialFact, SourceReport> _reports = new(
        ReferenceEqualityComparer.Instance
    );

    public static SourceReports None { get; } = new();

    public static async Task<SourceReports> Load(
        DocumentRepository documents,
        IReadOnlyCollection<FinancialFact> rows
    )
    {
        // A value added up from parts carries one part's filing, which need not state the others. A bank's sum
        // (BankTopLine) comes from one filing.
        var candidates = rows.Where(f =>
                f.Form != null
                && !DepreciationTotal.IsSum(f)
                && AnchoredStandIns.Of(f)?.ReadsParts != true
            )
            .ToList();
        if (documents == null || candidates.Count == 0)
            return None;

        var issuers = candidates.Select(f => f.EquityIssuerId).Distinct().ToArray();
        var ids = candidates.Select(f => f.DocumentId).OfType<Guid>().Distinct().ToArray();
        var accessions = candidates
            .Select(f => f.AccessionNumber)
            .Where(accession => !string.IsNullOrWhiteSpace(accession))
            .Distinct()
            .ToArray();
        var filings = await documents
            .GetAll()
            .Where(d =>
                issuers.Contains(d.EquityIssuerId)
                && (ids.Contains(d.Id) || accessions.Contains(d.AccessionNumber))
            )
            .Select(d => new
            {
                d.Id,
                d.EquityIssuerId,
                d.DocumentType,
                d.AccessionNumber,
                d.ReportingForDate,
            })
            .ToListAsync();

        var reports = new SourceReports();
        foreach (var fact in candidates)
        {
            var periods = filings
                .Where(d =>
                    d.EquityIssuerId == fact.EquityIssuerId
                    && d.DocumentType == StatementTableForms.Filed(fact.Form)
                    && (
                        string.IsNullOrWhiteSpace(fact.AccessionNumber)
                            ? d.Id == fact.DocumentId
                            : d.AccessionNumber == fact.AccessionNumber
                    )
                )
                .Select(d => Document.StatedPeriod(d.ReportingForDate))
                .Distinct()
                .ToList();
            if (periods is [{ } period] && Of(fact, period) is { } report)
                reports._reports[fact] = report;
        }
        return reports;
    }

    public SourceReport Of(FinancialFact fact) =>
        _reports.GetValueOrDefault(fact, SourceReport.Unconfirmed);

    public static string Cell(SourceReport report) =>
        report.Kind switch
        {
            SourceReportKind.OwnPeriod => "own period",
            SourceReportKind.OwnPeriodAmended => "own period, amended",
            SourceReportKind.LaterReport =>
                $"later report (period ended {report.ReportPeriodEnd:yyyy-MM-dd})",
            _ => "earliest available",
        };

    // Null where the two ends are neither one day nor a whole reporting period apart: a 52-week filer's stated date can
    // miss its period's last day, and a cover page counts shares after it.
    private static SourceReport Of(FinancialFact fact, DateOnly period) =>
        period == fact.PeriodEnd
            ? new(
                SecForms.Find(StatementTableForms.Filed(fact.Form))?.AmendmentOf == null
                    ? SourceReportKind.OwnPeriod
                    : SourceReportKind.OwnPeriodAmended,
                period
            )
        : period.DayNumber - fact.PeriodEnd.DayNumber >= FiscalPeriodSpanDays.MinQuarter
            ? new(SourceReportKind.LaterReport, period)
        : null;
}
