using Equibles.Core.Extensions;

namespace Equibles.Integrations.Wikidata.Models;

/// <summary>
/// The official websites (P856) Wikidata lists for one company and the one read as its own: the
/// shortest URL (ordinal tie-break), unless it is listed only in languages other than English
/// while the company lists a site of the same name on another host in English or several
/// languages, which is then read instead (the shortest of those). P856 can hold a site per country,
/// so the shortest can be another country's (equinor.ar beside equinor.com); an unlabelled entry
/// can be a subsidiary's, and an English one can be one of the site's own pages.
/// </summary>
public sealed class OfficialWebsites
{
    // English, its American and British variants, and "multiple languages", as P407 values.
    private static readonly HashSet<string> GeneralLanguages =
    [
        "Q1860",
        "Q7976",
        "Q7979",
        "Q20923490",
    ];

    private readonly HashSet<string> _localizedVariants;

    private OfficialWebsites(string preferred, HashSet<string> localizedVariants)
    {
        Preferred = preferred;
        _localizedVariants = localizedVariants;
    }

    public string Preferred { get; }

    /// <summary>
    /// Builds the pick from the entity's statements: each website with the language its statement
    /// is qualified with (a Wikidata entity IRI or bare id), or null when it has none. Null when
    /// no statement names a website.
    /// </summary>
    public static OfficialWebsites From(IEnumerable<(string Website, string Language)> statements)
    {
        var sites = statements
            .Where(s => !string.IsNullOrWhiteSpace(s.Website))
            .GroupBy(s => s.Website)
            .Select(g => Site.Of(g.Key, g.Select(s => s.Language).ToList()))
            .Where(s => s != null)
            .OrderBy(s => s.Website.Length)
            .ThenBy(s => s.Website, StringComparer.Ordinal)
            .ToList();
        if (sites.Count == 0)
            return null;

        var shortest = sites[0];
        var preferred = shortest.Localized
            ? sites.FirstOrDefault(s =>
                s.General && s.Name == shortest.Name && s.Host != shortest.Host
            ) ?? shortest
            : shortest;

        // Only a site listed in other languages alone, of the pick's name on another host, is a
        // variant; the same site also stated without a language, or in English, is not.
        var ownSites = sites.Where(s => !s.Localized).Select(s => s.Key);
        var variants = preferred.General
            ? sites
                .Where(s => s.Localized && s.Name == preferred.Name && s.Host != preferred.Host)
                .Select(s => s.Key)
                .Except(ownSites)
                .ToHashSet()
            : [];
        return new OfficialWebsites(preferred.Website, variants);
    }

    /// <summary>
    /// True when <paramref name="website"/> is a site the company lists only in languages other
    /// than English and <see cref="Preferred"/> is its site of the same name, on another host, in
    /// English or several languages. The scheme, a leading "www." and a trailing slash are ignored.
    /// </summary>
    public bool IsLocalizedVariant(string website) =>
        Site.Of(website, []) is { } site && _localizedVariants.Contains(site.Key);

    private sealed record Site(
        string Website,
        string Host,
        string Key,
        string Name,
        bool General,
        bool Localized
    )
    {
        // Host without "www.", the path with no trailing slash, and the registrable domain's first
        // label, so equinor.ar and equinor.com share a name.
        public static Site Of(string website, IReadOnlyList<string> languages)
        {
            if (string.IsNullOrWhiteSpace(website))
                return null;
            var url = website.Trim();
            if (!url.Contains("://", StringComparison.Ordinal))
                url = "https://" + url;
            if (
                !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !uri.Host.Contains('.', StringComparison.Ordinal)
            )
                return null;

            var host = uri.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal))
                host = host[4..];
            var ids = languages.Select(l => l?[(l.LastIndexOf('/') + 1)..]).ToList();
            var general = ids.Any(id => id != null && GeneralLanguages.Contains(id));
            return new Site(
                website,
                host,
                host + uri.AbsolutePath.TrimEnd('/').ToLowerInvariant(),
                RegistrableDomain.Of(host).Split('.')[0],
                general,
                ids.Count > 0 && !general && ids.All(id => id != null)
            );
        }
    }
}
