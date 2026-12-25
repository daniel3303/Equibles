namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// Caller-owned progress for a fixed archive selection. Use one state per active
/// enumeration and take checkpoints between calls, including after a failed or canceled run.
/// </summary>
public sealed class SecArchiveResumeState(SecArchiveCheckpoint checkpoint = null)
{
    private int _inUse;
    private readonly Dictionary<string, SecArchiveCheckpoint.Resolution> _resolutions = (
        checkpoint?.Resolutions ?? []
    )
        .Select(row =>
            row with
            {
                Accession =
                    SecEdgarClient.CanonicalArchiveAccession(row.Accession) ?? row.Accession,
            }
        )
        .GroupBy(row => row.Accession, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
    private readonly Dictionary<string, SecArchiveCheckpoint.ReadBound> _readBounds = (
        checkpoint?.ReadBounds ?? []
    ).ToDictionary(row => row.Accession, StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _missingLocators = (
        checkpoint?.MissingLocators ?? []
    )
        .GroupBy(row => row.Accession, StringComparer.Ordinal)
        .ToDictionary(
            group => group.Key,
            group => group.Select(row => row.Cik).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal
        );

    internal SecArchiveCheckpoint.Position Cursor { get; set; } =
        NormalizePosition(checkpoint?.Cursor);
    internal SecArchiveSelection Selection { get; private set; } =
        CopySelection(checkpoint?.Selection);
    internal IReadOnlyList<SecArchiveListingEntry> Listing { get; set; } =
        checkpoint?.Listing?.ToArray();
    internal IReadOnlyList<string> ListingIssues { get; set; } =
        checkpoint?.ListingIssues.ToArray() ?? [];
    internal bool HasFreshListing { get; set; } = checkpoint?.HasFreshListing == true;
    internal SecArchivePartialListing PartialListing { get; set; } = checkpoint?.PartialListing;
    internal HashSet<string> MissingAccessions { get; } =
        new(checkpoint?.MissingAccessions ?? [], StringComparer.Ordinal);

    /// <summary>
    /// Exports progress. Resolutions for documents the caller already holds and explicit
    /// tombstones can be supplied in a checkpoint before constructing a resume state.
    /// </summary>
    public SecArchiveCheckpoint GetCheckpoint() =>
        new()
        {
            Cursor = Cursor,
            Selection = CopySelection(Selection),
            Resolutions = _resolutions.Values.ToArray(),
            ReadBounds = _readBounds.Values.ToArray(),
            MissingLocators = _missingLocators
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .SelectMany(item =>
                    item.Value.Order(StringComparer.Ordinal)
                        .Select(cik => new SecArchiveCheckpoint.MissingLocator(item.Key, cik))
                )
                .ToArray(),
            MissingAccessions = MissingAccessions.Order(StringComparer.Ordinal).ToArray(),
            Listing = Listing?.ToArray(),
            ListingIssues = ListingIssues.ToArray(),
            HasFreshListing = HasFreshListing,
            PartialListing = PartialListing,
        };

    internal void Begin(SecArchiveSelection selection)
    {
        if (Interlocked.Exchange(ref _inUse, 1) != 0)
            throw new InvalidOperationException("The SEC archive resume state is already in use");

        try
        {
            if (Selection != null && !Selection.SelectsSame(selection))
                throw new ArgumentException(
                    "SEC archive resume state belongs to another selection"
                );
        }
        catch
        {
            End();
            throw;
        }

        Selection ??= selection;
    }

    internal void End() => Volatile.Write(ref _inUse, 0);

    internal SecArchiveCheckpoint.Resolution GetResolution(string accession) =>
        _resolutions.GetValueOrDefault(accession);

    internal IReadOnlyList<string> ResolvedAccessions => _resolutions.Keys.ToArray();

    internal IEnumerable<string> RetriesDue(DateTime now) =>
        _resolutions.Values.Where(row => IsRetryDue(row, now)).Select(row => row.Accession);

    internal static bool IsRetryDue(SecArchiveCheckpoint.Resolution resolution, DateTime now) =>
        resolution.Reason == SecArchiveCheckpoint.ResolutionReason.RetryableFailure
        && resolution.RetryAt <= now;

    internal void Resolve(SecArchiveCheckpoint.Resolution resolution)
    {
        _resolutions[resolution.Accession] = resolution;
        if (
            resolution.Reason
            is SecArchiveCheckpoint.ResolutionReason.Stored
                or SecArchiveCheckpoint.ResolutionReason.DocumentMissing
        )
            _readBounds.Remove(resolution.Accession);
        if (resolution.Reason == SecArchiveCheckpoint.ResolutionReason.Stored)
            _missingLocators.Remove(resolution.Accession);
    }

    internal bool IsMissingLocator(string accession, string cik) =>
        _missingLocators.TryGetValue(accession, out var ciks) && ciks.Contains(cik);

    internal void RecordMissingLocator(string accession, string cik)
    {
        if (!_missingLocators.TryGetValue(accession, out var ciks))
            _missingLocators[accession] = ciks = new(StringComparer.Ordinal);
        ciks.Add(cik);
    }

    // The accession's row is no longer selected, so nothing is recorded for it.
    internal void Forget(string accession)
    {
        ReopenMissingDocument(accession);
        _readBounds.Remove(accession);
    }

    internal void ReopenMissingDocument(string accession)
    {
        _resolutions.Remove(accession);
        _missingLocators.Remove(accession);
    }

    internal SecArchiveCheckpoint.ReadBound GetReadBound(string accession) =>
        _readBounds.GetValueOrDefault(accession);

    internal void RecordRead(string accession, long observed, long requiredBudget)
    {
        var existing = GetReadBound(accession);
        _readBounds[accession] = new(
            accession,
            Math.Max(observed, existing?.ObservedBytes ?? 0),
            Math.Max(requiredBudget, existing?.RequiredBudget ?? 0)
        );
    }

    private static SecArchiveSelection CopySelection(SecArchiveSelection selection) =>
        selection == null
            ? null
            : selection with
            {
                Ciks = selection.Ciks.ToArray(),
                Forms = selection.Forms.ToArray(),
                RequiredItemsByForm = selection.RequiredItemsByForm?.ToDictionary(
                    row => row.Key,
                    row => row.Value,
                    StringComparer.Ordinal
                ),
            };

    private static SecArchiveCheckpoint.Position NormalizePosition(
        SecArchiveCheckpoint.Position position
    ) =>
        SecEdgarClient.CanonicalArchiveAccession(position?.Accession) is { } accession
            ? position with
            {
                Accession = accession,
            }
            : null;
}
