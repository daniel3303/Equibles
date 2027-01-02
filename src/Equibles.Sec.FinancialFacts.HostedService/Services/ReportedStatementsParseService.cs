using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;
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
    /// still cleared). Throws when a shared filing's XBRL does not bear out the registrant its stored
    /// cover names, so the caller counts a failed attempt and the filing stays pending.
    /// </summary>
    public async Task<int> Parse(Document document, CancellationToken cancellationToken)
    {
        if (document.ReportedStatementsContent == null)
        {
            throw new InvalidOperationException(
                $"Captured reported-statements content is missing for document {document.Id}."
            );
        }

        var ownership = await _statementRepository
            .GetOwnership(document)
            .SingleAsync(cancellationToken);
        if (ownership.RequiresProof)
        {
            BeginOwnershipAttempt(document, ownership.Key);
            if (ownership.Key == null)
            {
                // Remember this evidence even if the second copy is later retired while the
                // cover is unread. A legacy parent payload cannot become eligible again.
                await _statementRepository
                    .GetStoredByDocument(document)
                    .ExecuteDeleteAsync(cancellationToken);
                return 0;
            }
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
        var hasLegalEntityReference = false;
        foreach (var report in reports)
        {
            if (!files.TryGetValue(report.HtmlFileName, out var html))
            {
                continue;
            }
            var statement = RFileStatementParser.Parse(html);
            hasLegalEntityReference |= statement.HasLegalEntityReference;
            if (!statement.IsEmpty)
            {
                parsed.Add((report, statement));
            }
        }

        // All statements share the period the filing reports, so it is read from the pages as filed: what ownership
        // withholds below says nothing of the year.
        var (fiscalYear, fiscalPeriod) =
            parsed.Count == 0 ? default : ResolveFilingFiscalIdentity(document, parsed);

        if (
            XbrlFactExtractionService.DomesticPeriodicForms.Contains(document.DocumentType)
            && (ownership.RequiresProof || hasLegalEntityReference)
        )
        {
            BeginOwnershipAttempt(document, ownership.Key);
            var projection = await ReadProjection(document, ownership, cancellationToken);
            parsed.RemoveAll(item => projection == null || !projection.Keep(item.Statement));
            if (ownership.Role == FilingRegistrantRole.Filer)
            {
                var standalone = parsed
                    .Where(item => !item.Statement.HasLegalEntityReference)
                    .ToList();
                // A report for another registrant can repeat the filer's rows before its own.
                // Keep those rows only once when the filer has already stated them on its face.
                parsed.RemoveAll(item =>
                    item.Statement.HasLegalEntityReference
                    && standalone.Any(other =>
                        ReportedStatementKindClassifier.IsParenthetical(item.Report.ShortName)
                            == ReportedStatementKindClassifier.IsParenthetical(
                                other.Report.ShortName
                            )
                        && ReportedStatementProjection.IsCoveredBy(item.Statement, other.Statement)
                    )
                );
            }
        }

        if (parsed.Count == 0)
        {
            await _statementRepository
                .GetStoredByDocument(document)
                .ExecuteDeleteAsync(cancellationToken);
            return 0;
        }

        var entities = parsed
            .Select(p => Build(document, p.Report, p.Statement, fiscalYear, fiscalPeriod))
            .ToList();
        await _statementRepository
            .GetStoredByDocument(document)
            .ExecuteDeleteAsync(cancellationToken);
        _statementRepository.AddRange(entities);
        return entities.Count;
    }

    private static void BeginOwnershipAttempt(Document document, string key)
    {
        key ??= ReportedStatementOwnership.AwaitingCover;
        if (document.ReportedStatementsOwnershipKey == key)
            return;
        document.ReportedStatementsOwnershipKey = key;
        document.ReportedStatementsParseAttempts = 0;
    }

    // Null when no row of the filing can be read as the issuer's: its cover is still awaited, or it is a co-registrant
    // the filing states no balance sheet for. A cover the XBRL does not bear out settles nothing, so that one throws.
    private async Task<ReportedStatementProjection> ReadProjection(
        Document document,
        ReportedStatementOwnership ownership,
        CancellationToken cancellationToken
    )
    {
        if (ownership.Key == null)
            return null;
        if (
            document.XbrlContent == null
            || document.XbrlUncompressedSize > XbrlFactExtractionService.MaxParseableEnvelopeBytes
        )
            throw UnprovenOwnership(document);

        var bytes = await GzipCompressor.ReadBounded(
            _fileManager,
            document.XbrlContent,
            XbrlFactExtractionService.MaxParseableEnvelopeBytes,
            cancellationToken
        );
        if (bytes == null)
            throw UnprovenOwnership(document);
        cancellationToken.ThrowIfCancellationRequested();
        var contents = Encoding.UTF8.GetString(bytes);
        var (facts, registrants) = document.XbrlType switch
        {
            XbrlType.StandaloneXbrl => ReadStandalone(contents),
            null or XbrlType.InlineIxbrl => ReadInline(contents),
            _ => (null, null),
        };
        if (facts == null || registrants.FilerCik == null)
            throw UnprovenOwnership(document);

        var claim = new RegistrantClaim(ownership.Role, ownership.Member, true);
        var issuer = document.Issuer;
        var current = RegistrantOwnership.Resolve(
            registrants,
            [issuer.Cik, .. issuer.SecondaryCiks],
            issuer.PeriodicReportFileNumber,
            true
        );
        if (current.Role != ownership.Role || current.Member != ownership.Member)
            throw UnprovenOwnership(document);
        if (ownership.Role == FilingRegistrantRole.CoRegistrant)
        {
            var own = RegistrantOwnership.OwnFigures(facts, ownership.Member, issuer.Cik);
            if (
                document.StatedReportingForDate is not { } periodEnd
                || !RegistrantOwnership.StatesBalanceSheet(own, periodEnd)
            )
                return null;
        }
        return new ReportedStatementProjection(claim, registrants.FilerCik, facts);
    }

    private static InvalidOperationException UnprovenOwnership(Document document) =>
        new(
            $"The captured XBRL of document {document.Id} does not bear out the registrant its stored cover names."
        );

    private static (List<ParsedXbrlFact>, FilingRegistrants) ReadStandalone(string contents)
    {
        var parser = new StandaloneXbrlParser();
        return (parser.Parse(contents), parser.ParseRegistrants(contents));
    }

    private static (List<ParsedXbrlFact>, FilingRegistrants) ReadInline(string contents)
    {
        var result = new InlineXbrlParser().ParseEnvelope(contents);
        return (result.Facts, result.Registrants);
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

    internal void RecordMissingInput(Document document)
    {
        // A combined filing's ownership repair uses what is held locally. A new basis gets its
        // own attempt budget, but a missing blob must not keep this basis in the workset.
        if (document.ReportedStatementsOwnershipKey != null)
            document.ReportedStatementsParseAttempts = Document.MaxReportedStatementsParseAttempts;
        else
            RequeueMissingBundle(document);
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
            OwnershipKey = document.ReportedStatementsOwnershipKey,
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
