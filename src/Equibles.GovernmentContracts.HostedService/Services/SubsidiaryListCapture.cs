using System.Security.Cryptography;
using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.GovernmentContracts.Data.Models;
using Equibles.GovernmentContracts.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// Reads the subsidiary list of each listed company SAM names as a subaward party's owner: the
/// Exhibit 21 of its newest 10-K, or the Exhibit 8 of its newest 20-F. The list's text is kept on
/// the filing's own exhibit row, and <see cref="GovernmentSubcontractOwnerList"/> records which
/// report was looked at, so a report without a list is not asked for again.
/// </summary>
[Service]
public class SubsidiaryListCapture
{
    // A list older than this no longer shows who the company owns.
    internal const int ListAgeMonths = 18;

    // Owners read in one cycle; each costs one to two SEC requests.
    internal const int OwnersPerCycle = 25;

    // A report whose list could not be read is tried again after this long.
    internal const int FailedRetryDays = 7;

    private const int MaxListCharacters = 2_000_000;
    private const string SecFilesBaseUrl = "https://www.sec.gov";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecEdgarClient _secClient;

    public SubsidiaryListCapture(IServiceScopeFactory scopeFactory, ISecEdgarClient secClient)
    {
        _scopeFactory = scopeFactory;
        _secClient = secClient;
    }

    /// <summary>The lists in use, by company: each from a report filed within <see cref="ListAgeMonths"/>.</summary>
    public virtual async Task<Dictionary<Guid, SubsidiaryList>> Load(
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var lists =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractOwnerListRepository>();
        var artifacts = scope.ServiceProvider.GetRequiredService<SecFilingArtifactRepository>();
        var since = DateOnly.FromDateTime(now).AddMonths(-ListAgeMonths);
        // The filter leaves no row without a list or its date.
        var current = (
            await lists
                .GetAll()
                .AsNoTracking()
                .Where(list => list.ListArtifactId != null && list.ListFiledOn >= since)
                .ToListAsync(cancellationToken)
        )
            .Select(list =>
                (
                    list.EquityIssuerId,
                    ArtifactId: list.ListArtifactId.GetValueOrDefault(),
                    FiledOn: list.ListFiledOn.GetValueOrDefault()
                )
            )
            .ToList();
        var ids = current.Select(list => list.ArtifactId).ToList();
        var texts = await artifacts
            .GetAll()
            .AsNoTracking()
            .Where(artifact => ids.Contains(artifact.Id) && artifact.Content != null)
            .Select(artifact => new { artifact.Id, artifact.Content })
            .ToDictionaryAsync(
                artifact => artifact.Id,
                artifact => artifact.Content,
                cancellationToken
            );
        return current
            .Where(list => texts.ContainsKey(list.ArtifactId))
            .ToDictionary(
                list => list.EquityIssuerId,
                list => new SubsidiaryList(texts[list.ArtifactId], list.FiledOn)
            );
    }

    /// <summary>
    /// The owners whose newest annual report has not been looked at, each with that report:
    /// owners never looked at first, then the one looked at longest ago.
    /// </summary>
    public async Task<List<(Guid IssuerId, Guid DocumentId)>> Due(
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var parties =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractPartyRepository>();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var lists =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractOwnerListRepository>();

        var owners = parties
            .GetAll()
            .Where(party =>
                party.EquityIssuerId != null
                && (
                    party.Match == GovernmentSubcontractPartyMatch.Parent
                    || party.Match == GovernmentSubcontractPartyMatch.ListedSubsidiary
                )
            )
            .Select(party => party.EquityIssuerId)
            .Distinct();
        var since = DateOnly.FromDateTime(now).AddMonths(-ListAgeMonths);
        // An amendment (10-K/A) often carries no list; only the original report is the year's.
        var reports = await documents
            .GetAll()
            .Where(document =>
                owners.Contains((Guid?)document.EquityIssuerId)
                && (
                    document.DocumentType == DocumentType.TenK
                    || document.DocumentType == DocumentType.TwentyF
                )
                && document.ReportingDate >= since
                && document.AccessionNumber != null
            )
            .Select(document => new
            {
                document.EquityIssuerId,
                document.Id,
                document.ReportingDate,
            })
            .ToListAsync(cancellationToken);
        var checks = await lists
            .GetAll()
            .AsNoTracking()
            .ToDictionaryAsync(list => list.EquityIssuerId, cancellationToken);

        return reports
            .GroupBy(report => report.EquityIssuerId)
            .Select(group =>
                group
                    .OrderByDescending(report => report.ReportingDate)
                    .ThenBy(report => report.Id)
                    .First()
            )
            .Select(newest => new
            {
                newest,
                Check = checks.GetValueOrDefault(newest.EquityIssuerId),
            })
            .Where(candidate =>
                candidate.Check == null
                || (
                    candidate.Check.CheckedDocumentId != candidate.newest.Id
                    && (
                        candidate.Check.FailedAt == null
                        || candidate.Check.FailedAt < now.AddDays(-FailedRetryDays)
                    )
                )
            )
            .OrderBy(candidate => candidate.Check != null)
            .ThenBy(candidate => candidate.Check?.CheckedAt)
            .ThenBy(candidate => candidate.newest.EquityIssuerId)
            .Select(candidate => (candidate.newest.EquityIssuerId, candidate.newest.Id))
            .ToList();
    }

    /// <summary>
    /// Reads the list of one owner's annual report and records that the report was looked at.
    /// Returns the list, or null when the report carries none (the list in use, if any, is kept
    /// until it ages out). A failure to read throws and records nothing but the failure time.
    /// </summary>
    public async Task<SubsidiaryList> Capture(
        Guid issuerId,
        Guid documentId,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var artifacts = scope.ServiceProvider.GetRequiredService<SecFilingArtifactRepository>();
        var lists =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractOwnerListRepository>();
        var document = await documents
            .GetAll()
            .Include(report => report.Issuer)
            .SingleAsync(report => report.Id == documentId, cancellationToken);
        var cik = document.Issuer.Cik;
        if (string.IsNullOrWhiteSpace(cik))
            throw new InvalidDataException(
                $"The company {issuerId} has no CIK to read its filings by."
            );
        var wanted = document.DocumentType == DocumentType.TwentyF ? "EX-8" : "EX-21";

        // Only the list's own row is written: another lane captures a filing's other exhibits
        // from the full submission and passes over any file that already has a row.
        var exhibit = (
            await artifacts.GetByDocument(document).ToListAsync(cancellationToken)
        ).FirstOrDefault(artifact => IsList(artifact.Type, wanted));
        if (exhibit == null)
        {
            var page = await _secClient.GetFilingIndexPage(
                cik,
                document.AccessionNumber,
                cancellationToken
            );
            if (page == null)
                throw new InvalidDataException(
                    $"EDGAR publishes no index page for {document.AccessionNumber}."
                );
            var entry = SecFilingIndexPage
                .Documents(page)
                .FirstOrDefault(listed => IsList(listed.Type, wanted));
            if (entry == null)
                return await Checked(lists, issuerId, document, null, now, cancellationToken);
            exhibit = new SecFilingArtifact
            {
                DocumentId = document.Id,
                FileName = entry.FileName.TruncateToFit(256),
                Type = entry.Type.TruncateToFit(64),
                Sequence = entry.Sequence.TruncateToFit(32),
                SequenceNumber = int.TryParse(entry.Sequence, out var sequence) ? sequence : null,
                Description = entry.Description.TruncateToFit(512),
                FilerCik = cik,
                SourceUrl = ArtifactUrl(cik, document.AccessionNumber, entry.FileName),
                CaptureStatus = SecFilingArtifactCaptureStatus.MetadataOnly,
                CapturedAt = now,
            };
            artifacts.Add(exhibit);
        }

        if (exhibit.Content == null)
        {
            var text = IsText(exhibit.FileName)
                ? await Read(
                    scope,
                    cik,
                    document.AccessionNumber,
                    exhibit.FileName,
                    cancellationToken
                )
                : null;
            if (text == null)
            {
                // A list filed as a PDF or an image states no name this lane can read.
                if (!IsText(exhibit.FileName))
                    exhibit.CaptureStatus = SecFilingArtifactCaptureStatus.BinaryNotParsed;
                return await Checked(lists, issuerId, document, null, now, cancellationToken);
            }
            exhibit.Content = text;
            exhibit.ContentLength = Encoding.UTF8.GetByteCount(text);
            exhibit.ContentSha256 = Convert
                .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
                .ToLowerInvariant();
            exhibit.CaptureStatus = SecFilingArtifactCaptureStatus.TextCaptured;
            exhibit.CapturedAt = now;
        }

        return await Checked(lists, issuerId, document, exhibit, now, cancellationToken);
    }

    /// <summary>Records a failed read, so the report waits <see cref="FailedRetryDays"/> before it is asked for again.</summary>
    public async Task RecordFailure(
        Guid issuerId,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var lists =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractOwnerListRepository>();
        var row = await lists
            .GetAll()
            .SingleOrDefaultAsync(list => list.EquityIssuerId == issuerId, cancellationToken);
        if (row == null)
        {
            row = new GovernmentSubcontractOwnerList { EquityIssuerId = issuerId, CheckedAt = now };
            lists.Add(row);
        }
        row.FailedAt = now;
        await lists.SaveChanges();
    }

    // One save for the exhibit and the record of the look, so neither is kept without the other.
    private static async Task<SubsidiaryList> Checked(
        GovernmentSubcontractOwnerListRepository lists,
        Guid issuerId,
        Document document,
        SecFilingArtifact exhibit,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var row = await lists
            .GetAll()
            .SingleOrDefaultAsync(list => list.EquityIssuerId == issuerId, cancellationToken);
        if (row == null)
        {
            row = new GovernmentSubcontractOwnerList { EquityIssuerId = issuerId };
            lists.Add(row);
        }
        row.CheckedDocumentId = document.Id;
        row.CheckedAt = now;
        row.FailedAt = null;
        if (exhibit != null)
        {
            row.ListArtifactId = exhibit.Id;
            row.ListFiledOn = document.ReportingDate;
        }
        await lists.SaveChanges();
        return exhibit == null ? null : new SubsidiaryList(exhibit.Content, document.ReportingDate);
    }

    private async Task<string> Read(
        IServiceScope scope,
        string cik,
        string accessionNumber,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        var bytes = await _secClient.GetDocumentFileBytes(
            cik,
            accessionNumber,
            fileName,
            cancellationToken
        );
        if (bytes.Length == 0)
            throw new InvalidDataException(
                $"EDGAR serves no file {fileName} in {accessionNumber}."
            );
        var raw = Decode(bytes);
        var text = fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? raw
            : scope
                .ServiceProvider.GetRequiredService<ISecDocumentHtmlToMarkdownConverter>()
                .Convert(
                    scope
                        .ServiceProvider.GetRequiredService<ISecDocumentHtmlNormalizer>()
                        .NormalizeFragment(raw)
                );
        return string.IsNullOrWhiteSpace(text) || text.Length > MaxListCharacters ? null : text;
    }

    // Filings are mostly ASCII; one that is not valid UTF-8 was written in Windows Latin.
    private static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    internal static bool IsList(string type, string wanted)
    {
        var bare = type?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return bare != null
            && (
                bare.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                || bare.StartsWith(wanted + ".", StringComparison.OrdinalIgnoreCase)
            );
    }

    private static bool IsText(string fileName) =>
        fileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    private static string ArtifactUrl(string cik, string accessionNumber, string fileName) =>
        $"{SecFilesBaseUrl}/Archives/edgar/data/{cik.TrimStart('0')}/{accessionNumber.Replace("-", string.Empty)}/{fileName}";
}
