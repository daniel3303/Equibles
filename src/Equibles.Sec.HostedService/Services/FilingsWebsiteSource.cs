using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.Core.Extensions;
using Equibles.Sec.BusinessLogic.Websites;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Website source backed by the stocks' own stored SEC filings — the primary
/// source: Regulation S-K Item 101(e) makes the 10-K website disclosure
/// mandatory, DEF 14A carries the same disclosure, and a 10-Q occasionally
/// repeats it (the only filing available for companies that haven't reached
/// their first fiscal year-end). Reads documents already in the database, so it
/// costs no external traffic.
/// </summary>
public class FilingsWebsiteSource : IWebsiteSource
{
    // Filing types carrying the website disclosure, most reliable first.
    private static readonly DocumentType[] FilingTypes =
    [
        DocumentType.TenK,
        DocumentType.Def14A,
        DocumentType.TenQ,
    ];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FilingsWebsiteSource> _logger;

    public FilingsWebsiteSource(
        IServiceScopeFactory scopeFactory,
        ILogger<FilingsWebsiteSource> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public int Priority => 10;

    public string Name => "SEC filings";

    public async Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var results = new Dictionary<Guid, string>();
        foreach (var stock in stocks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only an SEC registrant has filings to read; a venue-only issuer would cost three
            // document queries for nothing.
            if (string.IsNullOrWhiteSpace(stock.Cik))
                continue;

            var website = await ExtractForStock(stock.Id, cancellationToken);
            if (website != null)
                results[stock.Id] = website;
        }

        return results;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> FindReplacements(
        IReadOnlyList<WebsiteSourceStock> stocks,
        CancellationToken cancellationToken
    )
    {
        var results = new Dictionary<Guid, string>();
        var readable = stocks
            .Select(stock => (Stock: stock, StoredHost: HostOf(stock.Website)))
            .Where(s => !string.IsNullOrWhiteSpace(s.Stock.Cik) && s.StoredHost != null);
        foreach (var (stock, storedHost) in readable)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await FilingsDisown(stock.Id, storedHost, cancellationToken))
            {
                var replacement = await ExtractForStock(stock.Id, cancellationToken);
                // A disowned site several issuers hold is reported without a replacement, for the
                // caller to judge; one the company holds alone stays until its filings name another.
                if (replacement == null && stock.SharesWebsiteHost)
                    results[stock.Id] = null;
                else if (
                    replacement != null
                    && RegistrableDomain.Of(replacement) != RegistrableDomain.Of(storedHost)
                )
                    results[stock.Id] = replacement;
            }
            else if (stock.SharesWebsiteHost)
            {
                var ownSite = await AnnualReportSiteElsewhere(
                    stock.Id,
                    storedHost,
                    cancellationToken
                );
                if (ownSite != null)
                    results[stock.Id] = ownSite;
            }
        }

        return results;
    }

    // Only the annual report moves a site another issuer shares: a proxy routinely calls both the
    // voting platform and the real site "our website", so it would move a fund off its own site.
    private async Task<string> AnnualReportSiteElsewhere(
        Guid stockId,
        string storedHost,
        CancellationToken cancellationToken
    )
    {
        var annualReport = await LoadLatestFilingChunks(
            stockId,
            DocumentType.TenK,
            cancellationToken
        );
        var ownSite = FilingWebsiteExtractor.Extract(annualReport);
        return
            ownSite != null
            && RegistrableDomain.Of(ownSite) != RegistrableDomain.Of(storedHost)
            && !FilingWebsiteExtractor.Names(annualReport, storedHost)
            ? ownSite
            : null;
    }

    // Reads only the chunks that mention the stored site: every mention that could disown or
    // name it sits inside one, and most stocks' filings either name it or never mention it.
    private async Task<bool> FilingsDisown(
        Guid stockId,
        string storedHost,
        CancellationToken cancellationToken
    )
    {
        // One chunk list across filings: a mention ending a filing's last chunk reads as cut off,
        // which drops it only where no other chunk repeats it.
        var site = RegistrableDomain.Of(storedHost);
        var mentions = new List<string>();
        foreach (var filingType in FilingTypes)
        {
            mentions.AddRange(
                await LoadLatestFilingChunks(stockId, filingType, cancellationToken, site)
            );
        }

        return FilingWebsiteExtractor.Disowns(mentions, storedHost);
    }

    private static string HostOf(string website)
    {
        if (string.IsNullOrWhiteSpace(website))
            return null;
        var url = website.Contains("://", StringComparison.Ordinal)
            ? website
            : "https://" + website;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Contains('.')
            ? uri.Host.ToLowerInvariant()
            : null;
    }

    private async Task<string> ExtractForStock(Guid stockId, CancellationToken cancellationToken)
    {
        foreach (var filingType in FilingTypes)
        {
            var chunks = await LoadLatestFilingChunks(stockId, filingType, cancellationToken);
            var website = FilingWebsiteExtractor.Extract(chunks);
            if (website != null)
            {
                _logger.LogDebug(
                    "Extracted website {Website} from latest {FilingType} of stock {StockId}",
                    website,
                    filingType,
                    stockId
                );
                return website;
            }
        }

        return null;
    }

    /// <summary>
    /// Loads the normalised text of the stock's most recent filing of
    /// <paramref name="filingType"/> as its chunks in order, none when it has no such filing.
    /// The filing body is not stored on <c>Document.Content</c> — the ingestion pipeline splits
    /// it into ordered <c>Chunk</c> rows (for retrieval). Each document gets its own short-lived
    /// scope instead of accumulating a whole batch's chunks in one change tracker. With
    /// <paramref name="mentioning"/>, only the chunks containing that text are loaded.
    /// </summary>
    private async Task<IReadOnlyList<string>> LoadLatestFilingChunks(
        Guid stockId,
        DocumentType filingType,
        CancellationToken cancellationToken,
        string mentioning = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var chunks = scope.ServiceProvider.GetRequiredService<ChunkRepository>();

        var documentId = await documents
            .GetAll()
            .Where(d => d.EquityIssuerId == stockId && d.DocumentType == filingType)
            .OrderByDescending(d => d.ReportingDate)
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (documentId is not { } id)
            return [];

        // Chunks tile the document in order and overlap at their boundaries, so an address one
        // chunk's end cuts off is whole in the next, and Index order preserves URL order for the
        // extractor's corporate-over-IR preference.
        var documentChunks = chunks.GetAll().Where(c => c.DocumentId == id);
        if (mentioning != null)
            documentChunks = documentChunks.Where(c => c.Content.ToLower().Contains(mentioning));
        return await documentChunks
            .OrderBy(c => c.Index)
            .Select(c => c.Content)
            .ToListAsync(cancellationToken);
    }
}
