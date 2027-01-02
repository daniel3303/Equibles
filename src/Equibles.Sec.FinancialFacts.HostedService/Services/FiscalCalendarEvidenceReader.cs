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
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>Reads historical calendars from reported annual spans and captured filing metadata.</summary>
[Service]
public class FiscalCalendarEvidenceReader(
    IServiceScopeFactory scopeFactory,
    IFileManager fileManager,
    InlineXbrlParser inlineParser,
    StandaloneXbrlParser standaloneParser = null,
    ILogger<FiscalCalendarEvidenceReader> logger = null
)
{
    private const int CalendarDocumentBatchSize = 16;
    private const long MaxCalendarEnvelopeBytes = Document.MaxParseableXbrlBytes;

    // How far an archived report's own evidence is looked for: the three years an annual report compares with their
    // opening balances, and the later reports of its own fiscal year. ArchivedReportExtraction watches the same range.
    internal const int ArchivedEvidenceYearsBefore = 4;
    internal const int ArchivedEvidenceYearsAfter = 1;

    private static readonly DocumentType[] LiveAnnualForms =
    [
        DocumentType.TenK,
        DocumentType.TwentyF,
        DocumentType.FortyF,
        DocumentType.NCsr,
    ];

    private static readonly DocumentType[] LiveEvidenceForms =
    [
        DocumentType.TenQ,
        DocumentType.TenK,
        DocumentType.TwentyF,
        DocumentType.FortyF,
    ];

    /// <summary>
    /// The annual reports whose spans place an archived report. An amendment counts, as an archive can hold one without
    /// its original.
    /// </summary>
    internal static readonly DocumentType[] ArchivedAnnualForms =
    [
        DocumentType.TenK,
        DocumentType.TenKa,
        DocumentType.TwentyF,
        DocumentType.TwentyFa,
        DocumentType.FortyF,
        DocumentType.FortyFa,
    ];

    /// <summary>The calendar of a followed filer's reports. Archived reports and the facts read from them stay out.</summary>
    public Task<HistoricalFiscalCalendar> Read(
        Guid issuerId,
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> incomingAnnualPeriods,
        CancellationToken cancellationToken,
        AnnualReportEvidence incomingAnnualReports = null,
        // Whether the company names its years for the calendar year they end in; null reads the stored naming.
        bool? namesYearsForTheirEnd = null
    ) =>
        Read(
            issuerId,
            incomingAnnualPeriods,
            archived: null,
            filerCik: null,
            cancellationToken,
            incomingAnnualReports,
            namesYearsForTheirEnd
        );

    /// <summary>
    /// The calendar one archived report is placed by: annual spans its issuer's reports state, archived ones included,
    /// and the year ends the reports around it declare. The issuer's recorded year end is never used, as it describes
    /// the company's last years and would misplace an earlier calendar, so a period without evidence is refused. Of the
    /// year ends declared only those of <paramref name="filerCik"/> count, never another registrant's.
    /// </summary>
    public Task<HistoricalFiscalCalendar> ReadForArchived(
        Document document,
        string filerCik,
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> incomingAnnualPeriods,
        CancellationToken cancellationToken
    ) =>
        Read(document.EquityIssuerId, incomingAnnualPeriods, document, filerCik, cancellationToken);

    private async Task<HistoricalFiscalCalendar> Read(
        Guid issuerId,
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> incomingAnnualPeriods,
        Document archived,
        string filerCik,
        CancellationToken cancellationToken,
        AnnualReportEvidence incomingAnnualReports = null,
        bool? namesYearsForTheirEnd = null
    )
    {
        DateOnly? archivePeriodEnd = null;
        if (archived != null)
        {
            archivePeriodEnd = archived.StatedReportingForDate;
            if (archivePeriodEnd == null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new HistoricalFiscalCalendar(
                    [],
                    [],
                    currentMonth: null,
                    currentDay: null,
                    requiresHistoricalEvidence: true
                );
            }
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var stock = await db.Set<EquityIssuer>()
            .AsNoTracking()
            .SingleAsync(issuer => issuer.Id == issuerId, cancellationToken);
        var repository = new DocumentRepository(db);
        var sources = (
            archived == null ? repository.GetLiveDocuments() : repository.GetAll()
        ).Where(d => d.ReportingForDate > DateOnly.MinValue);
        if (archivePeriodEnd is { } periodEnd)
        {
            var from = periodEnd.AddYears(-ArchivedEvidenceYearsBefore);
            var to = periodEnd.AddYears(ArchivedEvidenceYearsAfter);
            sources = sources.Where(d => d.ReportingForDate >= from && d.ReportingForDate <= to);
        }
        var annualForms = archived == null ? LiveAnnualForms : ArchivedAnnualForms;
        var annualReports = await sources
            .Where(d => d.EquityIssuerId == stock.Id && annualForms.Contains(d.DocumentType))
            .Select(d => new
            {
                PeriodEnd = d.StatedReportingForDate.Value,
                Fund = d.DocumentType == DocumentType.NCsr,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        var annualDates = annualReports.Select(r => r.PeriodEnd).Distinct().ToList();
        var companyAnnualDates = annualReports
            .Where(r => !r.Fund)
            .Select(r => r.PeriodEnd)
            .ToHashSet();
        // Live: an archived report can state a year a live one also states, a day apart; its span would change the live
        // calendar's fingerprint and send every report of the issuer back.
        // Archived: a filer's own concept is stored without a check of whose it is, so its span proves no year here.
        // What this report stated at an earlier read is restated by the periods it brings.
        var facts =
            archived == null
                ? db.Set<FinancialFact>()
                    .Where(f =>
                        !db.Set<SecArchiveDocument>().Any(a => a.DocumentId == f.DocumentId)
                    )
                : db.Set<FinancialFact>()
                    .Where(f =>
                        f.FinancialConcept.Taxonomy != FactTaxonomy.Custom
                        && (f.DocumentId == null || f.DocumentId != archived.Id)
                    );
        var stored = await facts
            .Where(f =>
                f.EquityIssuerId == stock.Id
                && f.DimensionsKey == ""
                && f.PeriodType == FactPeriodType.Duration
                && annualForms.Contains(f.Form)
                && f.PeriodEnd >= f.PeriodStart.AddDays(350)
                && f.PeriodEnd <= f.PeriodStart.AddDays(380)
                && annualDates.Contains(f.PeriodEnd)
            )
            .Select(f => new
            {
                f.PeriodStart,
                f.PeriodEnd,
                CompanyFactsAccession = f.Source == FinancialFactSource.CompanyFacts
                && f.Form == DocumentType.TenK
                    ? f.AccessionNumber
                    : null,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        // A stored Company Facts span is subject to the same cover verdict as an incoming one, even before cleanup.
        var ownershipReader = new CompanyFactsOwnership(scopeFactory);
        var ownership = await ownershipReader.Read(
            stock,
            stored
                .Select(f => f.CompanyFactsAccession)
                .Where(accession => accession != null)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken
        );
        var reportedAnnualPeriods = stored
            .Where(f => !ownership.Withholds(f.CompanyFactsAccession))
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
        var needsEvidence = archived != null || calendarChanged;
        var annualPeriods =
            archived != null || (calendarChanged && !stock.FiscalYearEndFromReports)
                ? reportedAnnualPeriods
                : reportedAnnualPeriods.Where(p => companyAnnualDates.Contains(p.End)).ToArray();
        if (needsEvidence)
        {
            // Retain metadata for gaps between ordinary annual spans, including transition
            // years, even after a later annual report adopts the current calendar.
            var evidenceForms =
                archived == null
                    ? LiveEvidenceForms
                    : XbrlFactExtractionService.FinancialStatementForms;
            var reports = sources.Where(d =>
                d.EquityIssuerId == stock.Id && evidenceForms.Contains(d.DocumentType)
            );
            var candidates = await reports
                .Select(d => new { d.Id, PeriodEnd = d.StatedReportingForDate.Value })
                .ToListAsync(cancellationToken);
            var evidenceIds = candidates
                .Where(d => !annualPeriods.Any(p => d.PeriodEnd >= p.Start && d.PeriodEnd <= p.End))
                .OrderBy(d => d.PeriodEnd)
                .ThenBy(d => d.Id)
                .Select(d => d.Id)
                .ToArray();
            var ciks =
                archived == null ? stock.SecondaryCiks.Append(stock.Cik).ToArray() : [filerCik];
            // A missing historical envelope only withholds evidence for its own periods.
            // Read every gap in bounded batches so long histories cannot starve newer filings.
            foreach (var batch in evidenceIds.Chunk(CalendarDocumentBatchSize))
            {
                var documents = await sources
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
                    IReadOnlyCollection<ParsedFiscalYearEnd> evidence;
                    try
                    {
                        evidence = await DeclaredYearEnds(document, cancellationToken);
                    }
                    // The archived report being read proves its own year; another one's broken file only withholds what
                    // that file would have declared.
                    catch (Exception ex)
                        when (archived != null
                            && document.Id != archived.Id
                            && ex is not OperationCanceledException
                        )
                    {
                        logger?.LogWarning(
                            ex,
                            "Could not read the fiscal year end document {DocumentId} declares; archived document {ArchivedId} is read without it",
                            document.Id,
                            archived.Id
                        );
                        continue;
                    }
                    observations.AddRange(
                        evidence.Where(o =>
                            o.PeriodEnd == document.StatedReportingForDate
                            && ciks.Any(cik => SameCik(o.Cik, cik))
                        )
                    );
                }
            }
        }
        // An archive uses its nearby filing evidence alone. The issuer's current year end and live eras
        // cannot place an archived period, so there is no need to read the live reports that establish those eras.
        if (archived != null)
            return new HistoricalFiscalCalendar(
                annualPeriods,
                observations,
                currentMonth: null,
                currentDay: null,
                requiresHistoricalEvidence: true
            );

        // When the caller supplies no filing evidence, placement uses the last strict filing read.
        var eras =
            stock.FiscalYearEndMonth == null
            && (namesYearsForTheirEnd ?? stock.FilingFiscalYearLabelOffset == 0)
                ? (await StoredAnnualReports(db, stock, ownershipReader, cancellationToken))
                    .With(incomingAnnualReports ?? AnnualReportEvidence.None)
                    .Eras()
                : [];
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
        EquityIssuer issuer,
        CompanyFactsOwnership ownershipReader,
        CancellationToken cancellationToken
    )
    {
        var compared = AnnualReportEvidence.ComparedTags;
        var stored = await db.Set<FinancialFact>()
            .AsNoTracking()
            .Where(f =>
                f.EquityIssuerId == issuer.Id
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
            .Select(f => new
            {
                Domestic = f.Form == DocumentType.TenK || f.Form == DocumentType.TenKa,
                Figure = new AnnualReportFigure(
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
                ),
            })
            .ToListAsync(cancellationToken);
        var ownership = await ownershipReader.Read(
            issuer,
            stored
                .Where(row => row.Domestic && row.Figure.Accession != null)
                .Select(row => row.Figure.Accession)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            cancellationToken
        );
        return new AnnualReportEvidence(
            stored
                .Where(row => !row.Domestic || !ownership.Withholds(row.Figure.Accession))
                .Select(row => row.Figure)
                .ToList()
        );
    }

    // None from an envelope above the size limit.
    private async Task<IReadOnlyCollection<ParsedFiscalYearEnd>> DeclaredYearEnds(
        Document document,
        CancellationToken cancellationToken
    )
    {
        var bytes = await GzipCompressor.ReadBounded(
            fileManager,
            document.XbrlContent,
            MaxCalendarEnvelopeBytes,
            cancellationToken
        );
        if (bytes == null)
            return [];
        var envelope = Encoding.UTF8.GetString(bytes);
        return document.XbrlType == XbrlType.StandaloneXbrl
            ? (standaloneParser ?? new StandaloneXbrlParser()).ParseFiscalYearEnds(envelope)
            : inlineParser.ParseEnvelope(envelope).FiscalYearEnds;
    }

    private static bool SameCik(string left, string right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && left.Trim().TrimStart('0') == right.Trim().TrimStart('0');
}
