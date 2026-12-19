using Equibles.CommonStocks.Data.Helpers;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>Explicit SEC archive storage and verification for a caller-owned checkpoint.</summary>
public sealed class SecArchiveStorage(
    ISecEdgarStorageAwareArchiveEnumerator enumerator,
    IServiceScopeFactory scopes,
    SecArchiveMessageSender sender
)
{
    public async Task<SecArchiveStorageResult> Run(
        SecArchiveSelection selection,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(selection.Ciks);
        var ciks = selection.Ciks.Select(RequireFilerCik).ToHashSet(StringComparer.Ordinal);
        var before = state.GetCheckpoint();
        await using var read = scopes.CreateAsyncScope();
        var store = read.ServiceProvider.GetRequiredService<SecArchiveDocumentStore>();
        var result = await enumerator.EnumerateArchive(
            selection,
            budget,
            state,
            (entries, ct) => store.FindStored(entries, ciks, ct),
            (entry, bytes, ct) => Store(entry, bytes, ciks, ct),
            token
        );

        var storage = await VerifyStorage(selection, state.GetCheckpoint(), before, token);
        return new(result, storage);
    }

    /// <summary>Checks committed content for selected accessions observed in the listing.</summary>
    public Task<SecArchiveStorageVerification> VerifyStorage(
        SecArchiveSelection selection,
        SecArchiveCheckpoint checkpoint,
        CancellationToken token = default
    ) => VerifyStorage(selection, checkpoint, null, token);

    private async Task<SecArchiveStorageVerification> VerifyStorage(
        SecArchiveSelection selection,
        SecArchiveCheckpoint checkpoint,
        SecArchiveCheckpoint previous,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(checkpoint);
        token.ThrowIfCancellationRequested();
        var ciks = selection.Ciks.Select(RequireFilerCik).ToHashSet(StringComparer.Ordinal);
        var forms = selection.Forms.ToHashSet(StringComparer.Ordinal);
        if (
            checkpoint.Selection is { } original
            && (
                original.FiledFrom != selection.FiledFrom
                || original.FiledThrough != selection.FiledThrough
                || !ciks.SetEquals(original.Ciks.Select(CikNormalizer.Canonicalize))
                || !forms.SetEquals(original.Forms)
            )
        )
            throw new ArgumentException("Checkpoint selection mismatch", nameof(checkpoint));

        var entries = new Dictionary<string, SecArchiveListingEntry>(StringComparer.Ordinal);

        bool IsSelected(string cik) => ciks.Contains(CanonicalFilerCik(cik));

        void Include(SecArchiveListingEntry entry)
        {
            if (
                entry?.Filing is { FilingDate: { } date } filing
                && date >= selection.FiledFrom
                && date <= selection.FiledThrough
                && forms.Contains(filing.Form)
                && IsSelected(entry.Cik)
                && SecEdgarClient.CanonicalArchiveAccession(filing.AccessionNumber) is { } accession
            )
                entries.TryAdd(
                    accession,
                    entry with
                    {
                        AlternateCiks = (entry.AlternateCiks ?? []).Where(IsSelected).ToArray(),
                    }
                );
        }

        foreach (var entry in checkpoint.Listing ?? [])
            Include(entry);

        var missing = checkpoint.MissingAccessions.ToHashSet(StringComparer.Ordinal);
        foreach (var entry in previous?.Listing ?? [])
        {
            var accession = SecEdgarClient.CanonicalArchiveAccession(
                entry?.Filing?.AccessionNumber
            );
            if (missing.Contains(accession))
                Include(entry);
        }
        foreach (var resolution in checkpoint.Resolutions)
        {
            if (missing.Contains(resolution.Accession))
                Include(resolution.Entry);
        }

        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SecArchiveDocumentStore>();
        var verified = await store.FindStored(entries.Values, ciks, token);
        missing.UnionWith(entries.Keys);
        missing.ExceptWith(verified);

        return new(
            verified.Order(StringComparer.Ordinal).ToArray(),
            missing.Order(StringComparer.Ordinal).ToArray()
        );
    }

    internal static string RequireFilerCik(string cik) =>
        CanonicalFilerCik(cik) ?? throw new ArgumentException("Invalid filer CIK", "selection");

    internal static string CanonicalFilerCik(string cik) =>
        cik is { Length: > 0 and <= 10 } && cik.All(char.IsAsciiDigit)
            ? CikNormalizer.Canonicalize(cik)
            : null;

    private async ValueTask<bool> Store(
        SecArchiveListingEntry entry,
        ReadOnlyMemory<byte> bytes,
        IReadOnlySet<string> ciks,
        CancellationToken token
    )
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SecArchiveDocumentStore>();
        var (stored, documentId) = await store.Store(entry, bytes, ciks, token);
        if (documentId is { } id)
            await sender.TrySend(id, token);
        return stored;
    }
}
