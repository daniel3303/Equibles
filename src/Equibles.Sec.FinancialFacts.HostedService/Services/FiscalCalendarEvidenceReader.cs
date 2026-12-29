using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>Reads historical calendars from reported annual spans and captured filing metadata.</summary>
[Service]
public class FiscalCalendarEvidenceReader(
    IServiceScopeFactory scopeFactory,
    IFileManager fileManager,
    InlineXbrlParser inlineParser,
    StandaloneXbrlParser standaloneParser = null
)
{
    private const int CalendarDocumentBatchSize = 16;
    private const long MaxCalendarEnvelopeBytes = 50 * 1024 * 1024;

    public async Task<HistoricalFiscalCalendar> Read(
        Guid issuerId,
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> incomingAnnualPeriods,
        CancellationToken cancellationToken,
        AnnualReportEvidence incomingAnnualReports = null,
        // Whether the company names its years for the calendar year they end in; null reads the stored naming.
        bool? namesYearsForTheirEnd = null
    )
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var stock = await db.Set<EquityIssuer>()
            .AsNoTracking()
            .SingleAsync(issuer => issuer.Id == issuerId, cancellationToken);
        var liveDocuments = new DocumentRepository(db).GetLiveDocuments();
        var annualReports = await liveDocuments
            .Where(d =>
                d.EquityIssuerId == stock.Id
                && (
                    d.DocumentType == DocumentType.TenK
                    || d.DocumentType == DocumentType.TwentyF
                    || d.DocumentType == DocumentType.FortyF
                    || d.DocumentType == DocumentType.NCsr
                )
            )
            .Select(d => new { d.ReportingForDate, Fund = d.DocumentType == DocumentType.NCsr })
            .Distinct()
            .ToListAsync(cancellationToken);
        var annualDates = annualReports.Select(r => r.ReportingForDate).Distinct().ToList();
        var companyAnnualDates = annualReports
            .Where(r => !r.Fund)
            .Select(r => r.ReportingForDate)
            .ToHashSet();
        var stored = await db.Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == stock.Id
                && f.DimensionsKey == ""
                && f.PeriodType == FactPeriodType.Duration
                && (
                    f.Form == DocumentType.TenK
                    || f.Form == DocumentType.TwentyF
                    || f.Form == DocumentType.FortyF
                    || f.Form == DocumentType.NCsr
                )
                && f.PeriodEnd >= f.PeriodStart.AddDays(350)
                && f.PeriodEnd <= f.PeriodStart.AddDays(380)
                && annualDates.Contains(f.PeriodEnd)
            )
            .Select(f => new { f.PeriodStart, f.PeriodEnd })
            .Distinct()
            .ToListAsync(cancellationToken);
        var reportedAnnualPeriods = stored
            .Select(f => (Start: f.PeriodStart, End: f.PeriodEnd))
            .Concat(
                incomingAnnualPeriods.Where(p =>
                    annualDates.Contains(p.End)
                    && p.End.DayNumber - p.Start.DayNumber is >= 350 and <= 380
                )
            )
            .Distinct()
            .ToArray();
        var observations = new List<ParsedFiscalYearEnd>();
        var calendarChanged =
            stock.FiscalYearEndMonth is >= 1 and <= 12
            && stock.FiscalYearEndDay is >= 1 and <= 31
            && reportedAnnualPeriods.Any(p =>
                !HistoricalFiscalCalendar.EndsOnCalendar(
                    p.End,
                    stock.FiscalYearEndMonth,
                    stock.FiscalYearEndDay
                )
            );
        // A fund's N-CSR span places the calendar only once the spans show a change, when it gives the year a fund's
        // later filings follow; otherwise it agrees with the stored year end, and leaving it out keeps the fingerprint.
        // Under a year end read from the annual reports it stays out as well, so a quarter keeps the label it had
        // while the company had none.
        var annualPeriods =
            calendarChanged && !stock.FiscalYearEndFromReports
                ? reportedAnnualPeriods
                : reportedAnnualPeriods.Where(p => companyAnnualDates.Contains(p.End)).ToArray();
        if (calendarChanged)
        {
            // Retain metadata for gaps between ordinary annual spans, including transition
            // years, even after a later annual report adopts the current calendar.
            var candidates = await liveDocuments
                .Where(d =>
                    d.EquityIssuerId == stock.Id
                    && (
                        d.DocumentType == DocumentType.TenQ
                        || d.DocumentType == DocumentType.TenK
                        || d.DocumentType == DocumentType.TwentyF
                        || d.DocumentType == DocumentType.FortyF
                    )
                )
                .Select(d => new { d.Id, d.ReportingForDate })
                .ToListAsync(cancellationToken);
            var evidenceIds = candidates
                .Where(d =>
                    !annualPeriods.Any(p =>
                        d.ReportingForDate >= p.Start && d.ReportingForDate <= p.End
                    )
                )
                .OrderBy(d => d.ReportingForDate)
                .ThenBy(d => d.Id)
                .Select(d => d.Id)
                .ToArray();
            var ciks = stock.SecondaryCiks.Append(stock.Cik).ToArray();
            // A missing historical envelope only withholds evidence for its own periods.
            // Read every gap in bounded batches so long histories cannot starve newer filings.
            foreach (var batch in evidenceIds.Chunk(CalendarDocumentBatchSize))
            {
                var documents = await liveDocuments
                    .AsNoTracking()
                    .Where(d =>
                        batch.Contains(d.Id)
                        && d.XbrlStatus == XbrlCaptureStatus.Captured
                        && (
                            d.XbrlType == XbrlType.InlineIxbrl
                            || d.XbrlType == XbrlType.StandaloneXbrl
                        )
                        && d.XbrlContent != null
                        && d.XbrlUncompressedSize != null
                        && d.XbrlUncompressedSize <= MaxCalendarEnvelopeBytes
                    )
                    .Include(d => d.XbrlContent)
                    .ToListAsync(cancellationToken);
                foreach (var document in documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = GzipCompressor.Decompress(
                        await fileManager.GetContent(document.XbrlContent)
                    );
                    if (bytes.LongLength > MaxCalendarEnvelopeBytes)
                        continue;
                    var envelope = Encoding.UTF8.GetString(bytes);
                    var evidence =
                        document.XbrlType == XbrlType.StandaloneXbrl
                            ? (standaloneParser ?? new StandaloneXbrlParser()).ParseFiscalYearEnds(
                                envelope
                            )
                            : inlineParser.ParseEnvelope(envelope).FiscalYearEnds;
                    observations.AddRange(
                        evidence.Where(o =>
                            o.PeriodEnd == document.ReportingForDate
                            && ciks.Any(cik => SameCik(o.Cik, cik))
                        )
                    );
                }
            }
        }
        // When the caller supplies no filing evidence, placement uses the last strict filing read.
        var eras =
            stock.FiscalYearEndMonth == null
            && (namesYearsForTheirEnd ?? stock.FilingFiscalYearLabelOffset == 0)
                ? (await StoredAnnualReports(db, stock.Id, cancellationToken))
                    .With(incomingAnnualReports ?? AnnualReportEvidence.None)
                    .Eras()
                : [];
        // HistoricalFiscalCalendar refuses missing or conflicting evidence per fact;
        // neither condition invalidates independent, source-backed annual spans.
        return new HistoricalFiscalCalendar(
            annualPeriods,
            observations,
            stock.FiscalYearEndMonth,
            stock.FiscalYearEndDay,
            calendarChanged,
            eras,
            stock.FiscalYearEndFromReports
        );
    }

    // What the annual reports already imported state, so a filing read on its own is placed on the
    // calendar the whole history shows.
    private static async Task<AnnualReportEvidence> StoredAnnualReports(
        EquiblesFinancialDbContext db,
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var compared = AnnualReportEvidence.ComparedTags;
        var stored = await db.Set<FinancialFact>()
            .AsNoTracking()
            .Where(f =>
                f.EquityIssuerId == issuerId
                && f.DimensionsKey == ""
                && f.Source == FinancialFactSource.CompanyFacts
                && (
                    f.Form == DocumentType.TenK
                    || f.Form == DocumentType.TwentyF
                    || f.Form == DocumentType.FortyF
                    || f.Form == DocumentType.TenKa
                    || f.Form == DocumentType.TwentyFa
                    || f.Form == DocumentType.FortyFa
                )
                && (
                    compared.Contains(f.FinancialConcept.Tag)
                    || (
                        f.PeriodEnd >= f.PeriodStart.AddDays(350)
                        && f.PeriodEnd <= f.PeriodStart.AddDays(380)
                    )
                )
            )
            .Select(f => new AnnualReportFigure(
                f.FinancialConcept.Tag,
                f.Unit,
                f.PeriodStart,
                f.PeriodEnd,
                f.Value,
                f.AccessionNumber,
                f.FiledDate,
                f.Form == DocumentType.TenKa
                    || f.Form == DocumentType.TwentyFa
                    || f.Form == DocumentType.FortyFa
            ))
            .ToListAsync(cancellationToken);
        return new AnnualReportEvidence(stored);
    }

    private static bool SameCik(string left, string right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && left.Trim().TrimStart('0') == right.Trim().TrimStart('0');
}
