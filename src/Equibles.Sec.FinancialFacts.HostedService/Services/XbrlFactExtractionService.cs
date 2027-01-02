using System.Linq.Expressions;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Extracts <em>dimensional</em> financial facts from a document's captured raw
/// XBRL envelope and persists them as <see cref="FinancialFact"/> rows keyed to
/// their <see cref="FinancialDimensionSet"/> — the segment / geography /
/// product cuts (e.g. <c>srt:ProductOrServiceAxis</c> → <c>aapl:IPhoneMember</c>)
/// the SEC Company Facts API drops (see #877).
///
/// <para>
/// The API stays authoritative for the consolidated (no-dimension) context of
/// <em>standard-taxonomy</em> concepts. Foreign annual and interim filings may
/// fill missing consolidated facts only from an unqualified matching-CIK
/// context; conflicts never update the existing API row. A 10-Q/10-K fills the
/// same way only while the API carries none of its accession (SEC sometimes
/// never processes a filing into Company Facts), and only for periods the
/// fiscal calendar resolves; the next API import that emits the accession
/// supersedes those rows (<see cref="FinancialFactSource.FilingXbrl"/>).
/// Its cover-page share count is asked for on its own: Company Facts can carry
/// a filing and omit that one figure, so the count fills, and is superseded,
/// by whether the API states the count for the accession.
/// <em>Filer-extension</em> concepts (<see cref="FactTaxonomy.Custom"/> — the
/// company's own KPI tags like subscriber counts or ARR) never appear in the
/// API at all, so they are persisted at every dimensionality, consolidated
/// context included; classification is by namespace ownership (a concept
/// namespace not hosted by a standards body is the filer's), never by prefix
/// spelling. Their stored tag keeps the QName shape (<c>adbe:Subscribers</c>)
/// so extension concepts from different companies never share a
/// <see cref="FinancialConcept"/> row.
/// </para>
///
/// <para>
/// Callers own selection and bookkeeping (<c>Document.XbrlFactsVersion</c> /
/// <c>XbrlFactsAttempts</c>); this service is a pure parse-and-persist step and
/// throws on persistence failures so the caller can count the attempt.
/// </para>
/// </summary>
[Service]
public class XbrlFactExtractionService
{
    /// <summary>
    /// Stamped onto <c>Document.XbrlFactsVersion</c> after a successful
    /// extraction. Bump it together with <see cref="TargetedReplayFloor"/> to
    /// reprocess the whole captured corpus after an extractor behavior change.
    /// </summary>
    // Version 2: TR2/TR3 zerodash + TR4/TR5 num-comma-decimal(-apos) format
    // coverage in InlineXbrlParser.
    // Version 3: filer-extension (company-specific) concepts persisted under
    // FactTaxonomy.Custom, consolidated contexts included.
    // Version 4: cover-page 12(b) security listings extracted from inline
    // envelopes; the re-drain classifies every stock's ListedSecurityType.
    // Version 5: preserve every cover-page symbol observation as dated issuer evidence.
    // Version 6: fill absent standard consolidated facts in foreign financial reports.
    // Version 7 replays derived fiscal identities for interim instants and existing rows.
    // Version 8: labels resolve through the historical fiscal calendar across year-end changes.
    // Version 9: fill consolidated facts of 10-Q/10-K filings Company Facts lacks. The replay is
    // targeted (XbrlFactsExtractionWorker.SelectDueDocuments), not the whole corpus.
    // Version 10: record each 10-Q/10-K cover's registrant file number and shell-company flag
    // (IssuerCoverStatement), through the same targeted replay.
    // Version 11: standalone instances are read through their stored <XBRL> wrapper (every one
    // parsed to zero facts before), and 16-week quarters and their cumulative spans take their
    // fiscal label from the period. The replay is every standalone document plus the targeted
    // 10-Q/10-K set.
    // Version 12: a cover's 12(b) row goes only to the registrant its context names, so a combined
    // filing's co-registrant copy stops claiming the filer's symbols. The replay is every document
    // whose accession another issuer also stores.
    // Version 13: xBRL-JSON ESEF reports keep the filer's own (Custom) consolidated facts, as inline reports do. The
    // replay is every xBRL-JSON document.
    // Version 14: an ESEF report's per-share figures follow its one money currency (PerShareCurrency). The
    // EsefPerShareCurrencyReplay migration sends the reports that stored one in another currency back below
    // the floor, once; no due-query arm finds them.
    // Version 15: a combined cover's row goes to the registrant its legal-entity member's own CIK names, else to
    // the registrant SEC's ticker directory lists it under, else (a periodic report's member-less row) to the
    // filer CIK; version 12 gave member rows to every co-registrant and an 8-K's rows to its first registrant.
    // The replay is every document whose accession another issuer also stores.
    // Version 16: record Form 8-K / 8-K/A cover-page registrant name changes (IssuerCoverNameChange), including
    // CSS -sec-ix-hidden display links paired with dei:EntityInformationFormerLegalOrRegisteredName. The replay
    // is recent inline Form 8-K / 8-K/A filings filed on or after CoverNameReplayFiledSince.
    // Version 17: stored facts take the reported precision (FinancialFact.Decimals), and a covered 10-Q/10-K's
    // stored consolidated totals take the filing's precision where the value is the same. The replay is every
    // captured periodic financial report, ESEF reports annual or not included (PrecisionReplayVersion).
    // Version 18: a right registered under a share's own symbol no longer names that share's line (AttachedRight).
    // The replay is every filing a stored 12(b) row naming a right was read from (RightTitleReplayVersion).
    // Version 19: a consolidated fact a report states at several precisions is stored at the most precise one
    // instead of being dropped (XbrlDuplicateFacts). The replay is every captured periodic financial report
    // again: which of them Company Facts leaves to this lane is not known without a probe per document.
    // Version 20: a cover's 12(b) title split across ix:continuation, trailing block text or untagged
    // continuation rows is read in full. The replay is every filing behind a stored 12(b) row whose title
    // stops at a split boundary (SplitTitleReplayVersion).
    // Version 21: a 10-Q/10-K cover's own share count is stored where Company Facts states none for the filing
    // (IsCoverShareCount). The replay is every one filed since TargetedReplayFiledSince that has no consolidated
    // cover count dated inside its filing window (CoverCountReplayVersion).
    // Version 22: a European report's per-share figure filed with a scale of thousands or millions loses it once proven
    // wrong and is withheld until then (PerShareScaleGate), and a decimal separator the declared format does not have
    // is read as one. A text that fits its format in no single way gives no fact, and a European report's row an
    // earlier read stored from it is withdrawn (UnreadableFigureGate). The replay is every European inline report: a
    // stored figure does not tell whether its text fitted its format. A JSON report has no such text, so of those only
    // the ones another report contradicts (PerShareScaleReplay).
    // Version 23: a European report's per-share figure filed in pence or cents under a unit of pounds or euros is stored
    // at a hundredth once two proofs agree. The replay is the European reports storing a hundred times what another one
    // of the issuer states (PerShareScaleReplay).
    // Version 24: Polish EPS rows can prove cents. Only inline reports still holding an
    // exact hundredfold discrepancy on the affected lines and units need another read.
    // Version 25: judge all periods of a disputed JSON per-share line from the retained report.
    // Version 26: two prefixes of a European report that differ only by letter case are read as two. The replay is
    // every European inline report an earlier version gave up on (EsefRefusalReplayVersion).
    // Version 27: a European report's per-share figure leaves its filed currency on what the page prints or, for
    // earnings, on the report's own money (PerShareCurrency), and the row an earlier read stored in the currency it
    // does not take is removed whatever its source. The replay is the European reports whose stored rows leave that
    // currency in doubt (PerShareCurrencyReplay).
    // Version 28: a filing several companies make together gives each its own figures (RegistrantOwnership): the
    // filer keeps the untagged facts, a co-registrant only the ones under its own legal-entity member, and what an
    // earlier read or Company Facts stored of another company's goes. The replay is every periodic report another
    // issuer also stores (RegistrantReplayVersion).
    // Version 29: a cover title split over continuation fragments, or tagged at its first word only, is read to
    // its end, and a broken continuation chain withdraws its truncated title instead of keeping the first fragment.
    // The replay is every filing a stored 12(b) row titled just "Common" was read from (BareCommonTitle).
    public const int CurrentVersion = 29;

    /// <summary>The version from which a read settles a per-share figure's currency on what the page prints.</summary>
    public const int PerShareCurrencyVersion = 27;

    /// <summary>The first read covering other periods of a disputed JSON line.</summary>
    internal const int JsonPerShareReplayVersion = 25;

    /// <summary>
    /// The version of the rules a European inline report is refused by (<see cref="EsefRefusal"/>). A refused report is
    /// read again only when this rises, so raise it with <see cref="CurrentVersion"/> when a rule or the parser behind
    /// it starts to read a shape it refused.
    /// </summary>
    internal const int EsefRefusalReplayVersion = 26;

    /// <summary>Reports below this version still need the original replay, including JSON.</summary>
    internal const int FirstMinorUnitReplayVersion = 23;

    /// <summary>The version the reports holding the larger of two such figures were last re-read at.</summary>
    public const int MinorUnitReplayVersion = 24;

    /// <summary>
    /// The version every European inline report, and the JSON ones <see cref="PerShareScaleReplay"/> picks, were last
    /// re-read at.
    /// </summary>
    public const int PerShareScaleReplayVersion = 22;

    /// <summary>The version the 10-Q/10-K filings without a stored cover-page share count were last re-read at.</summary>
    public const int CoverCountReplayVersion = XbrlFilingRead.CoverCountVersion;

    /// <summary>The version the filings behind stored 12(b) rows with a split-truncated title were last re-read at.</summary>
    public const int SplitTitleReplayVersion = 20;

    /// <summary>The version the filings behind stored 12(b) rows naming a right were last re-read at.</summary>
    public const int RightTitleReplayVersion = 18;

    /// <summary>
    /// The version every captured periodic financial report was last re-read at, for its facts' reported
    /// precision and for the facts it states at several precisions.
    /// </summary>
    public const int PrecisionReplayVersion = 19;

    /// <summary>
    /// The newest version whose replay gives a document new attempts. A cover title is read with the attempts a filing
    /// has left, so a version that only reads titles leaves this one alone.
    /// </summary>
    internal const int NewAttemptsVersion = RegistrantReplayVersion;

    /// <summary>
    /// Whether some replay may still owe the document attempts beyond those it has spent. Its stored rows decide which
    /// (<see cref="AttemptEntitlementReader"/>); for any other document there is nothing to look up.
    /// </summary>
    internal static bool MayBeOwedAttempts(Document document) =>
        document.XbrlFactsAttempts > 0
        && document.XbrlFactsVersion < NewAttemptsVersion
        && document.XbrlFactsAttemptVersion < NewAttemptsVersion;

    /// <summary>
    /// Starts one reading and returns true, or returns false and leaves the document as it is when it must not be read
    /// now: it has no attempts left, or nobody knows whether a replay owes it new ones. A changed company calendar makes
    /// the document unread and gives it new attempts whatever the answer, as the calendar alone settles that; a missing
    /// one is no change. Being due for a reading gives none. After a true answer, <see cref="ExtractionAttempt.TryClaim"/>
    /// takes the attempt in the store before the file is opened.
    /// </summary>
    /// <param name="entitlement">What <see cref="AttemptEntitlementReader"/> answered for the document as it is now.</param>
    public static bool BeginAttempt(
        Document document,
        string calendarFingerprint,
        AttemptEntitlement entitlement
    )
    {
        var calendarChanged =
            calendarFingerprint != null
            && document.XbrlCalendarEvidenceFingerprint != calendarFingerprint;
        // An answer given before the last attempt was stamped must not give the same attempts twice.
        var mayBeOwed = MayBeOwedAttempts(document);
        if (calendarChanged)
        {
            document.XbrlFactsAttempts = 0;
            document.XbrlFactsVersion = 0;
            document.XbrlCalendarEvidenceFingerprint = calendarFingerprint;
        }
        else if (mayBeOwed && entitlement == AttemptEntitlement.Unknown)
            return false;
        else if (mayBeOwed && entitlement == AttemptEntitlement.Due)
            document.XbrlFactsAttempts = 0;
        else if (document.XbrlFactsAttempts >= Document.MaxXbrlFactsAttempts)
            return false;
        // Another process may already run a newer version.
        document.XbrlFactsAttemptVersion = Math.Max(
            document.XbrlFactsAttemptVersion,
            CurrentVersion
        );
        return true;
    }

    /// <summary>
    /// Counts one failed reading. A report its own parser refuses gives the same answer every time, so it stops at the
    /// limit at once and waits for <see cref="EsefRefusalReplayVersion"/>; any other failure keeps its remaining tries.
    /// Returns whether the report was refused.
    /// </summary>
    public static bool FailAttempt(Document document, Exception exception)
    {
        var refused = EsefRefusal.IsRefusal(exception);
        document.XbrlFactsAttempts = refused
            ? Document.MaxXbrlFactsAttempts
            : document.XbrlFactsAttempts + 1;
        return refused;
    }

    /// <summary>The version recent Form 8-K / 8-K/A inline envelopes were last re-read at for cover renames.</summary>
    public const int CoverNameReplayVersion = 16;

    /// <summary>Filing date from which captured inline Form 8-K / 8-K/A filings join the cover-rename replay.</summary>
    internal static readonly DateOnly CoverNameReplayFiledSince = new(2026, 9, 1);

    /// <summary>The version co-registrant copies of a combined filing were last re-read at.</summary>
    public const int CoRegistrantReplayVersion = 15;

    /// <summary>The version the periodic reports several issuers store were last re-read at for whose figures they are.</summary>
    public const int RegistrantReplayVersion = 28;

    /// <summary>The version every xBRL-JSON document was last re-read at.</summary>
    public const int JsonReplayVersion = 13;

    /// <summary>
    /// The version the standalone and 10-Q/10-K targeted sets were last re-read at. A later
    /// targeted bump leaves them alone unless its change reaches them: raise this with it then.
    /// </summary>
    public const int PeriodicReplayVersion = 11;

    /// <summary>
    /// Documents stamped below this version always rerun. Those stamped between it and
    /// <see cref="CurrentVersion"/> rerun only when they are recent or lagging 10-Q/10-K filings,
    /// or standalone instances.
    /// The next full-corpus bump sets this equal to <see cref="CurrentVersion"/>, which retires the
    /// targeted replay. It gives no new attempts: a document reruns with those it has left.
    /// </summary>
    public const int TargetedReplayFloor = 8;

    /// <summary>
    /// The version a filing returns to when a re-read withdraws a cover row it may still state: below
    /// <see cref="TargetedReplayFloor"/>, so the worker always reruns it, and not below
    /// <c>EquityIssuerTickerEvidence.SourceXbrlFactsVersion</c>, so the congressional replay never waits on it.
    /// </summary>
    internal const int CoverRestatementVersion = TargetedReplayFloor - 1;

    /// <summary>Filing date from which every captured 10-Q/10-K joins the targeted replay.</summary>
    internal static readonly DateOnly TargetedReplayFiledSince = new(2026, 1, 1);

    /// <summary>
    /// Domestic periodic forms whose consolidated facts may fill a Company Facts gap. EF queries
    /// spell the same set out (XbrlFactsExtractionWorker.SelectDueDocuments,
    /// FinancialFactsImportService.DeleteSupersededFilingFills); keep them in step.
    /// </summary>
    internal static readonly DocumentType[] DomesticPeriodicForms =
    [
        DocumentType.TenQ,
        DocumentType.TenQa,
        DocumentType.TenK,
        DocumentType.TenKa,
    ];

    /// <summary>
    /// Reports whose unqualified context carries the filer's own financial statements, so a combined cover's
    /// filer CIK there is the registrant the report presents rather than whichever registrant was listed first.
    /// </summary>
    internal static readonly DocumentType[] FinancialStatementForms =
    [
        .. DomesticPeriodicForms,
        DocumentType.TwentyF,
        DocumentType.TwentyFa,
        DocumentType.FortyF,
        DocumentType.FortyFa,
    ];

    /// <summary>
    /// Envelopes above this uncompressed size are skipped instead of parsed.
    /// The parsers materialise the whole document in memory (the DOM costs a
    /// large multiple of the source size), so a nine-figure envelope — rare
    /// foreign-issuer filings attach 100+ MB of inline-XBRL exhibits, while
    /// the p99.9 of successfully parsed envelopes is ~21 MB — can OOM the
    /// whole worker process under memory pressure. A skipped document
    /// completes its sweep normally (the caller stamps <see cref="CurrentVersion"/>),
    /// so it is only revisited on a version bump, where the guard re-skips it
    /// before any content is loaded.
    /// </summary>
    internal const long MaxParseableEnvelopeBytes = XbrlFilingRead.MaxParseableEnvelopeBytes;

    // Column limits the parsed values must fit (FinancialFact.Unit,
    // FinancialDimensionSetMember.Axis/Member). Facts that exceed them are skipped
    // rather than truncated — a truncated QName would corrupt the key.
    private const int UnitMaxLength = 32;
    private const int QNameMaxLength = 256;

    // Column limits for cover-page listing text (ListedSecurity.Title /
    // ExchangeName). Unlike QNames these are display strings, so an
    // over-length value is truncated rather than dropped — the leading text
    // carries the security kind the classifier reads.
    private const int ListingTitleMaxLength = 500;
    private const int ListingExchangeMaxLength = 100;
    private const int ListingSymbolMaxLength = 32;

    // IssuerCoverStatement.FileNumber.
    private const int FileNumberMaxLength = 32;

    private readonly EquiblesFinancialDbContext _trackingContext;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InlineXbrlParser _inlineParser;
    private readonly StandaloneXbrlParser _standaloneParser;
    private readonly IFileManager _fileManager;
    private readonly FiscalCalendarEvidenceReader _calendarReader;
    private readonly int _insertBatchSize;
    private readonly ILogger<XbrlFactExtractionService> _logger;
    private readonly BalanceSheetRefusalGate _refusalGate;
    private readonly CoRegistrantFacts _coRegistrants;
    private readonly PerShareScaleGate _perShareScaleGate;
    private readonly UnreadableFigureGate _unreadableFigureGate;
    private readonly CoverWriteGuard _coverWriteGuard;

    public XbrlFactExtractionService(
        IServiceScopeFactory scopeFactory,
        InlineXbrlParser inlineParser,
        StandaloneXbrlParser standaloneParser,
        IFileManager fileManager,
        ILogger<XbrlFactExtractionService> logger,
        FiscalCalendarEvidenceReader calendarReader = null,
        IOptions<FinancialFactsPersistenceOptions> persistenceOptions = null,
        BalanceSheetRefusalGate refusalGate = null,
        PerShareScaleGate perShareScaleGate = null,
        UnreadableFigureGate unreadableFigureGate = null,
        EquiblesFinancialDbContext trackingContext = null
    )
    {
        _trackingContext = trackingContext;
        _scopeFactory = scopeFactory;
        _coverWriteGuard = new CoverWriteGuard(scopeFactory, logger);
        _unreadableFigureGate =
            unreadableFigureGate
            ?? new UnreadableFigureGate(scopeFactory, NullLogger<UnreadableFigureGate>.Instance);
        _perShareScaleGate =
            perShareScaleGate
            ?? new PerShareScaleGate(scopeFactory, NullLogger<PerShareScaleGate>.Instance);
        _refusalGate =
            refusalGate
            ?? new BalanceSheetRefusalGate(
                scopeFactory,
                NullLogger<BalanceSheetRefusalGate>.Instance
            );
        _coRegistrants = new CoRegistrantFacts(scopeFactory);
        _inlineParser = inlineParser;
        _standaloneParser = standaloneParser;
        _fileManager = fileManager;
        _calendarReader = calendarReader;
        _insertBatchSize = (
            persistenceOptions?.Value ?? new FinancialFactsPersistenceOptions()
        ).EffectiveInsertBatchSize;
        _logger = logger;
    }

    /// <summary>
    /// Parses the document's captured envelope and upserts its dimensional
    /// facts. Returns the number of facts persisted. Expects
    /// <c>document.XbrlContent</c> (and its content bytes) to be loadable and
    /// <c>document.Issuer</c> to be set.
    /// </summary>
    public Task<int> Extract(Document document, CancellationToken cancellationToken) =>
        Extract(document, archived: null, cancellationToken);

    /// <summary>
    /// <see cref="Extract(Document, CancellationToken)"/> for a report only the filing archive holds, which any other
    /// document is refused as. It stores facts alone: a cover's symbols, file number and class evidence serve live
    /// lanes. A fact is stored only when its own context names the filer the archive took the report from and historical
    /// evidence places its period (<see cref="FiscalCalendarEvidenceReader.ReadForArchived"/>). Of the stored facts it
    /// changes only those an earlier read of the same document wrote.
    /// </summary>
    internal async Task<int> ExtractArchived(Document document, CancellationToken cancellationToken)
    {
        var read = new ArchivedRead(await ArchivedFilerCik(document, cancellationToken));
        int persisted;
        try
        {
            persisted = await Extract(document, read, cancellationToken);
        }
        catch (FiscalCalendarEvidencePendingException)
        {
            await RemoveContradicted(document, read.Contradicted, cancellationToken);
            throw;
        }
        await RemoveContradicted(document, read.Contradicted, cancellationToken);
        return persisted;
    }

    // Asked of the store, so a live document can never take the archived path.
    private async Task<string> ArchivedFilerCik(
        Document document,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var filerCik = await scope
            .ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
            .Set<SecArchiveDocument>()
            .Where(archived =>
                archived.DocumentId == document.Id
                && archived.AccessionNumber == document.AccessionNumber
                && archived.Document.EquityIssuerId == document.EquityIssuerId
            )
            .Select(archived => archived.FilerCik)
            .SingleOrDefaultAsync(cancellationToken);
        if (filerCik == null || !FilesForIssuer(filerCik, document.Issuer))
            throw new InvalidOperationException(
                "The document is not an archived report of its issuer."
            );
        return filerCik;
    }

    // Only what the evidence speaks against: a period merely without evidence, as when a file cannot be read, keeps
    // what an earlier read proved.
    private async Task RemoveContradicted(
        Document document,
        IReadOnlySet<FactKey> contradicted,
        CancellationToken cancellationToken
    )
    {
        if (contradicted.Count == 0)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var facts = dbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.DocumentId == document.Id
                && f.EquityIssuerId == document.EquityIssuerId
                && f.AccessionNumber == document.AccessionNumber
                && f.Source == FinancialFactSource.FilingXbrl
                && dbContext.Set<SecArchiveDocument>().Any(a => a.DocumentId == f.DocumentId)
            );
        var stale = (await facts.AsNoTracking().ToListAsync(cancellationToken))
            .Where(f => contradicted.Contains(FactKey.Of(f)))
            .Select(f => f.Id)
            .ToList();
        foreach (var ids in stale.Chunk(_insertBatchSize))
            await facts.Where(f => ids.Contains(f.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>One read of an archived report: whose facts it may store, and the keys the evidence rules out.</summary>
    private sealed class ArchivedRead(string filerCik)
    {
        public string FilerCik { get; } = filerCik;

        public HashSet<FactKey> Contradicted { get; } = [];

        // A combined filing states every registrant's figures under the filer's CIK and tells them apart by the legal
        // entity alone, so a figure of one entity is no registrant's here. Even an explicit member can share its
        // context with unsupported qualifiers, leaving the figure's scope unproved.
        public bool Owns(ParsedXbrlFact fact) =>
            !fact.HasUnparsedContext
            && !fact.Dimensions.Any(d => IsLegalEntityAxis(d.Axis))
            && (fact.Dimensions.Count == 0 ? fact.ConsolidatedCik : fact.FilerCik) is { } stated
            && stated.TrimStart('0') == FilerCik.TrimStart('0');

        private static bool IsLegalEntityAxis(string axis) =>
            axis != null && axis[(axis.IndexOf(':') + 1)..] == "LegalEntityAxis";
    }

    private async Task<int> Extract(
        Document document,
        ArchivedRead archived,
        CancellationToken cancellationToken
    )
    {
        // The document as loaded shows only that there is nothing to read here. What that takes back is decided by
        // the stored one, which may have another capture by now.
        if (document.XbrlStatus != XbrlCaptureStatus.Captured)
        {
            // A failed try, which leaves what is stored: the file may be back at the next one.
            if (archived != null)
                throw new InvalidOperationException("The archived report has no captured XBRL.");
            await WithdrawCoverEvidence(document, null, cancellationToken);
            return 0;
        }
        if (document.XbrlContent == null)
        {
            if (archived != null)
                throw new InvalidOperationException("The archived report has no captured XBRL.");
            await WithdrawCoverEvidence(document, null, cancellationToken);
            await ClearSkippedTitleProof(document, null, cancellationToken);
            return 0;
        }
        // The natural key requires an accession; documents without one are
        // legacy/paper rows the capture path never marks Captured anyway.
        if (string.IsNullOrEmpty(document.AccessionNumber))
        {
            if (archived == null)
                await ClearSkippedTitleProof(document, null, cancellationToken);
            return 0;
        }
        var (envelope, refusedCapture) = await ReadEnvelope(document, cancellationToken);
        if (envelope == null)
        {
            if (archived == null)
            {
                await WithdrawCoverEvidence(document, refusedCapture, cancellationToken);
                await ClearSkippedTitleProof(document, refusedCapture, cancellationToken);
            }
            return 0;
        }

        // Standalone (pre-inline) instances predate the 2019 cover-page
        // taxonomy, so only inline envelopes can carry 12(b) listings.
        List<ParsedXbrlFact> parsed;
        InlinePresentationReading presentation = null;
        FilingRegistrants presentationRegistrants = null;
        var isPeriodic = DomesticPeriodicForms.Contains(document.DocumentType);
        RegistrantClaim registrant = null;
        List<UnreadableXbrlFigure> unreadable = [];
        if (document.XbrlType == XbrlType.StandaloneXbrl)
        {
            if (archived == null)
                await WithdrawCoverEvidence(document, null, cancellationToken);
            parsed = _standaloneParser.Parse(envelope);
            if (archived == null && isPeriodic)
            {
                var filingRegistrants = _standaloneParser.ParseRegistrants(envelope);
                registrant = await _coRegistrants.Resolve(
                    document,
                    filingRegistrants,
                    cancellationToken
                );
                await PersistRegistrantCover(
                    document,
                    [],
                    cancellationToken,
                    registrant,
                    filingRegistrants
                );
            }
        }
        else if (document.XbrlType == XbrlType.JsonXbrl)
        {
            if (document.DocumentType?.IsEsef() != true)
                throw new InvalidOperationException("xBRL-JSON recovery requires an ESEF report.");
            // The filer's own concepts are kept, as the inline route keeps them: a report that tags its capex line
            // itself otherwise lost that line in every year it arrived as JSON.
            parsed = new JsonXbrlParser()
                .Parse(envelope, includeExtensions: true, chooseAmongRoundings: true)
                .Where(fact =>
                    fact.Taxonomy == "ifrs-full" || IsFilerExtensionNamespace(fact.Namespace)
                )
                .ToList();
        }
        else if (document.XbrlType is null or XbrlType.InlineIxbrl)
        {
            if (document.DocumentType?.IsEsef() == true)
            {
                var result = EsefInlineXbrlParser.ParseEnvelope(envelope);
                (parsed, unreadable) = (result.Facts, result.UnreadableFigures);
                presentation = result.Presentation;
            }
            else
            {
                var result = _inlineParser.ParseEnvelope(envelope);
                (parsed, unreadable) = (result.Facts, result.UnreadableFigures);
                presentation = result.Presentation;
                presentationRegistrants = result.Registrants;
                // Before the numeric early-return: a filing whose numeric facts
                // are all API-covered still states the 12(b) table.
                if (archived == null)
                    registrant = await PersistCover(
                        document,
                        result,
                        isPeriodic,
                        cancellationToken
                    );
            }
        }
        else
        {
            throw new InvalidOperationException("Unsupported captured XBRL representation.");
        }

        var esef = document.DocumentType?.IsEsef() == true;
        if (archived == null && (esef || document.XbrlType == XbrlType.StandaloneXbrl))
            await ClearSkippedTitleProof(document, null, cancellationToken);
        if (esef)
        {
            var cutoff =
                EsefReportYear.FigureCutoff(
                    document.DocumentType,
                    document.ReportingForDate,
                    document.ReportingDate
                ) ?? throw new InvalidDataException("European report has no usable date bound.");
            parsed = EsefReportYear.EndingBy(parsed, cutoff);
            unreadable.RemoveAll(figure => figure.Fact.PeriodEnd > cutoff);
        }

        LogUnreadableFigures(document, unreadable);
        if (archived != null)
            parsed = parsed.Where(fact => archived.Owns(fact)).ToList();
        else if (registrant?.Role == FilingRegistrantRole.Unresolved)
        {
            // Another issuer stores this filing and its cover does not say whose the untagged facts are, so what is
            // stored stays as it is and nothing new is claimed for either.
            _logger.LogWarning(
                "Filing {Accession} is shared and its cover does not name issuer {IssuerId}'s part; its facts are left alone.",
                document.AccessionNumber,
                document.EquityIssuerId
            );
            return 0;
        }
        var isCoRegistrant = registrant?.Role == FilingRegistrantRole.CoRegistrant;
        if (isCoRegistrant)
            parsed = OwnFiguresOf(document, parsed, registrant);
        if (registrant != null && presentation != null)
            presentation =
                isCoRegistrant && parsed.Count == 0
                    ? InlinePresentationReading.Empty
                    : presentation.ForRegistrant(
                        registrant,
                        presentationRegistrants,
                        document.Issuer.Cik
                    );

        // Ask whether Company Facts covers the accession only when the filing has a consolidated
        // standard fact it could fill; most documents have none to offer.
        List<PersistableXbrlFact> periodicTotals =
            isPeriodic && !isCoRegistrant
                ? SelectPersistable(parsed, document, periodicFill: true)
                    .Where(c => c.Taxonomy != FactTaxonomy.Custom && c.DimensionsKey == "")
                    .ToList()
                : [];
        // Company Facts holds no figure of a co-registrant's own, so the filing is the only source of them.
        var periodicFill =
            isCoRegistrant
            || (
                periodicTotals.Count > 0
                && !await HasCompanyFactsCoverage(document, cancellationToken)
            );
        // A covered filing stores none of its consolidated totals, but the rows Company Facts wrote
        // under its accession carry no precision of their own: they take the filing's.
        if (!periodicFill && archived == null)
            await TakeCoveredTotalsPrecision(
                document,
                CollapseToNaturalKey(periodicTotals, unanimousOnly: true),
                cancellationToken
            );
        var coverCounts = periodicTotals.Where(c => IsCoverShareCount(c.Taxonomy, c.Tag)).ToList();
        if (
            periodicFill
            || coverCounts.Count > 0
                && await CompanyFactsStatesCoverCount(document, cancellationToken)
        )
            coverCounts = [];
        var persistable = CollapseToNaturalKey([
            .. SelectPersistable(parsed, document, periodicFill, isCoRegistrant),
            .. coverCounts,
        ]);
        async Task<bool> WritePresentation(
            IReadOnlyCollection<FinancialFact> filed,
            IReadOnlyDictionary<(FactTaxonomy, string), Guid> concepts,
            bool captureAlreadyLocked = false
        )
        {
            if (archived != null || presentation == null || document.XbrlContentId == null)
                return true;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var time = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
            return await new FilingPresentationWriter(db, time).Write(
                document,
                presentation,
                filed,
                concepts,
                cancellationToken,
                captureAlreadyLocked: captureAlreadyLocked
            );
        }

        if (persistable.Count == 0 && (!esef || unreadable.Count == 0))
        {
            if (!await WritePresentation([], null))
                return 0;
            if (isCoRegistrant)
                await using (await _refusalGate.Hold(document.EquityIssuerId, cancellationToken))
                    await _coRegistrants.RemoveOthers(document, [], cancellationToken);
            return 0;
        }

        var stock = document.Issuer;
        var incomingAnnualPeriods = parsed
            .Where(f =>
                !f.IsInstant
                && f.Dimensions.Count == 0
                && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber is >= 350 and <= 380
            )
            .Select(f => (Start: f.PeriodStart, End: f.PeriodEnd))
            .Distinct()
            .ToArray();
        var calendar =
            archived != null
                ? await ArchivedCalendar(
                    document,
                    archived.FilerCik,
                    incomingAnnualPeriods,
                    cancellationToken
                )
            : _calendarReader == null
                ? new HistoricalFiscalCalendar(
                    [],
                    [],
                    stock.FiscalYearEndMonth,
                    stock.FiscalYearEndDay,
                    yearEndFromReports: stock.FiscalYearEndFromReports
                )
            : await _calendarReader.Read(stock.Id, incomingAnnualPeriods, cancellationToken);
        // A calendar read can open other filings. Finish it before taking the issuer and
        // document locks, then keep both through withdrawals, dimensions and consolidated fills.
        await using var reportLock = esef
            ? await _refusalGate.HoldEsef(document, _trackingContext, cancellationToken)
            : null;
        List<ParsedXbrlFact> supersededPerShare = [];
        if (esef)
        {
            // The other files of the report decide with this one, so what they stored is read only once none of them
            // can still be writing.
            (parsed, supersededPerShare) = await CorrectPerShareCurrency(
                document,
                parsed,
                cancellationToken
            );
            persistable = CollapseToNaturalKey(SelectPersistable(parsed, document));
            await QueueJsonCopies(document, supersededPerShare, cancellationToken);
            await WithdrawUnreadable(document, unreadable, parsed, cancellationToken);
        }
        if (persistable.Count == 0)
        {
            await WritePresentation([], null, captureAlreadyLocked: reportLock != null);
            return 0;
        }
        var conceptIds = await ResolveConcepts(persistable, cancellationToken);
        var facts = new List<FinancialFact>();
        var consolidatedFills = new List<FinancialFact>();
        var filedByFill = new Dictionary<FinancialFact, ParsedXbrlFact>();
        var dimensionsByKey = new Dictionary<string, List<ParsedXbrlDimension>>(
            StringComparer.Ordinal
        );
        var deferredCalendarFacts = 0;
        foreach (var candidate in persistable)
        {
            var (placedStart, placedEnd) = FiscalPlace(candidate, document, calendar);
            if (calendar.RefusesCalendar(placedStart, placedEnd))
            {
                deferredCalendarFacts++;
                if (archived != null && calendar.IsContradicted(placedStart, placedEnd))
                    RuleOut(archived, document, candidate, conceptIds);
                continue;
            }
            if (!conceptIds.TryGetValue((candidate.Taxonomy, candidate.Tag), out var conceptId))
                continue;
            var consolidatedFill =
                candidate.Taxonomy != FactTaxonomy.Custom && candidate.DimensionsKey == "";
            var requiresCalendar =
                archived != null
                || consolidatedFill
                    && (isPeriodic || IsCoverShareCount(candidate.Taxonomy, candidate.Tag));
            // Domestic fills and cover counts need fiscal placement. An archived report needs historical evidence
            // even for a year-long span, which can end in any month.
            if (requiresCalendar && calendar.Resolve(placedStart, placedEnd) == null)
            {
                if (archived != null)
                    RuleOut(archived, document, candidate, conceptIds);
                continue;
            }
            var fact = BuildFact(
                document,
                stock,
                candidate,
                conceptId,
                ResolveFiscalIdentity(
                    placedStart,
                    placedEnd,
                    stock.FiscalYearEndMonth,
                    stock.FiscalYearEndDay,
                    calendar
                )
            );
            if (consolidatedFill)
            {
                consolidatedFills.Add(fact);
                filedByFill.Add(fact, candidate.Fact);
            }
            else
                facts.Add(fact);
            dimensionsByKey.TryAdd(candidate.DimensionsKey, candidate.Fact.Dimensions);
        }

        // Sets land before the facts that name them: a fact is never stored without its pairs.
        await PersistDimensionSets(dimensionsByKey, cancellationToken);
        // A fill is judged with the issuer's whole balance sheet before it is stored, and the issuer held until the
        // fills are written, so neither this lane nor the Company Facts import judges the other's half-written facts.
        await using var hold =
            !esef && archived == null && (consolidatedFills.Count > 0 || isCoRegistrant)
                ? await _refusalGate.Hold(stock.Id, cancellationToken)
                : null;
        // The other companies' rows go first: one can hold the very key of a figure of its own.
        if (isCoRegistrant)
            await _coRegistrants.RemoveOthers(
                document,
                facts.Concat(consolidatedFills).ToList(),
                cancellationToken
            );
        if (!await WritePresentation(facts, conceptIds, captureAlreadyLocked: reportLock != null))
            return 0;
        await BatchPersister.Persist(
            facts,
            _insertBatchSize,
            items => FlushFacts(items, false, esef, cancellationToken, archived: archived != null)
        );
        var hadFills = consolidatedFills.Count > 0;
        var storedPerShare = hadFills
            ? await _perShareScaleGate.StoredFigures(document, cancellationToken)
            : null;
        if (hadFills)
        {
            consolidatedFills = await _perShareScaleGate.JudgeFills(
                document,
                parsed,
                consolidatedFills.Select(fact => (fact, filedByFill[fact])).ToList(),
                storedPerShare,
                cancellationToken
            );
            var refused =
                archived == null
                    ? (
                        await _refusalGate.JudgeFills(
                            stock.Id,
                            consolidatedFills,
                            cancellationToken
                        )
                    ).Refused
                    : await _refusalGate.RefusedOfArchived(
                        stock.Id,
                        consolidatedFills,
                        cancellationToken
                    );
            archived?.Contradicted.UnionWith(
                consolidatedFills.Select(FactKey.Of).Where(refused.Contains)
            );
            consolidatedFills = consolidatedFills
                .Where(fact => !refused.Contains(FactKey.Of(fact)))
                .ToList();
        }
        // Where the annual reports place the company's years, the Company Facts import holds some comparatives
        // at their filing's label, judged against every other filing. This one filing cannot judge them again.
        var keepsCompanyFactsLabels = stock.FiscalYearEndFromReports || calendar.HasEras;
        foreach (
            var group in consolidatedFills.GroupBy(fact =>
                calendar.Resolve(fact.PeriodStart, fact.PeriodEnd) != null
            )
        )
        {
            await BatchPersister.Persist(
                group.ToList(),
                _insertBatchSize,
                items =>
                    FlushFacts(
                        items,
                        true,
                        esef,
                        cancellationToken,
                        refreshFiscalIdentity: group.Key,
                        keepsCompanyFactsLabels: keepsCompanyFactsLabels,
                        archived: archived != null
                    )
            );
        }

        if (hadFills)
            await _perShareScaleGate.LiftProven(document, storedPerShare, cancellationToken);

        // The unit is part of the natural key, so the corrected rows land beside the ones an earlier read
        // stored in the other currency; those go only once their replacement is stored.
        await RemoveSupersededPerShare(
            document,
            supersededPerShare,
            // A withheld figure replaces its old row too: that row holds the same scaled value.
            facts.Concat(filedByFill.Keys),
            conceptIds,
            cancellationToken
        );

        // Company Facts may have imported the accession while these fills were written; its
        // cleanup ran before they existed, so withdraw them here instead.
        var withdrawnFills = 0;
        var coverConceptIds = conceptIds
            .Where(concept => IsCoverShareCount(concept.Key.Item1, concept.Key.Item2))
            .Select(concept => concept.Value)
            .ToHashSet();
        var filledCovers = consolidatedFills.Count(f =>
            coverConceptIds.Contains(f.FinancialConceptId)
        );
        if (
            periodicFill
            && !isCoRegistrant
            && consolidatedFills.Count > filledCovers
            && await HasCompanyFactsCoverage(document, cancellationToken)
        )
        {
            await WithdrawPeriodicFills(
                document,
                coverCounts: false,
                archived != null,
                cancellationToken
            );
            withdrawnFills = consolidatedFills.Count - filledCovers;
        }
        // Company Facts can only state the filer's count under a co-registrant's accession, so that count never takes the
        // place of the one it stated of its own.
        if (
            !isCoRegistrant
            && filledCovers > 0
            && await CompanyFactsStatesCoverCount(document, cancellationToken)
        )
        {
            await WithdrawPeriodicFills(
                document,
                coverCounts: true,
                archived != null,
                cancellationToken
            );
            withdrawnFills += filledCovers;
        }

        var persistedCount = facts.Count + consolidatedFills.Count - withdrawnFills;
        if (deferredCalendarFacts > 0)
            throw new FiscalCalendarEvidencePendingException(persistedCount, deferredCalendarFacts);
        return persistedCount;
    }

    // A co-registrant whose member does not state both balance-sheet totals at the report date gets nothing from the
    // filing: its statements are not there, or the cover was misread, and the two look the same.
    private List<ParsedXbrlFact> OwnFiguresOf(
        Document document,
        List<ParsedXbrlFact> parsed,
        RegistrantClaim registrant
    )
    {
        var periodEnd = document.StatedReportingForDate;
        var own = RegistrantOwnership.OwnFigures(parsed, registrant.Member, document.Issuer.Cik);
        if (periodEnd is { } date && RegistrantOwnership.StatesBalanceSheet(own, date))
            return own;
        _logger.LogWarning(
            "Issuer {IssuerId} shares filing {Accession} and its member {Member} states no balance sheet at {ReportDate}; "
                + "nothing of the filing is stored for it.",
            document.EquityIssuerId,
            document.AccessionNumber,
            registrant.Member ?? "(none)",
            periodEnd
        );
        return [];
    }

    private static void RuleOut(
        ArchivedRead archived,
        Document document,
        PersistableXbrlFact candidate,
        Dictionary<(FactTaxonomy, string), Guid> conceptIds
    )
    {
        if (conceptIds.TryGetValue((candidate.Taxonomy, candidate.Tag), out var conceptId))
            archived.Contradicted.Add(
                new FactKey(
                    document.EquityIssuerId,
                    conceptId,
                    candidate.Fact.Unit,
                    candidate.Fact.PeriodStart,
                    candidate.Fact.PeriodEnd,
                    document.AccessionNumber,
                    candidate.DimensionsKey
                )
            );
    }

    private async Task<RegistrantClaim> PersistCover(
        Document document,
        InlineXbrlParseResult result,
        bool isPeriodic,
        CancellationToken cancellationToken
    )
    {
        await PersistCoverListings(
            document,
            result.CoverListings,
            result.CoverRegistrants,
            cancellationToken
        );
        var registrant = isPeriodic
            ? await _coRegistrants.Resolve(document, result.Registrants, cancellationToken)
            : null;
        await PersistRegistrantCover(
            document,
            result.RegistrantCovers,
            cancellationToken,
            registrant,
            result.Registrants
        );
        await PersistCoverNameChange(document, result.CoverNameChanges, cancellationToken);
        await PersistCoverEvidence(document, result, cancellationToken);
        return registrant;
    }

    private Task<HistoricalFiscalCalendar> ArchivedCalendar(
        Document document,
        string filerCik,
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> incomingAnnualPeriods,
        CancellationToken cancellationToken
    ) =>
        _calendarReader == null
            ? throw new InvalidOperationException(
                "An archived report needs the historical calendar reader."
            )
            : _calendarReader.ReadForArchived(
                document,
                filerCik,
                incomingAnnualPeriods,
                cancellationToken
            );

    // The captured envelope's text, or null when it is above the parse ceiling. Only a capture that was opened is
    // named as refused: a recorded size can belong to one that has been replaced.
    private async Task<(string Text, Guid? RefusedCapture)> ReadEnvelope(
        Document document,
        CancellationToken cancellationToken
    )
    {
        if (document.XbrlUncompressedSize > MaxParseableEnvelopeBytes)
        {
            _logger.LogWarning(
                "Skipping dimensional-fact extraction for document {DocumentId} ({Accession}): "
                    + "envelope is {Size} bytes, above the {Limit}-byte parse ceiling.",
                document.Id,
                document.AccessionNumber,
                document.XbrlUncompressedSize,
                MaxParseableEnvelopeBytes
            );
            return (null, null);
        }

        var content = await GzipCompressor.ReadBounded(
            _fileManager,
            document.XbrlContent,
            MaxParseableEnvelopeBytes,
            cancellationToken
        );
        if (content == null)
        {
            _logger.LogWarning(
                "Skipping dimensional-fact extraction for document {DocumentId} ({Accession}): "
                    + "decompressed envelope exceeds the {Limit}-byte parse ceiling.",
                document.Id,
                document.AccessionNumber,
                MaxParseableEnvelopeBytes
            );
            return (null, document.XbrlContentId);
        }

        return (Encoding.UTF8.GetString(content), null);
    }

    /// <summary>
    /// Reads a stored filing's cover again for its evidence alone (<see cref="IssuerCoverEvidence"/>): no fact, no
    /// latest-symbol row and no version stamp of the document changes.
    /// </summary>
    internal async Task ReadCoverEvidence(Document document, CancellationToken cancellationToken)
    {
        var (envelope, refusedCapture) = await ReadEnvelope(document, cancellationToken);
        if (envelope == null)
        {
            await WithdrawCoverEvidence(document, refusedCapture, cancellationToken);
            return;
        }
        await PersistCoverEvidence(
            document,
            _inlineParser.ParseEnvelope(envelope),
            cancellationToken
        );
    }

    internal async Task PersistCoverEvidence(
        Document document,
        InlineXbrlParseResult cover,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await new CoverEvidenceWriter(dbContext).Write(document, cover, cancellationToken);
    }

    // A capture that cannot be read as a cover leaves nothing an earlier one of the filing stated.
    private async Task WithdrawCoverEvidence(
        Document document,
        Guid? refusedCapture,
        CancellationToken cancellationToken
    )
    {
        if (document.DocumentType?.IsEsef() == true)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await new CoverEvidenceWriter(dbContext).WithdrawUnreadable(
            document.Id,
            refusedCapture,
            cancellationToken
        );
    }

    private void LogUnreadableFigures(
        Document document,
        IReadOnlyCollection<UnreadableXbrlFigure> unreadable
    )
    {
        if (unreadable.Count == 0)
            return;
        _logger.LogWarning(
            "Document {DocumentId} ({Accession}) states {Count} figure(s) whose text does not fit the declared number "
                + "format; none was read. Formats and samples: {Samples}",
            document.Id,
            document.AccessionNumber,
            unreadable.Count,
            string.Join(
                "; ",
                unreadable
                    .GroupBy(figure => figure.Fact.FiledFormat)
                    .Select(format =>
                        $"{format.Key} x{format.Count()}: \"{UnreadableFigureGate.Sample(format.First().Text)}\""
                    )
            )
        );
    }

    private async Task WithdrawUnreadable(
        Document document,
        IReadOnlyCollection<UnreadableXbrlFigure> unreadable,
        IReadOnlyCollection<ParsedXbrlFact> parsed,
        CancellationToken cancellationToken
    )
    {
        var figures = UnreadableFigureGate.Withdrawable(unreadable, parsed);
        if (figures.Count == 0)
            return;
        await _unreadableFigureGate.Withdraw(document, figures, cancellationToken);
    }

    /// <summary>
    /// True when Company Facts has written a consolidated standard-taxonomy fact under the
    /// document's accession, i.e. the API processed this filing and stays authoritative for it.
    /// </summary>
    private async Task<bool> HasCompanyFactsCoverage(
        Document document,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var companyFacts = dbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.DimensionsKey == ""
                && f.Source == FinancialFactSource.CompanyFacts
                && f.FinancialConcept.Taxonomy != FactTaxonomy.Custom
            );
        // The importer links its rows to the stored document, so the DocumentId index answers
        // the common covered case; the accession probe catches rows imported before the
        // document was stored.
        return await companyFacts.AnyAsync(f => f.DocumentId == document.Id, cancellationToken)
            || await companyFacts.AnyAsync(
                f =>
                    f.EquityIssuerId == document.EquityIssuerId
                    && f.AccessionNumber == document.AccessionNumber,
                cancellationToken
            );
    }

    /// <summary>
    /// True when Company Facts has written the cover-page share count of the document's accession. It can carry the
    /// filing's statements and omit that one figure.
    /// </summary>
    private async Task<bool> CompanyFactsStatesCoverCount(
        Document document,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        return await ConsolidatedCoverCounts(dbContext.Set<FinancialFact>())
            .AnyAsync(
                f =>
                    f.EquityIssuerId == document.EquityIssuerId
                    && f.AccessionNumber == document.AccessionNumber
                    && f.Source == FinancialFactSource.CompanyFacts,
                cancellationToken
            );
    }

    /// <summary>The stored cover-page share counts stated without a dimension, i.e. for the whole registrant.</summary>
    internal static IQueryable<FinancialFact> ConsolidatedCoverCounts(
        IQueryable<FinancialFact> facts
    ) =>
        facts.Where(f =>
            f.DimensionsKey == ""
            && f.FinancialConcept.Taxonomy == FactTaxonomy.Dei
            && CoverShareCountTags.Contains(f.FinancialConcept.Tag)
        );

    // The store is asked only for a report that states a per-share figure in a currency its money facts never use,
    // which almost no report does.
    private async Task<(
        List<ParsedXbrlFact> Facts,
        List<ParsedXbrlFact> Superseded
    )> CorrectPerShareCurrency(
        Document document,
        List<ParsedXbrlFact> parsed,
        CancellationToken cancellationToken
    )
    {
        var currency = PerShareCurrency.ReportCurrency(parsed);
        var foreign = PerShareCurrency.Foreign(parsed, currency);
        if (foreign.Count == 0)
            return (parsed, []);
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (document.XbrlType == XbrlType.JsonXbrl)
            await PerShareCurrencyEvidence.TakeFromInlineCopy(
                dbContext,
                document,
                foreign,
                cancellationToken
            );
        var (facts, superseded) = PerShareCurrency.Correct(
            parsed,
            currency,
            await PerShareCurrencyEvidence.OtherReportCurrencies(
                dbContext,
                document,
                cancellationToken
            )
        );
        var restated = facts.Count(f => f.HasRestatedUnit);
        if (restated > 0)
            _logger.LogWarning(
                "Restated {Count} per-share fact(s) of document {DocumentId} ({Accession}) from {Filed}: its only money currency is {Currency}.",
                restated,
                document.Id,
                document.AccessionNumber,
                string.Join(
                    ",",
                    superseded
                        .Where(f => !f.HasRestatedUnit)
                        .Select(f => f.Unit)
                        .Distinct(StringComparer.Ordinal)
                ),
                currency
            );
        return (facts, superseded);
    }

    // The unit is part of the natural key, so a figure lands beside the row an earlier read stored in the currency
    // this one decided against. That row goes only when this read built the figure, whichever instance won the
    // collapse, so a deferred or dropped figure keeps its old row, and never when this read states that unit too.
    private async Task RemoveSupersededPerShare(
        Document document,
        List<ParsedXbrlFact> superseded,
        IEnumerable<FinancialFact> stored,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        if (superseded.Count == 0)
            return;
        var unitsBySlot = stored.ToLookup(
            f => (f.FinancialConceptId, f.PeriodStart, f.PeriodEnd, f.DimensionsKey),
            f => f.Unit
        );
        var keys = superseded
            .Select(original =>
                TryResolveConcept(original, out var taxonomy, out var tag)
                && conceptIds.TryGetValue((taxonomy, tag), out var conceptId)
                    ? (
                        ConceptId: conceptId,
                        original.Unit,
                        original.PeriodStart,
                        original.PeriodEnd,
                        DimensionsKey: XbrlDimensionsKey.Compute(original.Dimensions)
                    )
                    : default
            )
            .Where(key => key.ConceptId != Guid.Empty)
            .Distinct()
            .ToList();
        if (keys.Count == 0)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        foreach (var key in keys)
        {
            var units = unitsBySlot[
                (key.ConceptId, key.PeriodStart, key.PeriodEnd, key.DimensionsKey)
            ]
                .Distinct()
                .ToList();
            if (units.Count == 0 || units.Contains(key.Unit))
                continue;
            var refusals = dbContext
                .Set<FinancialFactRefusal>()
                .Where(EsefXbrlOwnership.Refusal)
                .Where(r =>
                    r.EquityIssuerId == document.EquityIssuerId
                    && r.FinancialConceptId == key.ConceptId
                    && r.PeriodStart == key.PeriodStart
                    && r.PeriodEnd == key.PeriodEnd
                    && r.AccessionNumber == document.AccessionNumber
                    && r.DocumentId == document.Id
                    && r.DimensionsKey == key.DimensionsKey
                );
            var facts = dbContext
                .Set<FinancialFact>()
                .Where(EsefXbrlOwnership.Fact)
                .Where(f =>
                    f.EquityIssuerId == document.EquityIssuerId
                    && f.FinancialConceptId == key.ConceptId
                    && f.PeriodStart == key.PeriodStart
                    && f.PeriodEnd == key.PeriodEnd
                    && f.AccessionNumber == document.AccessionNumber
                    && f.DocumentId == document.Id
                    && f.DimensionsKey == key.DimensionsKey
                );
            // The replacement can be blocked by another source occupying the same key.
            if (
                !await facts.AnyAsync(f => units.Contains(f.Unit), cancellationToken)
                && !await refusals.AnyAsync(r => units.Contains(r.Unit), cancellationToken)
            )
                continue;
            // The ledger first: a refusal left behind could store the row again.
            await refusals.Where(r => r.Unit == key.Unit).ExecuteDeleteAsync(cancellationToken);
            await facts.Where(f => f.Unit == key.Unit).ExecuteDeleteAsync(cancellationToken);
        }
    }

    // An xBRL-JSON copy has no page and takes its currency from what this file came to, so one holding a figure in a
    // currency decided against here has to be read again. It is sent back before this file's first write: a read stopped
    // half way then leaves a needless read behind and never a copy nothing selects any more.
    private async Task QueueJsonCopies(
        Document document,
        IReadOnlyCollection<ParsedXbrlFact> superseded,
        CancellationToken cancellationToken
    )
    {
        if (superseded.Count == 0 || document.XbrlType == XbrlType.JsonXbrl)
            return;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var copies = await PerShareCurrencyEvidence
            .Copies(dbContext, document)
            .Where(copy =>
                copy.XbrlType == XbrlType.JsonXbrl && copy.XbrlStatus == XbrlCaptureStatus.Captured
            )
            .Select(copy => copy.Id)
            .ToListAsync(cancellationToken);
        if (copies.Count == 0)
            return;
        var figures = superseded
            .Select(figure =>
                (PerShareCurrencyEvidence.FigureKey.Of(figure), PerShareCurrency.Of(figure))
            )
            .ToHashSet();
        var holding = (
            await PerShareCurrencyEvidence.Figures(
                dbContext,
                document.EquityIssuerId,
                copies,
                cancellationToken
            )
        )
            .Where(row => figures.Contains((row.Key, row.Currency)))
            .Select(row => row.DocumentId)
            .Distinct()
            .ToList();
        if (holding.Count > 0)
            await dbContext
                .Set<Document>()
                .Where(copy => holding.Contains(copy.Id))
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(copy => copy.XbrlFactsVersion, 0)
                            .SetProperty(copy => copy.XbrlFactsAttempts, 0),
                    cancellationToken
                );
    }

    private async Task WithdrawPeriodicFills(
        Document document,
        bool coverCounts,
        bool archived,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        IQueryable<FinancialFact> facts = dbContext.Set<FinancialFact>();
        // The accession can have a live copy's fills beside an archived report's own.
        if (archived)
            facts = facts.Where(f => f.DocumentId == document.Id);
        await facts
            .Where(f =>
                f.EquityIssuerId == document.EquityIssuerId
                && f.AccessionNumber == document.AccessionNumber
                && f.DimensionsKey == ""
                && f.Source == FinancialFactSource.FilingXbrl
                && f.FinancialConcept.Taxonomy != FactTaxonomy.Custom
                && (
                    f.FinancialConcept.Taxonomy == FactTaxonomy.Dei
                    && CoverShareCountTags.Contains(f.FinancialConcept.Tag)
                ) == coverCounts
            )
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps the facts this extractor is allowed to persist: a concept in a
    /// standard taxonomy with explicit dimensions, a filer-extension concept,
    /// or a source-identified consolidated context used only to fill absent API
    /// facts (foreign reports always, a 10-Q/10-K when <paramref name="periodicFill"/>).
    /// Values must fit their columns. With <paramref name="ownFigures"/> the facts are a co-registrant's own
    /// (<see cref="RegistrantOwnership.OwnFigures"/>), which Company Facts never states: every
    /// undimensioned one is kept, the cover-page share count included.
    /// </summary>
    internal static List<PersistableXbrlFact> SelectPersistable(
        List<ParsedXbrlFact> parsed,
        Document document = null,
        bool periodicFill = false,
        bool ownFigures = false
    )
    {
        var selected = new List<PersistableXbrlFact>();
        foreach (var fact in parsed)
        {
            if (!TryResolveConcept(fact, out var taxonomy, out var tag))
                continue;
            if (
                taxonomy != FactTaxonomy.Custom
                && fact.Dimensions.Count == 0
                && !(
                    ownFigures
                        ? IsStandardNamespace(fact.Namespace)
                        : CanFillConsolidated(fact, document, periodicFill)
                )
            )
                continue;
            if (string.IsNullOrEmpty(fact.Unit) || fact.Unit.Length > UnitMaxLength)
                continue;
            if (tag.Length > QNameMaxLength)
                continue;
            if (
                fact.Dimensions.Any(d =>
                    string.IsNullOrEmpty(d.Axis)
                    || string.IsNullOrEmpty(d.Member)
                    || d.Axis.Length > QNameMaxLength
                    || d.Member.Length > QNameMaxLength
                )
            )
                continue;

            selected.Add(
                new PersistableXbrlFact
                {
                    Fact = fact,
                    Taxonomy = taxonomy,
                    Tag = tag,
                    DimensionsKey = XbrlDimensionsKey.Compute(fact.Dimensions),
                }
            );
        }
        return selected;
    }

    // Prefix spelling alone is not authority to create a standard financial fact.
    private static bool IsStandardNamespace(string namespaceUri) =>
        Uri.TryCreate(namespaceUri, UriKind.Absolute, out var uri)
        && uri.Host is "fasb.org" or "xbrl.sec.gov" or "xbrl.ifrs.org";

    private static bool CanFillConsolidated(
        ParsedXbrlFact fact,
        Document document,
        bool periodicFill
    )
    {
        if (document == null)
            return false;
        var form = document.DocumentType;
        var esef = form?.IsEsef() == true;
        if (
            !esef
            && form != DocumentType.SixK
            && form != DocumentType.SixKa
            && form != DocumentType.TwentyF
            && form != DocumentType.TwentyFa
            && form != DocumentType.FortyF
            && form != DocumentType.FortyFa
            && !(periodicFill && DomesticPeriodicForms.Contains(form))
        )
            return false;

        // Prefix spelling alone is not authority to create a standard financial fact.
        if (
            !Uri.TryCreate(fact.Namespace, UriKind.Absolute, out var conceptNamespace)
            || conceptNamespace.Host != FinancialTaxonomyHost(fact, form)
        )
            return false;

        // A European ESEF report states its filer under ISO 17442 rather than as a CIK, so the same
        // unqualified-context test is made against the issuer's LEI. The comparison is exact: an LEI is one
        // fixed-width identifier with no leading-zero convention to trim.
        if (esef)
        {
            var sourceLei = fact.ConsolidatedLei;
            var issuerLei = document.Issuer?.LegalEntityIdentifier;
            return !string.IsNullOrEmpty(sourceLei)
                && !string.IsNullOrEmpty(issuerLei)
                && string.Equals(sourceLei, issuerLei, StringComparison.OrdinalIgnoreCase);
        }

        return FilesForIssuer(fact.ConsolidatedCik, document.Issuer);
    }

    // Every attached CIK files for the issuer (holdco reorganisations, co-registrants), the same
    // set the Company Facts import reads.
    internal static bool FilesForIssuer(string sourceCik, EquityIssuer issuer)
    {
        if (
            string.IsNullOrEmpty(sourceCik)
            || !sourceCik.All(char.IsAsciiDigit)
            || sourceCik.TrimStart('0').Length == 0
            || issuer == null
        )
            return false;
        return new[] { issuer.Cik }
            .Concat(issuer.SecondaryCiks ?? [])
            .Any(issuerCik =>
                !string.IsNullOrEmpty(issuerCik)
                && issuerCik.All(char.IsAsciiDigit)
                && sourceCik.TrimStart('0') == issuerCik.TrimStart('0')
            );
    }

    // Of the SEC's cover-page taxonomy only the share count is a financial fact, and only a 10-Q/10-K cover states it
    // beside statements in the same shares; a foreign annual report counts ordinary shares behind a listed receipt.
    private static string FinancialTaxonomyHost(ParsedXbrlFact fact, DocumentType form) =>
        fact.Taxonomy?.ToLowerInvariant() switch
        {
            "ifrs-full" => "xbrl.ifrs.org",
            "us-gaap" => "fasb.org",
            "dei"
                when DomesticPeriodicForms.Contains(form)
                    && CoverShareCountTags.Contains(fact.Tag) => "xbrl.sec.gov",
            _ => null,
        };

    /// <summary>The cover-page concepts <see cref="SharesOutstandingProvider"/> reads as the issuer's share count.</summary>
    internal static readonly string[] CoverShareCountTags = FinancialConceptAliases.TryResolve(
        "shares-outstanding",
        out var shareCountConcepts
    )
        ? shareCountConcepts
            .Where(concept => concept.Taxonomy == FactTaxonomy.Dei)
            .Select(concept => concept.Tag)
            .ToArray()
        : [];

    private static bool IsCoverShareCount(FactTaxonomy taxonomy, string tag) =>
        taxonomy == FactTaxonomy.Dei && CoverShareCountTags.Contains(tag);

    /// <summary>
    /// Resolves a parsed fact's concept identity: standard-taxonomy prefixes
    /// map to their enum arm with the tag as-is; anything else is a
    /// filer-extension concept (<see cref="FactTaxonomy.Custom"/>, tag stored
    /// as <c>prefix:Tag</c>) when its namespace URI is owned by neither a
    /// standards body nor the SEC — namespace ownership is authoritative, the
    /// prefix spelling is not. Facts whose prefix is undeclared or whose
    /// namespace belongs to a reference taxonomy (country, currency, exch, …,
    /// all standards-body-hosted) resolve to nothing and are skipped.
    /// </summary>
    internal static bool TryResolveConcept(
        ParsedXbrlFact fact,
        out FactTaxonomy taxonomy,
        out string tag
    )
    {
        tag = fact.Tag;
        if (string.IsNullOrEmpty(fact.Tag) || string.IsNullOrEmpty(fact.Taxonomy))
        {
            taxonomy = default;
            return false;
        }
        if (TryMapTaxonomy(fact.Taxonomy, out taxonomy))
            return true;
        if (!IsFilerExtensionNamespace(fact.Namespace))
            return false;

        taxonomy = FactTaxonomy.Custom;
        // Prefix casing follows the filer's whim; lowercase it so the same
        // concept lands on one FinancialConcept row across filings.
        //
        // Keying on the PREFIX (not the namespace URI) is a deliberate
        // trade-off: extension namespace URIs are re-dated every filing
        // (http://www.adobe.com/20231201 → …/20241129), so a URI key would
        // split one company's concept history across rows, while the prefix
        // is stable for a filer. Two filers sharing a generic prefix + local
        // name would share a concept row — harmless for values (facts are
        // stock-scoped, and extension concepts carry no SEC label; display
        // labels are humanized from the local name), so meaning cannot leak
        // across companies.
        tag = $"{fact.Taxonomy.ToLowerInvariant()}:{fact.Tag}";
        return true;
    }

    // Registrable domains that host the standard and reference XBRL
    // taxonomies (FASB us-gaap/srt, SEC dei/country/currency/exch/…, IFRS,
    // XBRL spec/utility namespaces, legacy xbrl.us, W3C schema machinery).
    // A concept namespace under any other domain is, per the EDGAR filer
    // manual, the registrant's own extension taxonomy.
    private static readonly string[] StandardsBodyDomains =
    [
        "fasb.org",
        "sec.gov",
        "xbrl.org",
        "ifrs.org",
        "xbrl.us",
        "w3.org",
    ];

    /// <summary>
    /// True when the namespace URI parses and its host is owned by none of the
    /// standards bodies. Unparseable or missing namespaces return false — a
    /// concept that cannot be attributed is skipped, never misfiled.
    /// </summary>
    internal static bool IsFilerExtensionNamespace(string namespaceUri)
    {
        if (string.IsNullOrWhiteSpace(namespaceUri))
            return false;
        if (!Uri.TryCreate(namespaceUri, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host;
        if (string.IsNullOrEmpty(host))
            return false;
        return !StandardsBodyDomains.Any(domain =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)
        );
    }

    /// <summary>
    /// One row per natural-key slot. Filings routinely render the same fact
    /// more than once (cover page vs statement vs notes); when duplicates
    /// disagree on precision, keep the most precise rendering (highest XBRL
    /// <c>decimals</c>). A consolidated standard fact whose renderings
    /// conflict beyond their precision (<see cref="XbrlDuplicateFacts"/>) is
    /// dropped: it is not a recoverable missing value, and document order
    /// must never choose it. With <paramref name="unanimousOnly"/> it is dropped when any two values
    /// differ, for a caller that writes to rows already stored; so are figures restated from two
    /// currencies, which are no roundings of one amount.
    /// </summary>
    internal static List<PersistableXbrlFact> CollapseToNaturalKey(
        List<PersistableXbrlFact> candidates,
        bool unanimousOnly = false
    ) =>
        candidates
            .GroupBy(c =>
                (
                    c.Taxonomy,
                    c.Tag,
                    c.Fact.Unit,
                    c.Fact.PeriodStart,
                    c.Fact.PeriodEnd,
                    c.DimensionsKey
                )
            )
            .Select(g =>
                g.Key.Taxonomy == FactTaxonomy.Custom || g.Key.DimensionsKey != ""
                    ? g.OrderByDescending(c => c.Fact.Decimals ?? int.MinValue).First()
                : unanimousOnly || g.Any(c => c.Fact.HasRestatedUnit)
                    ? XbrlDuplicateFacts.Unanimous(g.ToList(), c => c.Fact)
                : XbrlDuplicateFacts.MostPreciseConsistent(g.ToList(), c => c.Fact)
            )
            .Where(c => c != null)
            .ToList();

    /// <summary>
    /// Fiscal identity for a parsed period. Unlike the Company Facts API, raw
    /// XBRL carries no fy/fp identity, so resolve from the company's fiscal
    /// year end; when that metadata is missing, fall back to a calendar
    /// approximation (annual-length durations → FY, anything else → the
    /// calendar quarter of the period end) — the same spirit as the API path's
    /// fallback to the SEC-supplied filing identity.
    /// </summary>
    internal static (int Year, SecFiscalPeriod Period) ResolveFiscalIdentity(
        DateOnly periodStart,
        DateOnly periodEnd,
        int? fiscalYearEndMonth,
        int? fiscalYearEndDay,
        HistoricalFiscalCalendar calendar = null
    )
    {
        var resolved =
            calendar != null
                ? calendar.Resolve(periodStart, periodEnd)
                : FiscalPeriodResolver.Resolve(
                    periodStart,
                    periodEnd,
                    fiscalYearEndMonth,
                    fiscalYearEndDay,
                    classifyInterimInstants: true
                );
        if (resolved != null)
            return resolved.Value;

        var durationDays = periodEnd.DayNumber - periodStart.DayNumber;
        if (durationDays >= 350 && durationDays <= 380)
            return (periodEnd.Year, SecFiscalPeriod.FullYear);

        var quarter = (periodEnd.Month - 1) / 3 + 1;
        var period = quarter switch
        {
            1 => SecFiscalPeriod.Q1,
            2 => SecFiscalPeriod.Q2,
            3 => SecFiscalPeriod.Q3,
            _ => SecFiscalPeriod.Q4,
        };
        return (periodEnd.Year, period);
    }

    // Where the calendar cannot place a cover count's as-of date, the report's stated period can place it,
    // as Company Facts labels it.
    private static (DateOnly Start, DateOnly End) FiscalPlace(
        PersistableXbrlFact candidate,
        Document document,
        HistoricalFiscalCalendar calendar
    )
    {
        var fact = candidate.Fact;
        if (
            candidate.DimensionsKey == ""
            && IsCoverShareCount(candidate.Taxonomy, candidate.Tag)
            && document.StatedReportingForDate is { } periodEnd
            && (
                calendar.RefusesCalendar(fact.PeriodStart, fact.PeriodEnd)
                || calendar.Resolve(fact.PeriodStart, fact.PeriodEnd) == null
            )
        )
            return (periodEnd, periodEnd);
        return (fact.PeriodStart, fact.PeriodEnd);
    }

    private static FinancialFact BuildFact(
        Document document,
        EquityIssuer stock,
        PersistableXbrlFact candidate,
        Guid conceptId,
        (int Year, SecFiscalPeriod Period) fiscal
    )
    {
        var fact = candidate.Fact;
        return new FinancialFact
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = conceptId,
            DocumentId = document.Id,
            Unit = fact.Unit,
            PeriodType = fact.IsInstant ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            Value = fact.Value,
            Decimals = fact.Decimals,
            FiscalYear = fiscal.Year,
            FiscalPeriod = fiscal.Period,
            Form = document.DocumentType,
            FiledDate = document.ReportingDate,
            AccessionNumber = document.AccessionNumber,
            DimensionsKey = candidate.DimensionsKey,
            Source = FinancialFactSource.FilingXbrl,
        };
    }

    /// <summary>
    /// Inserts any missing <see cref="FinancialConcept"/> rows (no labels —
    /// raw XBRL carries none; the API import fills them in later without
    /// blanking, see its WhenMatched), then returns a (taxonomy, tag) → id map.
    /// </summary>
    private async Task<Dictionary<(FactTaxonomy, string), Guid>> ResolveConcepts(
        List<PersistableXbrlFact> persistable,
        CancellationToken cancellationToken
    )
    {
        // Emit the rows in a stable (Taxonomy, Tag) order. Standard concepts
        // (us-gaap:Revenues, …) recur in nearly every filing, so this extractor
        // and the Company Facts importer routinely upsert an overlapping set
        // concurrently. INSERT … ON CONFLICT locks the touched rows in list
        // order; from an unordered HashSet the two writers would grab the same
        // shared rows in opposite orders and deadlock (40P01). A single global
        // order — matched by the importer — makes an ABBA cycle impossible.
        var pairs = persistable.Select(c => (c.Taxonomy, c.Tag)).ToHashSet();
        var concepts = pairs
            .OrderBy(pair => pair.Item1)
            .ThenBy(pair => pair.Item2, StringComparer.Ordinal)
            .Select(pair => new FinancialConcept { Taxonomy = pair.Item1, Tag = pair.Item2 })
            .ToList();

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        // Raw XBRL carries no labels, so this path only ever needs the concept
        // rows to exist — it has nothing to write. DO NOTHING (rather than a
        // Label = existing.Label no-op update) skips taking write locks on the
        // hundreds of already-present shared concept rows, shrinking the window
        // in which this hot table contends with the importer; the importer path
        // still fills labels/descriptions in.
        await dbContext
            .Set<FinancialConcept>()
            .UpsertRange(concepts)
            .On(c => new { c.Taxonomy, c.Tag })
            .NoUpdate()
            .RunAsync(cancellationToken);

        var conceptRepository =
            scope.ServiceProvider.GetRequiredService<FinancialConceptRepository>();
        var taxonomies = pairs.Select(p => p.Item1).Distinct().ToList();
        var tags = pairs.Select(p => p.Item2).Distinct().ToList();

        var rows = await conceptRepository
            .GetMatching(taxonomies, tags)
            .Select(c => new
            {
                c.Taxonomy,
                c.Tag,
                c.Id,
            })
            .ToListAsync(cancellationToken);

        return rows.Where(r => pairs.Contains((r.Taxonomy, r.Tag)))
            .ToDictionary(r => (r.Taxonomy, r.Tag), r => r.Id);
    }

    /// <summary>
    /// Upserts the filing's cover-page 12(b) rows into <see cref="IssuerSecurityRegistration"/>
    /// (per-symbol, newer filing wins — the historical drain visits old filings
    /// after new ones, so an older statement never overwrites a newer row) and
    /// re-materializes the stock's <see cref="EquitySecurity.RegistrationType"/>
    /// from the row matching its ticker. A filing with no usable 12(b) rows
    /// leaves both untouched: absence of the table is not evidence the
    /// previously-stated rows stopped being true (many report types omit the
    /// cover), and delisted symbols keep their last authoritative statement.
    /// A combined filing is stored once per co-registrant, but each row is one registrant's
    /// (<see cref="CoverRowOwnership"/>). A copy removes the rows it wrote under an earlier
    /// attribution and sends back the issuer's older filings stating them, and any other copy whose
    /// open rows disagree with the rule under the inputs it read, so the copies and filings settle
    /// on the same rows whatever order they are read in.
    /// All of it is one write (<see cref="CoverWriteGuard"/>), and none of it happens once the stored
    /// filing has another capture than the one that was read.
    /// </summary>
    internal async Task PersistCoverListings(
        Document document,
        List<ParsedSecurityListing> listings,
        CoverRegistrantSet coverRegistrants,
        CancellationToken cancellationToken
    )
    {
        var titled = listings
            .Where(listing =>
                NormalizeTradingSymbol(listing.TradingSymbol) != null
                && !string.IsNullOrWhiteSpace(listing.Title)
            )
            .ToList();
        // The filing names these symbols but its title for them breaks off.
        var untitledSymbols = listings
            .Where(listing => listing.IsTitleIncomplete)
            .Select(listing => NormalizeTradingSymbol(listing.TradingSymbol))
            .Where(symbol => symbol != null)
            .ToList();
        if (titled.Count == 0)
        {
            await WithdrawTitlesNotReadInFull(document, untitledSymbols, cancellationToken);
            return;
        }

        await _coverWriteGuard.WriteIfCurrent(
            document,
            scope =>
                WriteCoverListings(
                    scope,
                    document,
                    titled,
                    untitledSymbols,
                    coverRegistrants,
                    cancellationToken
                ),
            cancellationToken
        );
    }

    private static async Task WriteCoverListings(
        IServiceScope scope,
        Document document,
        List<ParsedSecurityListing> titled,
        List<string> untitledSymbols,
        CoverRegistrantSet coverRegistrants,
        CancellationToken cancellationToken
    )
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var listedRepository =
            scope.ServiceProvider.GetRequiredService<IssuerSecurityRegistrationRepository>();
        var evidenceRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerTickerEvidenceRepository>();

        var issuerRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuer =
            await issuerRepository.Get(document.EquityIssuerId)
            ?? throw new InvalidOperationException("The filing's native issuer is missing.");
        if (titled.Any(CoverRowOwnership.NeedsDirectory))
            coverRegistrants = await MapFileNumbers(
                scope,
                document,
                coverRegistrants,
                cancellationToken
            );
        var directoryHolders = await LatestDirectoryHolders(
            scope,
            titled
                .Where(CoverRowOwnership.NeedsDirectory)
                .Select(listing => NormalizeTradingSymbol(listing.TradingSymbol))
                .Distinct()
                .ToList(),
            cancellationToken
        );
        var carriesFinancialStatements = FinancialStatementForms.Contains(document.DocumentType);

        var incoming = RowsBySymbol(
            titled.Where(listing =>
                CoverRowOwnership.IsIssuersRow(
                    listing,
                    issuer,
                    coverRegistrants,
                    directoryHolders.GetValueOrDefault(
                        NormalizeTradingSymbol(listing.TradingSymbol)
                    ) ?? [],
                    carriesFinancialStatements
                )
            )
        );

        var ownSymbols = incoming.Keys.ToList();
        evidenceRepository.Delete(
            await evidenceRepository
                .GetAll()
                .Where(row =>
                    row.SourceDocumentId == document.Id
                    && !ownSymbols.Contains(row.Ticker)
                    && !untitledSymbols.Contains(row.Ticker)
                )
                .ToListAsync(cancellationToken)
        );
        var withdrawn = await listedRepository
            .GetByIssuerId(issuer.Id)
            .Where(row =>
                row.AccessionNumber == document.AccessionNumber
                && !ownSymbols.Contains(row.TradingSymbol)
            )
            .ToListAsync(cancellationToken);
        listedRepository.Delete(withdrawn);
        // The withdrawal and both re-arms commit together: had the withdrawal been committed alone, a stop
        // before the re-arm lost the row for good, since a retry finds nothing left to withdraw and so
        // never sends the older statements back.
        await RearmOtherStatements(
            scope,
            document,
            withdrawn.Select(row => row.TradingSymbol).ToList(),
            cancellationToken
        );
        await RearmDisagreeingCopies(
            scope,
            document,
            titled,
            coverRegistrants,
            directoryHolders,
            carriesFinancialStatements,
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
        // The symbols whose "Common" this read takes away, replaces or leaves unproven.
        var withdrawnSymbols = withdrawn.Select(row => row.TradingSymbol).ToList();
        if (incoming.Count == 0)
        {
            await UnprovenCommonKind.TakeBack(
                dbContext,
                issuer.Id,
                withdrawnSymbols,
                cancellationToken
            );
            return;
        }

        var evidence = incoming.Keys.Select(symbol => new EquityIssuerTickerEvidence
        {
            EquityIssuerId = issuer.Id,
            Ticker = symbol,
            FiledDate = document.ReportingDate,
            SourceDocumentId = document.Id,
            AccessionNumber = document.AccessionNumber,
        });
        await evidenceRepository.UpsertRange(evidence, cancellationToken);

        var existingBySymbol = await listedRepository
            .GetByIssuerId(issuer.Id)
            .ToDictionaryAsync(row => row.TradingSymbol, StringComparer.Ordinal, cancellationToken);

        var primaryListing = UsEquityDirectory.MainLine(issuer);
        var tickerSymbol = NormalizeTradingSymbol(primaryListing?.Ticker);
        var readCommonForTicker = false;
        foreach (var (symbol, listing) in incoming)
        {
            if (existingBySymbol.TryGetValue(symbol, out var row))
            {
                // A filing of the same day yields to the greater accession, so read order never picks the row.
                // Re-read the filing's own row even when only the proof of its title has changed.
                if (
                    row.AccessionNumber != document.AccessionNumber
                    && (
                        document.ReportingDate < row.FiledDate
                        || (
                            document.ReportingDate == row.FiledDate
                            && string.CompareOrdinal(document.AccessionNumber, row.AccessionNumber)
                                < 0
                        )
                    )
                )
                    continue;
            }
            else
            {
                row = listedRepository.Add(
                    new IssuerSecurityRegistration
                    {
                        EquityIssuerId = issuer.Id,
                        TradingSymbol = symbol,
                    }
                );
                existingBySymbol[symbol] = row;
            }

            if (BareCommonTitle.Is(row.Title) && !BareCommonTitle.Is(listing.Title))
                withdrawnSymbols.Add(symbol);
            row.Title = listing.Title.TruncateToFit(ListingTitleMaxLength);
            var provesCommon = BareCommonTitle.Is(listing.Title) && document.XbrlContentId.HasValue;
            row.FullTitleDocumentId = provesCommon ? document.Id : null;
            row.FullTitleXbrlContentId = provesCommon ? document.XbrlContentId : null;
            if (symbol == tickerSymbol)
                readCommonForTicker = provesCommon;
            row.ExchangeName = listing.ExchangeName.TruncateToFit(ListingExchangeMaxLength);
            row.AccessionNumber = document.AccessionNumber;
            row.FiledDate = document.ReportingDate;
        }

        if (tickerSymbol != null && existingBySymbol.TryGetValue(tickerSymbol, out var tickerRow))
        {
            // Only the owned row this read just established can count before the worker stamps the filing, and under a
            // symbol another security has or had the title may be that one's.
            if (
                !BareCommonTitle.Is(tickerRow.Title)
                || (
                    readCommonForTicker
                    || await listedRepository
                        .GetCommonTitlesReadInFull()
                        .AnyAsync(row => row.Id == tickerRow.Id, cancellationToken)
                )
                    && !await listedRepository.IsSharedSymbol(
                        issuer.Id,
                        tickerSymbol,
                        cancellationToken
                    )
            )
            {
                primaryListing.Security.RegistrationType = ListedSecurityClassifier.Classify(
                    tickerRow.Title
                );
                primaryListing.Security.RegistrationTitle = tickerRow.Title;
            }
            else
                withdrawnSymbols.Add(tickerSymbol);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        // After the stamp above, which goes by what this read proves.
        await UnprovenCommonKind.TakeBack(
            dbContext,
            issuer.Id,
            withdrawnSymbols,
            cancellationToken
        );
    }

    // Clears the proof of a title whose capture is gone, can no longer be read as a cover, or was refused on opening.
    // BareCommonTitle.ReadInFull already passes over all but the last. The registration itself stays; the kind a
    // security had from the proof goes with it.
    private async Task ClearSkippedTitleProof(
        Document document,
        Guid? refusedCapture,
        CancellationToken cancellationToken
    )
    {
        // Keep skips read-only in the usual case. The write tests the stored document again under its lock.
        using (var scope = _scopeFactory.CreateScope())
            if (!await Unproven(scope).AnyAsync(cancellationToken))
                return;
        await _coverWriteGuard.Write(
            document,
            async scope =>
            {
                var symbols = await Unproven(scope)
                    .Select(row => row.TradingSymbol)
                    .ToListAsync(cancellationToken);
                await Unproven(scope)
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(row => row.FullTitleDocumentId, (Guid?)null)
                                .SetProperty(row => row.FullTitleXbrlContentId, (Guid?)null),
                        cancellationToken
                    );
                await UnprovenCommonKind.TakeBack(
                    scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                    document.EquityIssuerId,
                    symbols,
                    cancellationToken
                );
            },
            cancellationToken
        );

        IQueryable<IssuerSecurityRegistration> Unproven(IServiceScope scope)
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var covers = BareCommonTitle.ReadableCovers(dbContext);
            return new IssuerSecurityRegistrationRepository(dbContext)
                .GetByIssuerId(document.EquityIssuerId)
                .Where(row =>
                    row.FullTitleDocumentId == document.Id
                    && (
                        row.FullTitleXbrlContentId == refusedCapture
                        || !covers.Any(cover =>
                            cover.Id == document.Id
                            && cover.XbrlContentId == row.FullTitleXbrlContentId
                        )
                    )
                );
        }
    }

    // A cover without one whole title is no evidence against the rows stored from it, except those it may have
    // been cut to: a symbol whose title breaks off here, and a "Common" this read no longer finds.
    private async Task WithdrawTitlesNotReadInFull(
        Document document,
        List<string> untitledSymbols,
        CancellationToken cancellationToken
    )
    {
        // Most filings carry no cover at all, and those lock nothing.
        using (var scope = _scopeFactory.CreateScope())
            if (!await Cut(scope).AnyAsync(cancellationToken))
                return;
        await _coverWriteGuard.WriteIfCurrent(
            document,
            async scope =>
            {
                var withdrawn = await Cut(scope).ToListAsync(cancellationToken);
                if (withdrawn.Count == 0)
                    return;
                var dbContext =
                    scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
                dbContext.RemoveRange(withdrawn);
                await RearmOtherStatements(
                    scope,
                    document,
                    withdrawn.Select(row => row.TradingSymbol).ToList(),
                    cancellationToken
                );
                await dbContext.SaveChangesAsync(cancellationToken);
                await UnprovenCommonKind.TakeBack(
                    dbContext,
                    document.EquityIssuerId,
                    withdrawn.Select(row => row.TradingSymbol).ToList(),
                    cancellationToken
                );
            },
            cancellationToken
        );

        // BareCommonTitle.Is, spelled out for EF.
        IQueryable<IssuerSecurityRegistration> Cut(IServiceScope scope) =>
            new IssuerSecurityRegistrationRepository(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
            )
                .GetByIssuerId(document.EquityIssuerId)
                .Where(row =>
                    row.AccessionNumber == document.AccessionNumber
                    && (
                        untitledSymbols.Contains(row.TradingSymbol)
                        || row.Title.Trim().ToLower() == "common"
                    )
                );
    }

    /// <summary>
    /// One row per normalized symbol. The first rendering in the filing wins when a symbol repeats, except
    /// that a right gives way to the share it is attached to (<see cref="AttachedRight"/>).
    /// </summary>
    internal static Dictionary<string, ParsedSecurityListing> RowsBySymbol(
        IEnumerable<ParsedSecurityListing> listings
    )
    {
        var rows = new Dictionary<string, ParsedSecurityListing>(StringComparer.Ordinal);
        foreach (var listing in listings)
        {
            var symbol = NormalizeTradingSymbol(listing.TradingSymbol);
            if (
                !rows.TryAdd(symbol, listing)
                && AttachedRight.YieldsTo(rows[symbol].Title, listing.Title)
            )
                rows[symbol] = listing;
        }
        return rows;
    }

    // A co-registrant the cover names by file number only is the one issuer that stores its own copy
    // of this filing and whose own periodic covers state that file number (IssuerCoverStatement).
    // Only a registrant of the filing stores a copy, so an issuer that misstates another company's
    // file number, or types a placeholder, never names a co-registrant it does not file with; two
    // copies' issuers stating the number leave its CIK unknown, as do the checks in
    // CoverRowOwnership.WithFileNumberCiks.
    private static async Task<CoverRegistrantSet> MapFileNumbers(
        IServiceScope scope,
        Document document,
        CoverRegistrantSet coverRegistrants,
        CancellationToken cancellationToken
    )
    {
        var fileNumbers = coverRegistrants.FileNumbersWithoutCik;
        if (fileNumbers.Count == 0)
            return coverRegistrants;
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var copyIssuerIds = await new DocumentRepository(db)
            .GetLiveDocuments()
            .Where(copy => copy.AccessionNumber == document.AccessionNumber)
            .Select(copy => copy.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var statements = await scope
            .ServiceProvider.GetRequiredService<IssuerCoverStatementRepository>()
            .GetAll()
            .Where(statement =>
                fileNumbers.Contains(statement.FileNumber)
                && copyIssuerIds.Contains(statement.EquityIssuerId)
            )
            .Select(statement => new
            {
                statement.FileNumber,
                statement.EquityIssuerId,
                statement.Issuer.Cik,
                statement.Issuer.SecondaryCiks,
            })
            .ToListAsync(cancellationToken);
        var ciksByFileNumber = statements
            .GroupBy(statement => statement.FileNumber, StringComparer.Ordinal)
            .Where(group =>
                group.Select(statement => statement.EquityIssuerId).Distinct().Count() == 1
            )
            .ToDictionary(
                group => group.Key,
                group =>
                    (IReadOnlyCollection<string>)
                        new[] { group.First().Cik }
                            .Concat(group.First().SecondaryCiks ?? [])
                            .Where(cik => !string.IsNullOrEmpty(cik))
                            .ToList(),
                StringComparer.Ordinal
            );
        return CoverRowOwnership.WithFileNumberCiks(coverRegistrants, ciksByFileNumber);
    }

    // A copy read under older inputs (a file number not yet resolved, an earlier directory) may
    // disagree with the rule as this read applies it to an open row: it holds the row from this
    // filing while the rule gives it the row no longer, or the rule gives it the row while it holds
    // none from this filing or a later one. Such a copy goes back to the worker, so the copies settle
    // on one owner whatever order they are read in. A copy whose holding already agrees is left
    // alone, so under unchanged inputs each copy goes back at most once, and only open rows count,
    // since the rule never asks the directory or the file numbers about any other row. The update tests
    // each copy as it is by then, so one that went further back meanwhile stays there.
    private static async Task RearmDisagreeingCopies(
        IServiceScope scope,
        Document document,
        List<ParsedSecurityListing> titled,
        CoverRegistrantSet coverRegistrants,
        Dictionary<string, List<string>> directoryHolders,
        bool carriesFinancialStatements,
        CancellationToken cancellationToken
    )
    {
        var openSymbols = titled
            .Where(CoverRowOwnership.NeedsDirectory)
            .Select(listing => NormalizeTradingSymbol(listing.TradingSymbol))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (openSymbols.Count == 0)
            return;
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var copies = await new DocumentRepository(db)
            .GetLiveDocuments()
            .Where(copy =>
                copy.AccessionNumber == document.AccessionNumber
                && copy.EquityIssuerId != document.EquityIssuerId
            )
            .Select(copy => new { copy.Id, copy.EquityIssuerId })
            .ToListAsync(cancellationToken);
        if (copies.Count == 0)
            return;
        var issuerIds = copies.Select(copy => copy.EquityIssuerId).Distinct().ToList();
        var issuers = await scope
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .GetAll()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .ToListAsync(cancellationToken);
        var held = await scope
            .ServiceProvider.GetRequiredService<IssuerSecurityRegistrationRepository>()
            .GetAll()
            .Where(row =>
                issuerIds.Contains(row.EquityIssuerId) && openSymbols.Contains(row.TradingSymbol)
            )
            .Select(row => new
            {
                row.EquityIssuerId,
                row.TradingSymbol,
                row.AccessionNumber,
                row.FiledDate,
            })
            .ToListAsync(cancellationToken);

        bool Disagrees(EquityIssuer issuer, string symbol)
        {
            var given = titled.Any(listing =>
                NormalizeTradingSymbol(listing.TradingSymbol) == symbol
                && CoverRowOwnership.IsIssuersRow(
                    listing,
                    issuer,
                    coverRegistrants,
                    directoryHolders.GetValueOrDefault(symbol) ?? [],
                    carriesFinancialStatements
                )
            );
            var row = held.FirstOrDefault(candidate =>
                candidate.EquityIssuerId == issuer.Id && candidate.TradingSymbol == symbol
            );
            if (!given)
                return row?.AccessionNumber == document.AccessionNumber;
            // A row from a later filing, or a same-day greater accession, is one this filing's copy
            // would not overwrite either, so the copy already agrees.
            return row == null
                || row.FiledDate < document.ReportingDate
                || (
                    row.FiledDate == document.ReportingDate
                    && string.CompareOrdinal(row.AccessionNumber, document.AccessionNumber) < 0
                );
        }

        var disagreeing = issuers
            .Where(issuer => openSymbols.Any(symbol => Disagrees(issuer, symbol)))
            .Select(issuer => issuer.Id)
            .ToHashSet();
        var disagreeingCopies = copies
            .Where(copy => disagreeing.Contains(copy.EquityIssuerId))
            .Select(copy => copy.Id)
            .ToList();
        if (disagreeingCopies.Count == 0)
            return;
        await SendBack(
            new DocumentRepository(db)
                .GetLiveDocuments()
                .Where(copy =>
                    disagreeingCopies.Contains(copy.Id)
                    && copy.AccessionNumber == document.AccessionNumber
                    && copy.EquityIssuerId != document.EquityIssuerId
                ),
            cancellationToken
        );
    }

    // The test of the version is part of the update, so a filing another writer sent further back in the meantime keeps
    // that writer's version and attempts.
    private static Task<int> SendBack(
        IQueryable<Document> filings,
        CancellationToken cancellationToken
    ) =>
        filings
            .Where(filing => filing.XbrlFactsVersion > CoverRestatementVersion)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(filing => filing.XbrlFactsVersion, CoverRestatementVersion)
                        .SetProperty(filing => filing.XbrlFactsAttempts, 0),
                cancellationToken
            );

    // SEC's ticker directory keeps dated spans; the CIKs on the latest day each symbol appears are
    // the directory's last word on who holds it, even after the symbol left the file.
    private static async Task<Dictionary<string, List<string>>> LatestDirectoryHolders(
        IServiceScope scope,
        List<string> symbols,
        CancellationToken cancellationToken
    )
    {
        if (symbols.Count == 0)
            return [];
        var spans = await scope
            .ServiceProvider.GetRequiredService<SecTickerDirectoryObservationRepository>()
            .GetByTickers(symbols)
            .Select(span => new
            {
                span.Ticker,
                span.Cik,
                span.LastObservedOn,
            })
            .ToListAsync(cancellationToken);
        return spans
            .GroupBy(span => span.Ticker, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var latest = group.Max(span => span.LastObservedOn);
                    return group
                        .Where(span => span.LastObservedOn == latest)
                        .Select(span => span.Cik)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                },
                StringComparer.Ordinal
            );
    }

    // A withdrawn row may be the newest of several statements: the issuer's older filings that state the symbol
    // skipped it while the newer row stood. Sending them back through the worker lets the newest remaining
    // statement take the row, so a replay settles the same rows whichever filing it reads first.
    private static async Task RearmOtherStatements(
        IServiceScope scope,
        Document document,
        List<string> symbols,
        CancellationToken cancellationToken
    )
    {
        if (symbols.Count == 0)
            return;
        var statements = scope
            .ServiceProvider.GetRequiredService<EquityIssuerTickerEvidenceRepository>()
            .GetByTickers(symbols)
            .Where(evidence =>
                evidence.EquityIssuerId == document.EquityIssuerId
                && evidence.SourceDocumentId != document.Id
            );
        var sourceIds = await statements
            .Select(evidence => evidence.SourceDocumentId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (sourceIds.Count == 0)
            return;
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await SendBack(
            new DocumentRepository(dbContext)
                .GetLiveDocuments()
                .Where(other =>
                    sourceIds.Contains(other.Id)
                    && statements.Any(evidence => evidence.SourceDocumentId == other.Id)
                ),
            cancellationToken
        );
    }

    /// <summary>
    /// Records what a 10-Q/10-K cover states about its own registrant: the SEC file number and the
    /// shell-company flag, read only from the unqualified context of a CIK that files for the
    /// issuer. Those are the reports whose cover carries the shell-company check box; a filing that
    /// states neither value, and does not settle which registrant the issuer is, leaves no row. Each
    /// filing keeps its own row, so a newer report never erases what an older one said and readers
    /// choose the newest statement as of their date.
    /// </summary>
    internal async Task PersistRegistrantCover(
        Document document,
        List<ParsedRegistrantCover> covers,
        CancellationToken cancellationToken,
        RegistrantClaim registrant = null,
        FilingRegistrants filingRegistrants = null
    )
    {
        if (!DomesticPeriodicForms.Contains(document.DocumentType))
            return;
        var own = covers.Where(cover => FilesForIssuer(cover.Cik, document.Issuer)).ToList();
        // Two of the issuer's own CIKs stating different values leave that value unknown.
        var fileNumbers = own.Select(cover => cover.FileNumber)
            .Where(number => number != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var shellFlags = own.Select(cover => cover.IsShellCompany)
            .Where(flag => flag != null)
            .Distinct()
            .ToList();
        // An identifier is never truncated: a cut file number could name another registration.
        var fileNumber =
            fileNumbers.Count == 1 && fileNumbers[0].Length <= FileNumberMaxLength
                ? fileNumbers[0]
                : null;
        var isShellCompany = shellFlags.Count == 1 ? shellFlags[0] : null;
        var hasOtherRegistrant =
            filingRegistrants?.FilerCik != null
            && filingRegistrants.Members.Any(member =>
                member.FileNumbers.Count > 0
                || member.Ciks.Any(cik => cik != filingRegistrants.FilerCik)
            );
        if (
            fileNumber == null
            && isShellCompany == null
            && registrant == null
            && !hasOtherRegistrant
        )
            return;

        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IssuerCoverStatementRepository>();
        if (hasOtherRegistrant)
            await repository.RecordCombinedStatementEvidence(document.Id, cancellationToken);
        await repository.Upsert(
            new IssuerCoverStatement
            {
                EquityIssuerId = document.EquityIssuerId,
                DocumentId = document.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                FileNumber = fileNumber,
                IsShellCompany = isShellCompany,
                RegistrantRole = registrant?.Role ?? FilingRegistrantRole.NotEvaluated,
                RegistrantMember = registrant?.Member,
            },
            cancellationToken
        );
        if (registrant != null)
            await _coRegistrants.Record(document, registrant, cancellationToken);
    }

    /// <summary>
    /// Records a Form 8-K / 8-K/A cover-page registrant rename for a CIK that files for this
    /// issuer: unambiguous displayed registrant name paired with a different tagged former name.
    /// Re-extraction of an 8-K that no longer qualifies removes any stale row for that document.
    /// </summary>
    internal async Task PersistCoverNameChange(
        Document document,
        List<ParsedCoverNameChange> changes,
        CancellationToken cancellationToken
    )
    {
        if (
            document.DocumentType != DocumentType.EightK
            && document.DocumentType != DocumentType.EightKa
        )
            return;

        var own = (changes ?? [])
            .Where(change => FilesForIssuer(change.Cik, document.Issuer))
            .ToList();
        var registrantByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var formerByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var eventDates = new HashSet<DateOnly>();
        foreach (var change in own)
        {
            var registrantKey = CompanyNameCasing.ComparisonKey(change.RegistrantName);
            var formerKey = CompanyNameCasing.ComparisonKey(change.FormerName);
            if (registrantKey.Length == 0 || formerKey.Length == 0)
                continue;
            registrantByKey.TryAdd(registrantKey, change.RegistrantName);
            formerByKey.TryAdd(formerKey, change.FormerName);
            if (change.EventDate is { } date)
                eventDates.Add(date);
        }

        if (
            registrantByKey.Count != 1
            || formerByKey.Count != 1
            || registrantByKey.Keys.Single() == formerByKey.Keys.Single()
        )
        {
            // Only remove a stale row on re-reads; fresh documents without a rename avoid opening a scope.
            if (document.XbrlFactsVersion > 0)
            {
                using var cleanupScope = _scopeFactory.CreateScope();
                var cleanupRepo =
                    cleanupScope.ServiceProvider.GetService<IssuerCoverNameChangeRepository>();
                if (cleanupRepo != null)
                    await cleanupRepo.DeleteByDocumentId(document.Id, cancellationToken);
            }
            return;
        }

        var eventDate =
            eventDates.Count == 1 && eventDates.Single() <= document.ReportingDate
                ? eventDates.Single()
            : document.StatedReportingForDate is { } reported && reported <= document.ReportingDate
                ? reported
            : document.ReportingDate;

        using var scope = _scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<IssuerCoverNameChangeRepository>();
        await repository.Upsert(
            new IssuerCoverNameChange
            {
                EquityIssuerId = document.EquityIssuerId,
                DocumentId = document.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                EventDate = eventDate,
                RegistrantName = registrantByKey
                    .Values.Single()
                    .TruncateToFit(IssuerCoverNameChange.NameMaxLength),
                FormerName = formerByKey
                    .Values.Single()
                    .TruncateToFit(IssuerCoverNameChange.NameMaxLength),
            },
            cancellationToken
        );
    }

    /// <summary>
    /// A filed <c>dei:TradingSymbol</c> normalized for matching: uppercased with
    /// class separators removed, because filings write "BRK.B" where ticker
    /// feeds use "BRK-B". Placeholders filers type when a security has no
    /// symbol ("N/A", "None") and over-length values resolve to null — checked
    /// before separator stripping so the "N/A" placeholder can never collide
    /// with a genuine ticker "NA".
    /// </summary>
    internal static string NormalizeTradingSymbol(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return null;

        var trimmed = symbol.Trim();
        if (
            trimmed.Equals("n/a", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("not applicable", StringComparison.OrdinalIgnoreCase)
        )
            return null;

        return TickerNormalizer.NormalizeIdentity(trimmed);
    }

    /// <summary>
    /// When a stored row holding the same value as the incoming fact takes the incoming fact's
    /// precision. In SQL a comparison with a missing precision is unknown, so the missing case is
    /// named on its own.
    /// </summary>
    private static readonly Expression<
        Func<FinancialFact, FinancialFact, bool>
    > SameValueTakesPrecision = (existing, incoming) =>
        existing.Value == incoming.Value
        && (existing.Decimals == null || existing.Decimals != incoming.Decimals);

    private static readonly Func<FinancialFact, FinancialFact, bool> SameValueTakesPrecisionCheck =
        SameValueTakesPrecision.Compile();

    /// <summary>
    /// Gives a covered filing's precision to the consolidated standard rows already stored under
    /// its accession with the same natural key and value. Only stored rows are loaded and updated,
    /// so a total with no stored row stays absent; nothing but the precision changes.
    /// </summary>
    private async Task TakeCoveredTotalsPrecision(
        Document document,
        List<PersistableXbrlFact> totals,
        CancellationToken cancellationToken
    )
    {
        if (totals.Count == 0)
            return;
        var reported = totals.ToDictionary(c =>
            (c.Taxonomy, c.Tag, c.Fact.Unit, c.Fact.PeriodStart, c.Fact.PeriodEnd)
        );
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var totalsOfFiling = dbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == document.EquityIssuerId
                && f.AccessionNumber == document.AccessionNumber
                && f.DimensionsKey == ""
                && f.FinancialConcept.Taxonomy != FactTaxonomy.Custom
            )
            .Select(f => new
            {
                Row = f,
                f.FinancialConcept.Taxonomy,
                f.FinancialConcept.Tag,
                f.DocumentId,
            });
        // As in HasCompanyFactsCoverage: the importer links its rows to the stored document, so the
        // DocumentId index answers the common case; issuer and accession alone fit no index, so that
        // probe runs only for rows imported before the document was stored.
        var stored = await totalsOfFiling
            .Where(f => f.DocumentId == document.Id)
            .ToListAsync(cancellationToken);
        if (stored.Count == 0)
            stored = await totalsOfFiling.ToListAsync(cancellationToken);
        var matches = stored
            .Select(s =>
                (
                    s.Row,
                    Incoming: reported.GetValueOrDefault(
                        (s.Taxonomy, s.Tag, s.Row.Unit, s.Row.PeriodStart, s.Row.PeriodEnd)
                    )
                )
            )
            .Where(m =>
                m.Incoming != null
                && SameValueTakesPrecisionCheck(
                    m.Row,
                    new FinancialFact
                    {
                        Value = m.Incoming.Fact.Value,
                        Decimals = m.Incoming.Fact.Decimals,
                    }
                )
            )
            .ToList();
        foreach (var (row, incoming) in matches)
            row.Decimals = incoming.Fact.Decimals;
        if (matches.Count > 0)
            await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task FlushFacts(
        List<FinancialFact> items,
        bool fillOnly,
        bool esef,
        CancellationToken cancellationToken,
        bool refreshFiscalIdentity = true,
        bool keepsCompanyFactsLabels = false,
        bool archived = false
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        var upsert = dbContext
            .Set<FinancialFact>()
            .UpsertRange(items)
            .On(FinancialFactStorage.ConflictKey);
        if (esef)
        {
            await FinancialFactStorage.PublishEsef(
                upsert,
                fillOnly,
                refreshFiscalIdentity,
                refreshStructuredRows: true,
                cancellationToken
            );
            return;
        }
        if (archived)
        {
            // The accession's other rows are Company Facts' or a live copy's, labels included. Unlinked rows compare
            // as unknown in SQL and so stay as they are too.
            await upsert
                .WhenMatched(
                    (existing, incoming) =>
                        new FinancialFact
                        {
                            FiscalYear = incoming.FiscalYear,
                            FiscalPeriod = incoming.FiscalPeriod,
                            Value = incoming.Value,
                            Decimals = incoming.Decimals,
                            FiledDate = incoming.FiledDate,
                        }
                )
                .UpdateIf((existing, incoming) => existing.DocumentId == incoming.DocumentId)
                .RunAsync(cancellationToken);
            return;
        }
        if (fillOnly && !refreshFiscalIdentity)
        {
            // Calendar fallback must not replace fiscal labels supplied by the SEC. A stored row
            // holding the same value under this accession is this very fact, so it takes the
            // filing's precision; a row with another value is left exactly as it is.
            await upsert
                .WhenMatched(
                    (existing, incoming) => new FinancialFact { Decimals = incoming.Decimals }
                )
                .UpdateIf(SameValueTakesPrecision)
                .RunAsync();
            return;
        }
        if (fillOnly && keepsCompanyFactsLabels)
        {
            // As below, but only a row this lane stored follows the resolver.
            await upsert
                .WhenMatched(
                    (existing, incoming) =>
                        new FinancialFact
                        {
                            FiscalYear =
                                existing.Source == FinancialFactSource.CompanyFacts
                                    ? existing.FiscalYear
                                    : incoming.FiscalYear,
                            FiscalPeriod =
                                existing.Source == FinancialFactSource.CompanyFacts
                                    ? existing.FiscalPeriod
                                    : incoming.FiscalPeriod,
                            Decimals =
                                existing.Value == incoming.Value
                                    ? incoming.Decimals
                                    : existing.Decimals,
                        }
                )
                .RunAsync();
            return;
        }
        if (fillOnly)
        {
            // Preserve authoritative values and provenance; fiscal labels are derived
            // from the same natural-key dates and must follow the current resolver.
            await upsert
                .WhenMatched(
                    (existing, incoming) =>
                        new FinancialFact
                        {
                            FiscalYear = incoming.FiscalYear,
                            FiscalPeriod = incoming.FiscalPeriod,
                            // Only the same reported value takes the filing's precision.
                            Decimals =
                                existing.Value == incoming.Value
                                    ? incoming.Decimals
                                    : existing.Decimals,
                        }
                )
                .RunAsync();
            return;
        }
        await upsert
            .WhenMatched(
                (existing, incoming) =>
                    new FinancialFact
                    {
                        FiscalYear = incoming.FiscalYear,
                        FiscalPeriod = incoming.FiscalPeriod,
                        Value = incoming.Value,
                        // The precision travels with the value it describes.
                        Decimals = incoming.Decimals,
                        FiledDate = incoming.FiledDate,
                        DocumentId = incoming.DocumentId,
                    }
            )
            .RunAsync();
    }

    /// <summary>
    /// Stores each dimension combination the document's facts carry once, under the key those
    /// facts hold in <see cref="FinancialFact.DimensionsKey"/>. A set is immutable for its key,
    /// so one already stored is left untouched.
    /// </summary>
    private async Task PersistDimensionSets(
        Dictionary<string, List<ParsedXbrlDimension>> dimensionsByKey,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await new FinancialDimensionSetWriter(
            new FinancialDimensionSetRepository(dbContext)
        ).AddMissing(dimensionsByKey, cancellationToken);
    }

    // Mirrors FinancialFactsImportService.TryMapTaxonomy (kept private there;
    // its arms are reflection-pinned by tests). XBRL prefixes use the same
    // wire spelling as the Company Facts API's top-level keys.
    private static bool TryMapTaxonomy(string prefix, out FactTaxonomy taxonomy)
    {
        switch (prefix?.ToLowerInvariant())
        {
            case "us-gaap":
                taxonomy = FactTaxonomy.UsGaap;
                return true;
            case "dei":
                taxonomy = FactTaxonomy.Dei;
                return true;
            case "ifrs-full":
                taxonomy = FactTaxonomy.IfrsFull;
                return true;
            case "srt":
                taxonomy = FactTaxonomy.Srt;
                return true;
            case "invest":
                taxonomy = FactTaxonomy.Invest;
                return true;
            default:
                taxonomy = default;
                return false;
        }
    }

    /// <summary>
    /// A parsed fact admitted for persistence, with its resolved taxonomy, its
    /// storage tag (the raw tag for standard concepts, <c>prefix:Tag</c> for
    /// filer-extension ones) and canonical dimensions key.
    /// </summary>
    internal sealed class PersistableXbrlFact
    {
        public ParsedXbrlFact Fact { get; init; }
        public FactTaxonomy Taxonomy { get; init; }
        public string Tag { get; init; }
        public string DimensionsKey { get; init; }
    }
}
