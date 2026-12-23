using System.IO;
using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Sec.Models;
using ArchivePage = Equibles.Integrations.Sec.Models.SecArchivePartialListing.Page;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    private sealed class ArchiveListingScan
    {
        private sealed record Candidate(
            SecArchiveListingEntry Entry,
            SecArchiveMatch Match,
            bool Recent,
            long? LargestSize
        )
        {
            public SecArchiveListingEntry WithSize() =>
                LargestSize.HasValue && Entry.Filing.SizeBytes != LargestSize
                    ? Entry with
                    {
                        Filing = Entry.Filing with { SizeBytes = LargestSize },
                    }
                    : Entry;
        }

        private readonly SecArchiveSelection _selection;
        private readonly ArchivePage[] _directory;
        private readonly List<string> _issues;
        private readonly DateTime _startedAt;
        private readonly Dictionary<string, Candidate> _candidates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SortedSet<string>> _locators = new(
            StringComparer.Ordinal
        );
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private int _maxDocumentBytes;

        public ArchiveListingScan(
            SecArchiveSelection selection,
            IEnumerable<ArchivePage> pages,
            List<string> issues,
            bool fresh
        )
        {
            _selection = selection;
            _directory = pages
                .OrderBy(page => page.LowerBound)
                .ThenBy(page => page.Name, StringComparer.Ordinal)
                .ToArray();
            _issues = issues;
            _startedAt = DateTime.UtcNow;
            Fresh = fresh;
            Pages = new(_directory);
        }

        private ArchiveListingScan(SecArchiveSelection selection, SecArchivePartialListing saved)
        {
            _selection = selection;
            _directory = saved.Directory.ToArray();
            _issues = [.. saved.Issues];
            _startedAt = saved.StartedAt;
            _maxDocumentBytes = saved.MaxDocumentBytes;
            Fresh = saved.Verifying;
            Pages = new(_directory.Skip(saved.PagesRead));
            foreach (var row in saved.Candidates)
            {
                var key = ArchiveListingKey(row.Entry.Filing.AccessionNumber);
                _candidates[key] = new(
                    row.Entry with
                    {
                        AlternateCiks = [],
                    },
                    selection.Matches(row.Entry.Filing),
                    row.Recent,
                    row.LargestSize
                );
                if (row.Entry.AlternateCiks.Count > 0)
                    _locators[key] = new(
                        row.Entry.AlternateCiks.Prepend(row.Entry.Cik),
                        StringComparer.Ordinal
                    );
            }
            _pending.UnionWith(saved.Pending.Where(_candidates.ContainsKey));
        }

        /// <summary>The scan <paramref name="saved"/> describes, or null when it cannot be trusted.</summary>
        public static ArchiveListingScan Restore(
            SecArchiveSelection selection,
            SecArchivePartialListing saved
        ) =>
            saved is { Version: SecArchivePartialListing.CurrentVersion }
            && saved.PagesRead >= 0
            && saved.PagesRead <= saved.Directory.Count
            && saved.Directory.All(page =>
                selection.Ciks.Contains(page.Cik, StringComparer.Ordinal)
                && IsSubmissionsArchiveName(page.Name, page.Cik)
            )
            && saved.DirectoryIdentity
                == SecArchivePartialListing.Identify(selection.Ciks, saved.Directory)
                ? new(selection, saved)
                : null;

        public SecArchivePartialListing Save(bool verifying) =>
            new()
            {
                Verifying = verifying,
                StartedAt = _startedAt,
                DirectoryIdentity = SecArchivePartialListing.Identify(_selection.Ciks, _directory),
                Directory = _directory,
                PagesRead = _directory.Length - Pages.Count,
                Candidates = _candidates
                    .Select(item => new SecArchivePartialListing.Candidate(
                        item.Value.Entry with
                        {
                            Filing = IsExcluded(item.Value.Match)
                                ? item.Value.Entry.Filing with
                                {
                                    ReportDate = null,
                                    PrimaryDocument = null,
                                    Description = null,
                                    FileNumber = null,
                                }
                                : item.Value.Entry.Filing,
                            AlternateCiks = GetRow(item.Key).AlternateCiks,
                        },
                        item.Value.Recent,
                        item.Value.LargestSize
                    ))
                    .ToArray(),
                Pending = _pending.Order(StringComparer.Ordinal).ToArray(),
                Issues = GetIssues(),
                MaxDocumentBytes = _maxDocumentBytes,
            };

        public bool Fresh { get; }

        public Queue<ArchivePage> Pages { get; }

        public IEnumerable<SecArchiveListingEntry> RelevantRows =>
            _candidates
                .Where(item => item.Value.Match != SecArchiveMatch.OutsideWindow)
                .Select(item => GetRow(item.Key));

        public SecArchiveListingEntry GetRow(string accession)
        {
            var row = _candidates.GetValueOrDefault(accession)?.WithSize();
            return _locators.TryGetValue(accession, out var ciks)
                ? row with
                {
                    AlternateCiks = ciks.Where(cik => cik != row.Cik).ToArray(),
                }
                : row;
        }

        public string[] GetIssues() => _issues.Order(StringComparer.Ordinal).ToArray();

        public void RecheckHeld(SecArchiveResumeState state)
        {
            _pending.UnionWith(
                _candidates
                    .Where(item =>
                        IsDownloadable(item.Value.Match)
                        && state.GetResolution(item.Key)?.Reason
                            is SecArchiveCheckpoint.ResolutionReason.Stored
                                or SecArchiveCheckpoint.ResolutionReason.AlreadyHeld
                    )
                    .Select(item => item.Key)
            );
        }

        public void RecheckRetries(SecArchiveResumeState state) =>
            _pending.UnionWith(state.RetriesDue(DateTime.UtcNow).Where(_candidates.ContainsKey));

        public void RecheckOversize(int maxDocumentBytes)
        {
            if (_maxDocumentBytes != 0 && maxDocumentBytes > _maxDocumentBytes)
            {
                _pending.UnionWith(
                    _candidates
                        .Where(item => IsDownloadable(item.Value.Match))
                        .Select(item => item.Key)
                );
            }
            _maxDocumentBytes = maxDocumentBytes;
        }

        public void AddPage(ArchivePage page, IReadOnlyList<SecSubmissionFiling> rows)
        {
            if (page.Bounds.Any(bounds => bounds.FilingCount is int count && count != rows.Count))
                _issues.Add($"Archive row count differs from the directory: {page.Name}");
            if (rows.Any(row => row.FilingDate < page.LowerBound))
                _issues.Add($"Archive filing predates the directory bound: {page.Name}");

            AddRows(page.Cik, rows, recent: false);
            Pages.Dequeue();
        }

        public void AddRows(string cik, IReadOnlyList<SecSubmissionFiling> rows, bool recent)
        {
            foreach (var row in rows)
            {
                var canonical = CanonicalArchiveAccession(row.AccessionNumber);
                var key = canonical ?? ArchiveListingKey(row.AccessionNumber);
                var entry = new SecArchiveListingEntry(
                    cik,
                    canonical == null ? row : row with { AccessionNumber = canonical }
                );
                var match = _selection.Matches(row);
                long? size = canonical != null && row.SizeBytes >= 0 ? row.SizeBytes : null;
                var candidate = new Candidate(entry, match, recent, size);
                if (_candidates.TryGetValue(key, out var previous))
                {
                    var preferred = Prefer(previous, candidate);
                    candidate = preferred with
                    {
                        LargestSize = MaxArchiveSize(previous.LargestSize, size),
                    };
                    var newLocator =
                        canonical != null
                        && cik != previous.Entry.Cik
                        && AddLocator(key, previous.Entry.Cik, cik);
                    if (candidate == previous && !newLocator)
                        continue;
                }

                _candidates[key] = candidate;
                if (candidate.Match != SecArchiveMatch.OutsideWindow)
                    _pending.Add(key);
            }
        }

        public SecArchiveListingEntry[] ReadyRows()
        {
            var morePages = Pages.TryPeek(out var page);
            // A page starting on the same day can still supply an earlier accession or
            // preferred evidence for a duplicate. Unknown bounds cannot rule out either.
            return OrderArchiveRows(
                    _pending
                        .Select(GetRow)
                        .Where(row =>
                            !morePages
                            || (
                                page.LowerBound.HasValue
                                && (
                                    !row.Filing.FilingDate.HasValue
                                    || row.Filing.FilingDate < page.LowerBound
                                )
                            )
                        )
                )
                .ToArray();
        }

        public void Account(SecArchiveListingEntry row) =>
            _pending.Remove(ArchiveListingKey(row.Filing.AccessionNumber));

        private bool AddLocator(string accession, string previousCik, string cik)
        {
            if (!_locators.TryGetValue(accession, out var ciks))
                _locators[accession] = ciks = new(StringComparer.Ordinal) { previousCik };
            return ciks.Add(cik);
        }

        private static Candidate Prefer(Candidate first, Candidate second) =>
            new[] { first, second }
                .OrderByDescending(item => item.Match)
                // Use the earliest eligible date so a later disjoint page cannot displace it.
                .ThenBy(item =>
                    IsDownloadable(item.Match)
                        ? item.Entry.Filing.FilingDate
                        : null
                )
                .ThenByDescending(item => item.Entry.Filing.FilingDate.HasValue)
                .ThenByDescending(item => !string.IsNullOrWhiteSpace(item.Entry.Filing.Form))
                .ThenByDescending(item => item.Recent)
                .ThenByDescending(item => item.Entry.Filing.FilingDate)
                .ThenBy(item => item.Entry.Cik, StringComparer.Ordinal)
                .ThenBy(item => item.Entry.Filing.Form, StringComparer.Ordinal)
                .ThenByDescending(item => item.Entry.Filing.SizeBytes)
                .ThenByDescending(item => item.Entry.Filing.ReportDate)
                .ThenBy(item => item.Entry.Filing.PrimaryDocument, StringComparer.Ordinal)
                .ThenBy(item => item.Entry.Filing.Description, StringComparer.Ordinal)
                .ThenBy(item => item.Entry.Filing.Items, StringComparer.Ordinal)
                .ThenBy(item => item.Entry.Filing.FileNumber, StringComparer.Ordinal)
                .First();

        private static long? MaxArchiveSize(long? first, long? second) =>
            first.HasValue && second.HasValue
                ? Math.Max(first.Value, second.Value)
                : first ?? second;
    }

    private async Task<ArchiveListingScan> ReadArchiveDirectory(
        SecArchiveSelection selection,
        bool fresh,
        CancellationToken token
    )
    {
        var indexes = new List<SecSubmissionsIndex>();
        var pages = new List<ArchivePage>();
        var issues = new List<string>();
        foreach (var cik in selection.Ciks)
        {
            token.ThrowIfCancellationRequested();
            var mainUrl = BuildUrl($"/submissions/CIK{cik}.json");
            var index = fresh
                ? ParseSubmissionsIndex(await FetchFreshArchiveListing(mainUrl, token), cik, token)
                : await ReadSubmissionsIndex(mainUrl, cik, token);
            if (index.Filings.Recent == null && index.Filings.Files is not { Count: > 0 })
                issues.Add($"No filings columns or archive pages for {cik}");

            var listing = MapSubmissionsIndex(index, cik);
            indexes.Add(listing);
            foreach (
                var group in listing.ArchivePages.GroupBy(page => page.Name, StringComparer.Ordinal)
            )
            {
                var bounds = group.ToArray();
                var unknownBounds = bounds.Any(page =>
                    page.FilingFrom == null || page.FilingTo == null
                );
                if (
                    !unknownBounds
                    && bounds.All(page =>
                        page.FilingFrom > selection.FiledThrough
                        || page.FilingTo < selection.FiledFrom
                    )
                )
                    continue;

                var lowerBound = unknownBounds ? null : bounds.Min(page => page.FilingFrom);
                pages.Add(new(cik, group.Key, lowerBound, bounds));
            }
        }

        var scan = new ArchiveListingScan(selection, pages, issues, fresh);
        foreach (var index in indexes)
            scan.AddRows(index.Cik, index.RecentFilings, recent: true);
        return scan;
    }

    private async Task ReadArchivePage(
        ArchiveListingScan scan,
        ArchivePage page,
        CancellationToken token
    )
    {
        var mainUrl = BuildUrl($"/submissions/CIK{page.Cik}.json");
        var pageUrl = BuildUrl($"/submissions/{page.Name}");
        var content = scan.Fresh
            ? await FetchFreshArchiveListing(pageUrl, token)
            : await GetCachedSubmissionsArtifact(mainUrl, pageUrl, cancellationToken: token);
        var rows = ParseSubmissionsArchivePage(content, page.Cik);
        token.ThrowIfCancellationRequested();
        scan.AddPage(page, rows);
    }

    private async Task<string> FetchFreshArchiveListing(string url, CancellationToken token)
    {
        using var response = await SendWithRetryAsync(
            url,
            HttpCompletionOption.ResponseContentRead,
            token,
            request =>
                request.Headers.CacheControl = new CacheControlHeaderValue
                {
                    NoCache = true,
                    NoStore = true,
                }
        );
        response.EnsureSuccessStatusCode();
        if (
            response.StatusCode != HttpStatusCode.OK
            || response.Content.Headers.ContentRange != null
        )
            throw new InvalidDataException("SEC did not return a complete archive listing");
        return await response.Content.ReadAsStringAsync(token);
    }

    private static IOrderedEnumerable<SecArchiveListingEntry> OrderArchiveRows(
        IEnumerable<SecArchiveListingEntry> rows
    ) =>
        rows.OrderBy(row => row.Filing.FilingDate)
            .ThenBy(row => ArchiveListingKey(row.Filing.AccessionNumber), StringComparer.Ordinal);

    private static bool IsExcluded(SecArchiveMatch match) =>
        match
            is SecArchiveMatch.OutsideWindow
                or SecArchiveMatch.ExcludedForm
                or SecArchiveMatch.ExcludedItem;

    // Selected by date, form and item; an accession SEC mistyped is still judged like the rest.
    private static bool IsDownloadable(SecArchiveMatch match) =>
        match is SecArchiveMatch.Selected or SecArchiveMatch.InvalidAccession;
}
