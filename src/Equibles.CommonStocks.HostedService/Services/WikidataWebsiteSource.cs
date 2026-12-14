using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.Integrations.Wikidata;
using Equibles.Integrations.Wikidata.Contracts;
using Equibles.Integrations.Wikidata.Models;

namespace Equibles.CommonStocks.HostedService.Services;

/// <summary>
/// Website source backed by Wikidata: joins an SEC registrant's CIK, or a CIK-less
/// issuer's Legal Entity Identifier, to the entity's official website (one bulk
/// SPARQL query per key kind per batch). Secondary to the filings source,
/// community-maintained rather than self-reported, but an exact-key match that
/// also covers companies whose stored filings carry no disclosure (foreign
/// issuers, verified venue listings). A stale entry fails the caller's
/// reachability probe and falls through to the next source. The re-check moves a stored site
/// Wikidata lists only as another country's variant to the company's own
/// (<see cref="OfficialWebsites.IsLocalizedVariant"/>).
/// </summary>
public class WikidataWebsiteSource : IWebsiteSource
{
    private readonly IWikidataClient _wikidataClient;

    public WikidataWebsiteSource(IWikidataClient wikidataClient)
    {
        _wikidataClient = wikidataClient;
    }

    public int Priority => 20;

    public string Name => "Wikidata";

    public async Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var websites = await Resolve(stocks, cancellationToken);
        return websites.ToDictionary(w => w.Key, w => w.Value.Preferred);
    }

    // A stored website Wikidata lists only as another country's site (equinor.ar for Equinor)
    // moves to the company's site of the same name in English; any other stored website stays.
    public async Task<IReadOnlyDictionary<Guid, string>> FindReplacements(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var stored = stocks.Where(s => !string.IsNullOrWhiteSpace(s.Website)).ToList();
        var websites = await Resolve(stored, cancellationToken);
        return stored
            .Where(s => websites.TryGetValue(s.Id, out var w) && w.IsLocalizedVariant(s.Website))
            .ToDictionary(s => s.Id, s => websites[s.Id].Preferred);
    }

    private async Task<Dictionary<Guid, OfficialWebsites>> Resolve(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await ResolveByKey(stocks, cancellationToken);
        }
        catch (WikidataUnavailableException ex)
        {
            throw new WebsiteSourceUnavailableException(ex.Message, ex);
        }
    }

    private async Task<Dictionary<Guid, OfficialWebsites>> ResolveByKey(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var results = new Dictionary<Guid, OfficialWebsites>();

        var byCik = stocks
            .Where(s => !string.IsNullOrWhiteSpace(s.Cik))
            .GroupBy(s => s.Cik)
            .ToList();
        if (byCik.Count > 0)
        {
            var websitesByCik = await _wikidataClient.GetOfficialWebsitesByCik(
                byCik.Select(g => g.Key).ToList(),
                cancellationToken
            );
            Merge(results, byCik, websitesByCik);
        }

        // An issuer with no SEC registration (every verified venue listing) joins on its LEI.
        var byLei = stocks
            .Where(s =>
                string.IsNullOrWhiteSpace(s.Cik)
                && !string.IsNullOrWhiteSpace(s.LegalEntityIdentifier)
            )
            .GroupBy(s => s.LegalEntityIdentifier)
            .ToList();
        if (byLei.Count > 0)
        {
            var websitesByLei = await _wikidataClient.GetOfficialWebsitesByLei(
                byLei.Select(g => g.Key).ToList(),
                cancellationToken
            );
            Merge(results, byLei, websitesByLei);
        }

        return results;
    }

    // One Wikidata website per key fans out to every stock sharing that key
    // (dual-class issuers like GOOGL/GOOG), not just the first one seen.
    private static void Merge(
        Dictionary<Guid, OfficialWebsites> results,
        IEnumerable<IGrouping<string, WebsiteSourceStock>> groups,
        IReadOnlyDictionary<string, OfficialWebsites> websites
    )
    {
        foreach (var group in groups)
        {
            if (!websites.TryGetValue(group.Key, out var website))
                continue;
            foreach (var stock in group)
                results[stock.Id] = website;
        }
    }
}
