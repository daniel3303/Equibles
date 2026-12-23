using System.Data;
using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.Sec.HostedService.Services;

internal sealed class SecArchiveDocumentStore(
    EquityIssuerRepository issuers,
    DocumentRepository documents,
    SecArchiveDocumentRepository archive,
    SecSubmissionPartyRepository parties,
    DocumentPersistenceService persistence,
    FileStorageRouter media,
    ISecDocumentHtmlNormalizer normalizer,
    ISecDocumentHtmlToMarkdownConverter converter,
    XbrlEnvelopeCaptureService xbrl,
    IOptions<AsFiledHtmlCaptureOptions> asFiled,
    ILogger<SecArchiveDocumentStore> logger
)
{
    internal async Task<IReadOnlySet<string>> FindStored(
        IEnumerable<SecArchiveListingEntry> entries,
        IReadOnlySet<string> selectedCiks,
        CancellationToken token
    ) =>
        (await FindHeld(entries, selectedCiks, null, token)).Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The accessions whose content is held. <paramref name="selection"/>, when given, also judges
    /// each one's stored item codes the way it judged the listing's.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, SecArchiveHeldFiling>> FindHeld(
        IEnumerable<SecArchiveListingEntry> entries,
        IReadOnlySet<string> selectedCiks,
        SecArchiveSelection selection,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var candidates = await ResolveIssuers(selectedCiks, token);
        var verified = new Dictionary<string, SecArchiveHeldFiling>(StringComparer.Ordinal);
        foreach (var batch in entries.Chunk(128))
        {
            var matches = await FindDocuments(batch, candidates, token);
            foreach (var (accession, document) in matches)
            {
                token.ThrowIfCancellationRequested();
                var agrees =
                    selection == null
                    || selection.Matches(
                        new(
                            accession,
                            document.Date,
                            null,
                            document.Type.DisplayName,
                            null,
                            null,
                            document.Items,
                            null,
                            null
                        )
                    ) == SecArchiveMatch.Selected;
                // Of two copies the one a filtered reader can see is the one that counts.
                if (verified.TryGetValue(accession, out var known) && (known.ItemsAgree || !agrees))
                    continue;
                if (await HasContent(document, token))
                    verified[accession] = new(document.IsChunked, agrees);
            }
        }

        return verified;
    }

    /// <summary>
    /// The accessions whose recorded header names a selected CIK of the listing, never as a filer.
    /// </summary>
    internal async Task<IReadOnlySet<string>> FindAssociated(
        IEnumerable<SecArchiveListingEntry> entries,
        IReadOnlySet<string> selectedCiks,
        CancellationToken token
    )
    {
        var associated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in entries.Chunk(128))
        {
            var keyed = batch
                .SelectMany(entry =>
                    GetFilingKey(entry) is { } key ? new[] { (Entry: entry, Key: key) } : []
                )
                .ToArray();
            if (keyed.Length == 0)
                continue;
            var evidence = (
                await parties
                    .GetByAccessions(keyed.Select(row => row.Key.Accession).ToArray())
                    .AsNoTracking()
                    .Select(party => new
                    {
                        party.AccessionNumber,
                        party.Role,
                        party.Cik,
                        party.FilingDate,
                        party.Form,
                    })
                    .ToListAsync(token)
            ).ToLookup(party => party.AccessionNumber, StringComparer.Ordinal);

            bool IsAssociated(SecArchiveListingEntry entry, FilingKey key)
            {
                var ciks = Locators(entry)
                    .Select(SecArchiveStorage.CanonicalFilerCik)
                    .Where(cik => cik != null && selectedCiks.Contains(cik))
                    .ToHashSet(StringComparer.Ordinal);
                var roles = evidence[key.Accession]
                    .Where(party =>
                        ciks.Contains(party.Cik)
                        && party.FilingDate == key.Date
                        && party.Form == entry.Filing.Form
                    )
                    .Select(party => party.Role)
                    .ToArray();
                return roles.Length > 0 && !roles.Contains(SecSubmissionPartyRole.Filer);
            }

            associated.UnionWith(
                keyed
                    .Where(row => IsAssociated(row.Entry, row.Key))
                    .Select(row => row.Key.Accession)
            );
        }
        return associated;
    }

    /// <summary>
    /// <paramref name="recordParties"/> keeps the header's roles as evidence, which is what tells
    /// a filing known by association from a header that names nobody selected.
    /// </summary>
    internal async Task<SecArchiveStoreResult> Store(
        SecArchiveListingEntry entry,
        ReadOnlyMemory<byte> bytes,
        IReadOnlySet<string> selectedCiks,
        CancellationToken token,
        bool recordParties = false
    )
    {
        if (GetFilingKey(entry) is not FilingKey key)
            return new(SecArchiveStoreOutcome.InvalidContent);

        var (type, date, accession) = key;
        var submission = Encoding.UTF8.GetString(bytes.Span).TrimStart('\uFEFF');
        var header = SecSubmissionFilers.Parse(submission);
        var evidenced = recordParties && header.FilingDate == date && header.Parties.Count > 0;
        if (evidenced)
            await RecordParties(entry, date, accession, submission, header, token);

        var issuersByCik = await ResolveIssuers(selectedCiks, token);
        var filers = Locators(entry).Where(header.ListsFiler).ToArray();
        var issuer = filers
            .Select(SecArchiveStorage.CanonicalFilerCik)
            .OfType<string>()
            .Select(issuersByCik.GetValueOrDefault)
            .FirstOrDefault(candidate => candidate != null);
        var dateMatches = header.FilingDate == null || header.FilingDate == date;
        var markdown = issuer != null && dateMatches ? Normalize(submission, accession) : null;
        if (string.IsNullOrWhiteSpace(markdown))
        {
            // A selected owner may have committed while this locator's body was in flight.
            var held = await FindDocuments([entry], issuersByCik, token);
            if (await AnyRetainedContent(held, token))
                return new(SecArchiveStoreOutcome.AlreadyHeld);
            if (!dateMatches || issuer != null)
                return new(SecArchiveStoreOutcome.InvalidContent);
            if (filers.Length > 0)
                return new(SecArchiveStoreOutcome.UnresolvedIssuer);
            var named = header.Parties.Select(party => party.Cik).ToHashSet(StringComparer.Ordinal);
            return new(
                evidenced
                && Locators(entry)
                    .Select(SecArchiveStorage.CanonicalFilerCik)
                    .Any(cik => cik != null && selectedCiks.Contains(cik) && named.Contains(cik))
                    ? SecArchiveStoreOutcome.AssociationOnly
                    : SecArchiveStoreOutcome.InvalidContent
            );
        }

        var filing = ToFilingData(entry, date, accession);
        if (filing.ReportDate == DateOnly.MinValue && FundReportCoverPeriod.AppliesTo(type))
        {
            filing.ReportDate =
                FundReportCoverPeriod.Read(markdown, filing.FilingDate) ?? DateOnly.MinValue;
        }

        var cik = CikNormalizer.Canonicalize(issuer.Cik);
        var content = Encoding.UTF8.GetBytes(markdown);
        var capturedXbrl = xbrl.Capture(submission, filing);
        var capturedHtml = CaptureHtml(submission, filing, type);
        var acceptedAt = SecSubmissionHeader.AcceptedAt(submission);

        // Media may be in an object store. Prepare its blobs and track the new graph before
        // locking; only SaveChanges publishes the rows, after the ownership check.
        var document = await persistence.AddDocument(
            issuer,
            content,
            FormattableString.Invariant(
                $"{cik}_{type.DisplayName}_{filing.FilingDate:yyyy-MM-dd}.txt"
            ),
            type,
            filing.FilingDate,
            filing.ReportDate,
            filing.DocumentUrl,
            accession,
            filing.Items,
            capturedXbrl,
            capturedHtml,
            XbrlCaptureStatus.NotChecked,
            acceptedAt,
            asFiledPdf: null,
            token
        );

        await using var tx = await archive.CreateTransaction(IsolationLevel.ReadCommitted, token);
        if (documents.SupportsSecAccessionLock)
            await documents.LockSecAccession(accession, token);
        var matches = await FindDocuments([entry], issuersByCik, token);
        if (matches.Count > 0)
        {
            // File-backed verification can reach the object store. The read-only transaction
            // has finished settling ownership and need not hold up an overlapping live save.
            archive.ClearChangeTracker();
            await tx.RollbackAsync(token);
            return new(
                await AnyRetainedContent(matches, token)
                    ? SecArchiveStoreOutcome.AlreadyHeld
                    : SecArchiveStoreOutcome.HeldWithoutContent
            );
        }

        // A canonical accession can also appear under another issuer or have incomplete content.
        // Leave that identity for reconciliation instead of overwriting or reclassifying the row.
        var compact = accession.Replace("-", "");
        if (
            await documents
                .GetAll()
                .AnyAsync(
                    d =>
                        d.AccessionNumber == accession
                        || d.AccessionNumber == compact
                        || (
                            d.EquityIssuerId == issuer.Id
                            && (
                                d.AccessionNumber.Trim() == accession
                                || d.AccessionNumber.Trim() == compact
                            )
                        ),
                    token
                ) || await archive.GetAll().AnyAsync(a => a.AccessionNumber == accession, token)
        )
        {
            archive.ClearChangeTracker();
            return new(SecArchiveStoreOutcome.OwnershipConflict);
        }

        archive.Add(
            new SecArchiveDocument
            {
                Document = document,
                DocumentId = document.Id,
                AccessionNumber = accession,
                FilerCik = cik,
                Form = filing.Form,
                FilingDate = filing.FilingDate,
            }
        );
        await archive.SaveChanges(token);
        await tx.CommitAsync(token);
        return new(SecArchiveStoreOutcome.Stored, document.Id);
    }

    private async Task RecordParties(
        SecArchiveListingEntry entry,
        DateOnly date,
        string accession,
        string submission,
        SecSubmissionFilers header,
        CancellationToken token
    )
    {
        var digest = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(SecSubmissionFilers.HeaderOf(submission)))
        );
        await parties.Record(
            header
                .Parties.Select(party => new SecSubmissionParty
                {
                    AccessionNumber = accession,
                    Role = party.Role,
                    Cik = party.Cik,
                    BlockOrdinal = party.BlockOrdinal,
                    ConformedName = Shorten(party.ConformedName, 256),
                    FileNumber = Shorten(party.FileNumber, 32),
                    FilingDate = date,
                    Form = entry.Filing.Form,
                    HeaderSource = ToFilingData(entry, date, accession).DocumentUrl,
                    EvidenceDigest = digest,
                })
                .ToArray(),
            token
        );
    }

    private static string Shorten(string value, int length) =>
        value?.Length > length ? value[..length] : value;

    private string Normalize(string submission, string accession)
    {
        try
        {
            return converter.Convert(normalizer.Normalize(submission));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not normalize archive submission {Accession}", accession);
            return null;
        }
    }

    private AsFiledHtmlCaptureResult CaptureHtml(
        string submission,
        FilingData filing,
        DocumentType type
    )
    {
        if (!AsFiledHtmlCaptureService.AppliesTo(type))
            return null;

        try
        {
            return AsFiledHtmlCaptureService.CaptureInHand(submission, filing, asFiled.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Could not capture in-hand HTML for {Accession}",
                filing.AccessionNumber
            );
            return null;
        }
    }

    private async Task<Dictionary<string, EquityIssuer>> ResolveIssuers(
        IReadOnlySet<string> ciks,
        CancellationToken token
    )
    {
        var matches = new List<EquityIssuer>();
        var variantsByBatch = ciks.Chunk(128)
            .Select(batch =>
                batch
                    .SelectMany(cik =>
                        Enumerable
                            .Range(cik.Length, CikNormalizer.MaxLength - cik.Length + 1)
                            .Select(width => cik.PadLeft(width, '0'))
                    )
                    .ToArray()
            );
        foreach (var variants in variantsByBatch)
        {
            matches.AddRange(
                await issuers
                    .GetByCiks(variants)
                    .AsNoTracking()
                    .Select(i => new EquityIssuer { Id = i.Id, Cik = i.Cik })
                    .ToListAsync(token)
            );
        }

        return matches
            .GroupBy(i => CikNormalizer.Canonicalize(i.Cik), StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
    }

    private async Task<List<(string Accession, StoredDocument Document)>> FindDocuments(
        SecArchiveListingEntry[] entries,
        Dictionary<string, EquityIssuer> candidates,
        CancellationToken token
    )
    {
        var locatorsByFiling = entries
            .SelectMany(entry =>
                GetFilingKey(entry) is FilingKey key ? new[] { (Key: key, Entry: entry) } : []
            )
            .ToLookup(
                row => row.Key,
                row => Locators(row.Entry).Select(SecArchiveStorage.CanonicalFilerCik)
            );
        if (locatorsByFiling.Count == 0 || candidates.Count == 0)
            return [];

        var byId = candidates.ToDictionary(pair => pair.Value.Id, pair => pair.Key);
        var ids = byId.Keys.ToArray();
        var types = locatorsByFiling.Select(group => group.Key.Type).Distinct().ToArray();
        var dates = locatorsByFiling.Select(group => group.Key.Date).Distinct().ToArray();
        var accessions = locatorsByFiling
            .SelectMany(group =>
                new[] { group.Key.Accession, group.Key.Accession.Replace("-", "") }
            )
            .Distinct()
            .ToArray();

        var rows = await documents
            .GetAll()
            .AsNoTracking()
            .Where(d =>
                ids.Contains(d.EquityIssuerId)
                && types.Contains(d.DocumentType)
                && dates.Contains(d.ReportingDate)
                && (
                    accessions.Contains(d.AccessionNumber)
                    || accessions.Contains(d.AccessionNumber.Trim())
                    || (string.IsNullOrWhiteSpace(d.AccessionNumber) && d.SourceUrl != null)
                )
            )
            .LeftJoin(
                archive.GetAll().AsNoTracking(),
                d => d.Id,
                a => a.DocumentId,
                (d, a) =>
                    new StoredDocument(
                        d.EquityIssuerId,
                        d.DocumentType,
                        d.ReportingDate,
                        d.AccessionNumber,
                        d.SourceUrl,
                        d.Content == null
                            ? null
                            : new File
                            {
                                Id = d.Content.Id,
                                Size = d.Content.Size,
                                StorageProvider = d.Content.StorageProvider,
                                RelativePath = d.Content.RelativePath,
                                ContentHash = d.Content.ContentHash,
                            },
                        d.Content != null
                            && d.Content.StorageProvider == StorageProvider.Database
                            && d.Content.Size > 0
                            && d.Content.FileContent.Bytes.Length == d.Content.Size,
                        d.ChunkedAt != null,
                        d.Items,
                        a
                    )
            )
            .ToListAsync(token);

        var matches = new List<(string, StoredDocument)>();
        foreach (var row in rows)
        {
            var cik = byId[row.IssuerId];
            var accession = string.IsNullOrWhiteSpace(row.Accession)
                ? LegacySourceAccession(row.SourceUrl, cik)
                : SecEdgarClient.CanonicalArchiveAccession(row.Accession);
            var key = new FilingKey(row.Type, row.Date, accession);
            if (!locatorsByFiling.Contains(key))
                continue;

            // Only archive provenance can acknowledge an accession under a non-listing issuer.
            var matchesIssuer = row.Archive is { } held
                ? held.FilerCik == cik
                    && held.AccessionNumber == accession
                    && held.Form == row.Type.DisplayName
                    && held.FilingDate == row.Date
                : locatorsByFiling[key].Any(locators => locators.Contains(cik));
            if (matchesIssuer)
                matches.Add((accession, row));
        }

        return matches;
    }

    private async Task<bool> AnyRetainedContent(
        List<(string Accession, StoredDocument Document)> matches,
        CancellationToken token
    )
    {
        foreach (var (_, document) in matches)
        {
            if (await HasContent(document, token))
                return true;
        }
        return false;
    }

    private Task<bool> HasContent(StoredDocument row, CancellationToken token) =>
        row.Content is { Size: > 0 } content
        && (
            content.StorageProvider == StorageProvider.FileSystem
            || content.StorageProvider == StorageProvider.FileSystemGzip
        )
            ? media.HasRetainedContent(content, token)
            : Task.FromResult(row.HasDatabaseContent);

    private static string LegacySourceAccession(string url, string cik)
    {
        if (
            !Uri.TryCreate(url, UriKind.Absolute, out var source)
            || source.Scheme is not ("https" or "http")
            || source.Host is not ("sec.gov" or "www.sec.gov")
        )
            return null;

        var parts = source.AbsolutePath.Split('/');
        if (
            parts.Length is not (6 or 7)
            || parts[1] != "Archives"
            || parts[2] != "edgar"
            || parts[3] != "data"
            || CikNormalizer.Canonicalize(parts[4]) != cik
        )
            return null;

        return parts.Length == 7 ? SecEdgarClient.CanonicalArchiveAccession(parts[5])
            : parts[5].EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                ? SecEdgarClient.CanonicalArchiveAccession(parts[5][..^4])
            : null;
    }

    private static FilingKey? GetFilingKey(SecArchiveListingEntry entry) =>
        GetDocumentType(entry.Filing.Form) is { } type
        && entry.Filing.FilingDate is { } date
        && SecEdgarClient.CanonicalArchiveAccession(entry.Filing.AccessionNumber) is { } accession
            ? new(type, date, accession)
            : null;

    private static IEnumerable<string> Locators(SecArchiveListingEntry entry) =>
        entry.AlternateCiks.Prepend(entry.Cik);

    internal static DocumentType GetDocumentType(string form)
    {
        var type = DocumentType.FromDisplayName(form);
        return type?.DisplayName == form ? type : null;
    }

    private static FilingData ToFilingData(
        SecArchiveListingEntry entry,
        DateOnly date,
        string accession
    )
    {
        var locator = CikNormalizer.Canonicalize(entry.Cik);
        var compact = accession.Replace("-", "");
        var archivePath = $"https://www.sec.gov/Archives/edgar/data/{locator}/{compact}";
        return new FilingData
        {
            Cik = locator,
            AccessionNumber = accession,
            FilingDate = date,
            ReportDate = entry.Filing.ReportDate ?? DateOnly.MinValue,
            Form = entry.Filing.Form,
            PrimaryDocument = entry.Filing.PrimaryDocument,
            Items = entry.Filing.Items,
            DocumentUrl = $"{archivePath}/{accession}.txt",
        };
    }

    private readonly record struct FilingKey(DocumentType Type, DateOnly Date, string Accession);

    private sealed record StoredDocument(
        Guid IssuerId,
        DocumentType Type,
        DateOnly Date,
        string Accession,
        string SourceUrl,
        File Content,
        bool HasDatabaseContent,
        bool IsChunked,
        string Items,
        SecArchiveDocument Archive
    );
}
