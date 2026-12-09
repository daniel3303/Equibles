using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// One exempt-offering dataset the <see cref="MarketWideOfferingWalker"/> fills from EDGAR's daily
/// index across every filer: which index rows it reads, which accessions it already holds, how it
/// reads one notice, and how it links stored notices to issuers held since.
/// </summary>
public abstract class MarketWideOfferingLane
{
    // Linking scans stored notices by filer CIK; a bounded IN list keeps each statement cheap.
    private const int LinkBatchSize = 1000;

    protected MarketWideOfferingLane(
        ISecEdgarClient edgarClient,
        EquiblesFinancialDbContext dbContext,
        ILogger logger
    )
    {
        EdgarClient = edgarClient;
        DbContext = dbContext;
        Logger = logger;
    }

    protected ISecEdgarClient EdgarClient { get; }

    protected EquiblesFinancialDbContext DbContext { get; }

    protected ILogger Logger { get; }

    /// <summary>Prefix of the lane's persisted cursors; changing it restarts the walk.</summary>
    public abstract string Name { get; }

    /// <summary>The first day EDGAR accepted the lane's forms electronically; the backfill stops there.</summary>
    public abstract DateOnly HistoryStart { get; }

    /// <summary>Daily-index form prefixes to fetch; <see cref="Reads"/> then keeps only exact forms.</summary>
    public abstract IReadOnlyCollection<string> IndexPrefixes { get; }

    public abstract bool Reads(DocumentType form);

    /// <summary>The accessions among <paramref name="accessionNumbers"/> this lane need not read again.</summary>
    public abstract Task<HashSet<string>> CompleteAccessions(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads one submission, given every daily-index row EDGAR lists it under (one per filer), and
    /// stores it linked to a held issuer when one of its filer CIKs is held.
    /// </summary>
    public abstract Task<OfferingReadStatus> Read(
        IReadOnlyList<EdgarDailyIndexEntry> rows,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads up to <paramref name="budget"/> stored notices an earlier reader left without what the
    /// chain needs, newest first; the walker runs it before history. A lane that stores every notice
    /// complete has nothing to read.
    /// </summary>
    public virtual Task<StoredNoticeCompletion> CompleteStored(
        int budget,
        CancellationToken cancellationToken
    ) => Task.FromResult(StoredNoticeCompletion.None);

    /// <summary>Links stored notices without an issuer whose filer CIK a held issuer now files under.</summary>
    public async Task<int> LinkHeldIssuers(HeldIssuerCiks held, CancellationToken cancellationToken)
    {
        var linked = 0;
        foreach (
            var batch in held.CanonicalCiks.Select(cik => cik.PadLeft(10, '0')).Chunk(LinkBatchSize)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            linked += await LinkBatch(batch, held, cancellationToken);
            DbContext.ChangeTracker.Clear();
        }

        return linked;
    }

    /// <summary>Links the unattributed notices filed under <paramref name="paddedCiks"/>; returns how many.</summary>
    protected abstract Task<int> LinkBatch(
        IReadOnlyCollection<string> paddedCiks,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Saves the staged notice. A unique violation means the issuer feed or a concurrent cycle
    /// stored the accession first, which completes it just the same.
    /// </summary>
    protected async Task<OfferingReadStatus> SaveStaged(CancellationToken cancellationToken)
    {
        try
        {
            await DbContext.SaveChangesAsync(cancellationToken);
            return OfferingReadStatus.Stored;
        }
        catch (DbUpdateException exception)
            when (exception.InnerException
                    is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
            )
        {
            return OfferingReadStatus.AlreadyStored;
        }
        finally
        {
            DbContext.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// One file of a submission, or the status that ends the read: <see cref="OfferingReadStatus.Unreadable"/>
    /// when EDGAR says it has no such file, <see cref="OfferingReadStatus.Outage"/> when it cannot answer.
    /// </summary>
    protected async Task<(byte[] Bytes, OfferingReadStatus? Failure)> FetchFile(
        string cik,
        string accessionNumber,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var bytes = await EdgarClient.GetDocumentFileBytes(
                cik,
                accessionNumber,
                fileName,
                cancellationToken
            );
            return bytes == null || bytes.Length == 0
                ? (null, OfferingReadStatus.Unreadable)
                : (bytes, null);
        }
        catch (HttpRequestException exception) when (!IsOutage(exception))
        {
            Logger.LogInformation(
                "EDGAR refused {File} of {Accession} ({Status})",
                fileName,
                accessionNumber,
                exception.StatusCode
            );
            return (null, OfferingReadStatus.Unreadable);
        }
        catch (Exception exception)
            when (exception is HttpRequestException
                || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested
            )
        {
            Logger.LogWarning(
                exception,
                "EDGAR could not serve {File} of {Accession}",
                fileName,
                accessionNumber
            );
            return (null, OfferingReadStatus.Outage);
        }
    }

    /// <summary>The <c>edgarSubmission</c> root of an XML document, or null when it never parses.</summary>
    protected XElement ParseXml(byte[] bytes, string accessionNumber)
    {
        try
        {
            var text = Encoding.UTF8.GetString(bytes);
            var root = XDocument.Parse(EdgarXmlSubmissionParser.SanitizeXml(text)).Root;
            return root?.Name.LocalName == "edgarSubmission" ? root : null;
        }
        catch (XmlException exception)
        {
            Logger.LogWarning(exception, "Malformed XML in {Accession}", accessionNumber);
            return null;
        }
    }

    /// <summary>
    /// The issuer a notice belongs to: its primary filer when held, else the first held filer
    /// among the rows EDGAR lists the submission under.
    /// </summary>
    internal static Guid? ResolveIssuer(
        HeldIssuerCiks held,
        string primaryCik,
        IEnumerable<string> otherCiks
    ) =>
        held.Resolve(primaryCik)
        ?? otherCiks.Select(held.Resolve).FirstOrDefault(issuerId => issuerId != null);

    // A missing status, a server error, a throttle or a 403 (SEC's rate-limit answer) is an outage.
    internal static bool IsOutage(HttpRequestException exception) =>
        exception.StatusCode
            is null
                or >= HttpStatusCode.InternalServerError
                or HttpStatusCode.TooManyRequests
                or HttpStatusCode.Forbidden;
}
