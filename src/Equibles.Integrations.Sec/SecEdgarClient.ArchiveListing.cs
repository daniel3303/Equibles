using System.IO;
using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    private enum ArchiveEligibility
    {
        OutsideWindow,
        ExcludedForm,
        UnknownDateOrForm,
        Eligible,
    }

    private sealed record ArchivePage(
        string Cik,
        string Name,
        DateOnly? LowerBound,
        IReadOnlyList<SecSubmissionsArchivePage> Bounds
    );

    private sealed class ArchiveListingScan(
        SecArchiveSelection selection,
        HashSet<string> forms,
        IEnumerable<ArchivePage> pages,
        List<string> issues,
        bool fresh
    )
    {
        private sealed record Candidate(
            SecArchiveListingEntry Entry,
            ArchiveEligibility Eligibility,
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

        private readonly Dictionary<string, Candidate> _candidates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SortedSet<string>> _locators = new(
            StringComparer.Ordinal
        );
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private int _maxDocumentBytes;

        public bool Fresh { get; } = fresh;

        public Queue<ArchivePage> Pages { get; } =
            new(
                pages
                    .OrderBy(page => page.LowerBound)
                    .ThenBy(page => page.Name, StringComparer.Ordinal)
            );

        public IEnumerable<SecArchiveListingEntry> RelevantRows =>
            _candidates
                .Where(item => item.Value.Eligibility != ArchiveEligibility.OutsideWindow)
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

        public string[] GetIssues() => issues.Order(StringComparer.Ordinal).ToArray();

        public void RecheckHeld(SecArchiveResumeState state)
        {
            _pending.UnionWith(
                _candidates
                    .Where(item =>
                        item.Value.Eligibility == ArchiveEligibility.Eligible
                        && state.GetResolution(item.Key)?.Reason
                            is SecArchiveCheckpoint.ResolutionReason.Stored
                                or SecArchiveCheckpoint.ResolutionReason.AlreadyHeld
                    )
                    .Select(item => item.Key)
            );
        }

        public void RecheckOversize(int maxDocumentBytes)
        {
            if (_maxDocumentBytes != 0 && maxDocumentBytes > _maxDocumentBytes)
            {
                _pending.UnionWith(
                    _candidates
                        .Where(item => item.Value.Eligibility == ArchiveEligibility.Eligible)
                        .Select(item => item.Key)
                );
            }
            _maxDocumentBytes = maxDocumentBytes;
        }

        public void AddPage(ArchivePage page, IReadOnlyList<SecSubmissionFiling> rows)
        {
            if (page.Bounds.Any(bounds => bounds.FilingCount is int count && count != rows.Count))
                issues.Add($"Archive row count differs from the directory: {page.Name}");
            if (rows.Any(row => row.FilingDate < page.LowerBound))
                issues.Add($"Archive filing predates the directory bound: {page.Name}");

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
                var eligibility = ClassifyArchiveRow(row, selection, forms);
                long? size = canonical != null && row.SizeBytes >= 0 ? row.SizeBytes : null;
                var candidate = new Candidate(entry, eligibility, recent, size);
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
                if (candidate.Eligibility != ArchiveEligibility.OutsideWindow)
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
                .OrderByDescending(item => item.Eligibility)
                // Use the earliest eligible date so a later disjoint page cannot displace it.
                .ThenBy(item =>
                    item.Eligibility == ArchiveEligibility.Eligible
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
        string[] ciks,
        HashSet<string> forms,
        bool fresh,
        CancellationToken token
    )
    {
        var indexes = new List<SecSubmissionsIndex>();
        var pages = new List<ArchivePage>();
        var issues = new List<string>();
        foreach (var cik in ciks)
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

        var scan = new ArchiveListingScan(selection, forms, pages, issues, fresh);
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

    private static ArchiveEligibility ClassifyArchiveRow(
        SecSubmissionFiling filing,
        SecArchiveSelection selection,
        HashSet<string> forms
    )
    {
        if (filing.FilingDate < selection.FiledFrom || filing.FilingDate > selection.FiledThrough)
            return ArchiveEligibility.OutsideWindow;
        var hasForm = !string.IsNullOrWhiteSpace(filing.Form);
        if (hasForm && !forms.Contains(filing.Form))
            return ArchiveEligibility.ExcludedForm;
        return filing.FilingDate.HasValue && hasForm
            ? ArchiveEligibility.Eligible
            : ArchiveEligibility.UnknownDateOrForm;
    }
}
