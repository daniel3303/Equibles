using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Reconstructs a filing's as-reported statements from its captured R-file bundle: unpacks the
/// bundle, parses each statement's <c>R#.htm</c> into a structured payload, classifies it into a
/// statement-kind tab, resolves the filing's fiscal identity once (from a duration statement, so
/// the balance sheet shares the filing's period), and replaces the document's existing statements
/// with the freshly parsed set. Purely local (no EDGAR), so a parser-version bump re-derives the
/// corpus from the stored bundles. The caller stamps the parser version and saves.
/// </summary>
[Service]
public class ReportedStatementsParseService
{
    private const string FilingSummaryFileName = "FilingSummary.xml";

    private readonly ReportedFinancialStatementRepository _statementRepository;
    private readonly IFileManager _fileManager;

    public ReportedStatementsParseService(
        ReportedFinancialStatementRepository statementRepository,
        IFileManager fileManager
    )
    {
        _statementRepository = statementRepository;
        _fileManager = fileManager;
    }

    /// <summary>
    /// Parses the document's captured bundle and replaces its reconstructed statements. Returns the
    /// number of statements written (0 when the bundle held nothing parseable — the stale set is
    /// still cleared).
    /// </summary>
    public async Task<int> Parse(Document document, CancellationToken cancellationToken)
    {
        if (document.ReportedStatementsContent == null)
        {
            throw new InvalidOperationException(
                $"Captured reported-statements content is missing for document {document.Id}."
            );
        }

        var bytes = await _fileManager.GetContent(document.ReportedStatementsContent);
        if (bytes is not { Length: > 0 })
        {
            throw new InvalidOperationException(
                $"Captured reported-statements content is empty for document {document.Id}."
            );
        }

        var files = ReportedStatementsBundle.Unpack(bytes);
        files.TryGetValue(FilingSummaryFileName, out var summaryXml);
        var reports = FilingSummaryParser.StatementReports(summaryXml);

        var parsed = new List<(FilingSummaryReport Report, RFileStatement Statement)>();
        foreach (var report in reports)
        {
            if (!files.TryGetValue(report.HtmlFileName, out var html))
            {
                continue;
            }
            var statement = RFileStatementParser.Parse(html);
            if (!statement.IsEmpty)
            {
                parsed.Add((report, statement));
            }
        }

        // Re-parse is idempotent: clear the document's prior statements, then write the new set.
        await _statementRepository.GetByDocument(document).ExecuteDeleteAsync(cancellationToken);
        if (parsed.Count == 0)
        {
            return 0;
        }

        var (fiscalYear, fiscalPeriod) = ResolveFilingFiscalIdentity(document, parsed);

        var entities = parsed
            .Select(p => Build(document, p.Report, p.Statement, fiscalYear, fiscalPeriod))
            .ToList();
        _statementRepository.AddRange(entities);
        return entities.Count;
    }

    /// <summary>
    /// Retires a captured-bundle row whose filesystem payload has disappeared and reopens the
    /// document for the network capture sweep. Existing parsed statements stay available until a
    /// replacement bundle is captured and parsed successfully.
    /// </summary>
    public void RequeueMissingBundle(Document document)
    {
        _fileManager.DeleteFile(document.ReportedStatementsContent);
        document.ReportedStatementsContent = null;
        document.ReportedStatementsContentId = null;
        document.ReportedStatementsUncompressedSize = null;
        document.ReportedStatementsStatus = XbrlCaptureStatus.NotChecked;
        document.ReportedStatementsCaptureAttempts = 0;
        document.ReportedStatementsParseAttempts = 0;
        document.ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion;
    }

    internal static ReportedFinancialStatement Build(
        Document document,
        FilingSummaryReport report,
        RFileStatement statement,
        int fiscalYear,
        Equibles.Sec.FinancialFacts.Data.Enums.SecFiscalPeriod fiscalPeriod
    )
    {
        var titleKind = ReportedStatementKindClassifier.ClassifyTitle(
            report.ShortName,
            report.LongName
        );
        return new ReportedFinancialStatement
        {
            EquityIssuerId = document.EquityIssuerId,
            DocumentId = document.Id,
            AccessionNumber = document.AccessionNumber,
            Kind = ReportedStatementKindClassifier.Classify(
                titleKind,
                report.ShortName,
                statement.Payload
            ),
            TitleKind = titleKind,
            KindVersion = ReportedStatementKindClassifier.CurrentVersion,
            IsLimitedScope = ReportedStatementKindClassifier.IsLimitedScope(report.ShortName),
            RoleUri = report.Role ?? report.HtmlFileName,
            RoleShortName = report.ShortName,
            ReportFileName = report.HtmlFileName,
            IsParenthetical = ReportedStatementKindClassifier.IsParenthetical(report.ShortName),
            FiscalYear = fiscalYear,
            FiscalPeriod = fiscalPeriod,
            PrimaryPeriodEnd = statement.PrimaryPeriodEnd,
            Form = document.DocumentType,
            FiledDate = document.ReportingDate,
            Position = report.Position,
            Currency = statement.Currency,
            Scale = statement.Scale,
            Payload = JsonConvert.SerializeObject(statement.Payload),
        };
    }

    // The filing's fiscal year/period is the same for all its statements. Resolve it once from a
    // duration statement (income / cash flow), whose primary period has a shape the resolver can
    // place against the company's fiscal-year end; an instant (balance sheet) on its own would
    // fall back to a calendar quarter and mislabel a non-calendar-fiscal filer.
    private static (
        int Year,
        Equibles.Sec.FinancialFacts.Data.Enums.SecFiscalPeriod Period
    ) ResolveFilingFiscalIdentity(
        Document document,
        List<(FilingSummaryReport Report, RFileStatement Statement)> parsed
    )
    {
        var anchor =
            parsed.Select(p => p.Statement).FirstOrDefault(s => !s.PrimaryIsInstant)
            ?? parsed.Select(p => p.Statement).OrderByDescending(s => s.PrimaryPeriodEnd).First();

        return XbrlFactExtractionService.ResolveFiscalIdentity(
            anchor.PrimaryPeriodStart,
            anchor.PrimaryPeriodEnd,
            document.Issuer?.FiscalYearEndMonth,
            document.Issuer?.FiscalYearEndDay
        );
    }
}
