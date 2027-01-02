using System.Text;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads the trading arrangements a 10-Q or 10-K discloses under Regulation S-K Item 408(a) from
/// the document's captured inline XBRL envelope and stores one <see cref="InsiderTradingPlan"/>
/// per arrangement and action. Purely local work: the envelope is already stored.
/// </summary>
public class InsiderTradingPlanReadService
{
    /// <summary>Bump after a reader change to re-read every captured report.</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Item 408(a) applies to reports for periods ending on or after 1 April 2023, so nothing
    /// filed before that day carries the tags.
    /// </summary>
    public static readonly DateOnly FirstFiledOn = new(2023, 4, 1);

    // The parse materialises the whole envelope and its DOM; a nine-figure envelope can exhaust
    // the worker's memory, and the fact extraction refuses the same documents.
    internal const long MaxParseableEnvelopeBytes = Document.MaxParseableXbrlBytes;

    // Constructed here, as the European report reader does: the host registers the parser only
    // with the financial-facts worker, which this reader must not need.
    private readonly InlineXbrlParser _parser = new();
    private readonly IFileManager _fileManager;
    private readonly InsiderTradingPlanRepository _plans;

    public InsiderTradingPlanReadService(
        IFileManager fileManager,
        InsiderTradingPlanRepository plans
    )
    {
        _fileManager = fileManager;
        _plans = plans;
    }

    /// <summary>Unread inline 10-Q and 10-K documents that state the period they cover.</summary>
    public static IQueryable<Document> SelectDue(IQueryable<Document> documents) =>
        documents.Where(d =>
            (
                d.DocumentType == DocumentType.TenQ
                || d.DocumentType == DocumentType.TenQa
                || d.DocumentType == DocumentType.TenK
                || d.DocumentType == DocumentType.TenKa
            )
            && d.TradingPlansVersion < CurrentVersion
            && d.TradingPlansAttempts < Document.MaxTradingPlansAttempts
            && d.ReportingDate >= FirstFiledOn
            && d.ReportingForDate > DateOnly.MinValue
            && d.XbrlStatus == XbrlCaptureStatus.Captured
            && d.XbrlType == XbrlType.InlineIxbrl
        );

    /// <summary>
    /// Replaces what is stored for the document with the plans its envelope states, and returns
    /// how many it stored. The caller stamps the document and saves. Expects
    /// <c>document.XbrlContent</c> and <c>document.Issuer</c> to be loaded.
    /// </summary>
    public async Task<int> Read(Document document, CancellationToken cancellationToken)
    {
        if (document.StatedReportingForDate is not { } periodEnd)
            return 0;

        var plans = await ReadPlans(document, periodEnd, cancellationToken);

        var stored = await _plans
            .GetByIssuerPeriod(document.EquityIssuerId, periodEnd)
            .ToListAsync(cancellationToken);
        _plans.Delete(stored.Where(p => p.AccessionNumber == document.AccessionNumber));

        // One filing speaks for a period: an amendment that restates the disclosure replaces the
        // original's rows, and one that omits it (most do) leaves them in place.
        var others = stored.Where(p => p.AccessionNumber != document.AccessionNumber).ToList();
        if (plans.Count == 0 || others.Any(p => IsFiledAfter(p, document)))
            return 0;

        _plans.Delete(others);
        _plans.AddRange(plans);
        return plans.Count;
    }

    private async Task<List<InsiderTradingPlan>> ReadPlans(
        Document document,
        DateOnly periodEnd,
        CancellationToken cancellationToken
    )
    {
        if (document.XbrlContent == null || string.IsNullOrEmpty(document.AccessionNumber))
            return [];
        if (document.XbrlUncompressedSize > MaxParseableEnvelopeBytes)
            return [];

        var content = await GzipCompressor.ReadBounded(
            _fileManager,
            document.XbrlContent,
            MaxParseableEnvelopeBytes,
            cancellationToken
        );
        if (content == null)
            return [];

        var issuerCik = document.Issuer?.Cik?.TrimStart('0');
        return _parser
            .ParseTradingArrangements(Encoding.UTF8.GetString(content))
            // A combined report is stored once per registrant; each arrangement belongs to the
            // registrant whose context states it, not to every company on the cover.
            .Where(a =>
                string.IsNullOrEmpty(a.FilerCik)
                || string.IsNullOrEmpty(issuerCik)
                || a.FilerCik.TrimStart('0') == issuerCik
            )
            .SelectMany(a => ToPlans(document, periodEnd, a))
            .ToList();
    }

    // A context can flag an adoption and a termination at once (one arrangement replacing
    // another); each is its own row so every row states one action of one kind.
    private static IEnumerable<InsiderTradingPlan> ToPlans(
        Document document,
        DateOnly periodEnd,
        ParsedTradingArrangement arrangement
    )
    {
        if (arrangement.Rule10b51Adopted)
            yield return ToPlan(
                document,
                periodEnd,
                arrangement,
                InsiderTradingPlanAction.Adopted,
                true
            );
        if (arrangement.NonRule10b51Adopted)
            yield return ToPlan(
                document,
                periodEnd,
                arrangement,
                InsiderTradingPlanAction.Adopted,
                false
            );
        if (arrangement.Rule10b51Terminated)
            yield return ToPlan(
                document,
                periodEnd,
                arrangement,
                InsiderTradingPlanAction.Terminated,
                true
            );
        if (arrangement.NonRule10b51Terminated)
            yield return ToPlan(
                document,
                periodEnd,
                arrangement,
                InsiderTradingPlanAction.Terminated,
                false
            );
    }

    private static InsiderTradingPlan ToPlan(
        Document document,
        DateOnly periodEnd,
        ParsedTradingArrangement arrangement,
        InsiderTradingPlanAction action,
        bool isRule10b5One
    ) =>
        new()
        {
            EquityIssuerId = document.EquityIssuerId,
            AccessionNumber = document.AccessionNumber,
            FilingDate = document.ReportingDate,
            PeriodEnd = periodEnd,
            InsiderName = arrangement.IndividualName,
            InsiderTitle = arrangement.IndividualTitle,
            Action = action,
            IsRule10b5One = isRule10b5One,
            AdoptionDate = arrangement.AdoptionDate,
            TerminationDate = arrangement.TerminationDate,
            ExpirationDate = arrangement.ExpirationDate,
            DurationDays = arrangement.DurationDays,
            Shares = arrangement.SecuritiesAmount,
            Terms = arrangement.Terms,
        };

    internal static bool IsFiledAfter(InsiderTradingPlan plan, Document document) =>
        plan.FilingDate > document.ReportingDate
        || (
            plan.FilingDate == document.ReportingDate
            && string.CompareOrdinal(plan.AccessionNumber, document.AccessionNumber) > 0
        );
}
