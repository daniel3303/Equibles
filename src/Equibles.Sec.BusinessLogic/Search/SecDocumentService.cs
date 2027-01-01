using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Sec.BusinessLogic.Search.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.BusinessLogic.Search;

[Service(ServiceLifetime.Scoped, typeof(ISecDocumentService))]
public class SecDocumentService : ISecDocumentService
{
    private readonly DocumentRepository _documentRepository;
    private readonly ILogger<SecDocumentService> _logger;
    private readonly IDocumentSummaryReader _summaryReader;
    private readonly bool _eachReportOnce;

    // The summary reader is optional by design: no framework registration exists, and the
    // container falls back to null on deployments that do not summarize documents.
    public SecDocumentService(
        DocumentRepository documentRepository,
        ILogger<SecDocumentService> logger,
        IDocumentSummaryReader summaryReader = null,
        IOptions<RepeatedReportOptions> repeatedReports = null
    )
    {
        _eachReportOnce = repeatedReports?.Value.ListOnce == true;
        _documentRepository = documentRepository;
        _logger = logger;
        _summaryReader = summaryReader;
    }

    public async Task<List<SecDocumentInfo>> GetRecentDocuments(
        string ticker = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        int maxItems = 10,
        int page = 1,
        DocumentType documentType = null,
        string itemNumber = null,
        bool includeFirstSeen = false,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            if (page < 1)
                throw new ArgumentOutOfRangeException(nameof(page), "Page must be at least 1.");
            if (maxItems < 1)
                throw new ArgumentOutOfRangeException(
                    nameof(maxItems),
                    "Maximum items must be at least 1."
                );

            var offset = ((long)page - 1) * maxItems;
            if (offset > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(page), "Page offset is too large.");

            var query = BuildDocumentsQuery(
                ticker,
                startDate,
                endDate,
                documentType,
                itemNumber,
                includeFirstSeen
            );
            // The day we first stored a file never ranks it: such a list runs by the period covered.
            var ordered =
                documentType?.DatedByFirstSeen == true
                    ? query.OrderByDescending(d => d.ReportingForDate).ThenBy(d => d.Id)
                    // Within a filing date, the latest EDGAR acceptance first; a row without one
                    // (a transcript, or a filing stored before acceptance capture) takes its ingestion time.
                    : query
                        .OrderByDescending(d => d.ReportingDate)
                        .ThenByDescending(d => d.AcceptedAt ?? d.CreationTime)
                        .ThenByDescending(d => d.Id);
            var rows = await ordered
                .Skip((int)offset)
                .Take(maxItems)
                .Select(d => new
                {
                    Ticker = d.Issuer.Presentation == null
                        ? null
                        : d.Issuer.Presentation.Listing.Ticker,
                    Country = d.Issuer.Presentation == null
                        ? null
                        : d.Issuer.Presentation.Listing.MarketCountryCode,
                    Market = d.Issuer.Presentation == null
                        ? null
                        : d.Issuer.Presentation.Listing.MarketIdentifierCode,
                    Info = new SecDocumentInfo
                    {
                        Id = d.Id,
                        CompanyName = d.Issuer.Name,
                        DocumentType = d.DocumentType,
                        ReportingDate = d.ReportingDate,
                        ReportingForDate = d.StatedReportingForDate,
                        LineCount = d.LineCount,
                        Items = d.Items,
                        AccessionNumber = d.AccessionNumber,
                        AcceptedAt = d.AcceptedAt,
                        IngestedAt = d.CreationTime,
                    },
                })
                .ToListAsync(cancellationToken);

            // A venue presentation reads as MIC:TICKER, so Airbus's filings never show AAR's bare AIR.
            var documents = rows.Select(row =>
                {
                    row.Info.Ticker =
                        row.Ticker == null
                            ? null
                            : EquityListingSymbol.Display(row.Ticker, row.Country, row.Market);
                    return row.Info;
                })
                .ToList();
            foreach (var document in documents)
            {
                if (!SecForms.IsEdgar(document.DocumentType))
                    document.AccessionNumber = null;
            }

            if (_summaryReader != null && documents.Count > 0)
            {
                var summaries = await _summaryReader.Read(
                    documents.Select(d => d.Id).ToList(),
                    cancellationToken
                );
                foreach (var document in documents)
                    document.Summary = summaries.GetValueOrDefault(document.Id);
            }

            _logger.LogInformation(
                "Found {Count} recent documents for ticker filter {Ticker}",
                documents.Count,
                ticker
            );
            return documents;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                ex,
                "Error retrieving recent documents for ticker filter {Ticker}",
                ticker
            );
            throw;
        }
    }

    public async Task<int> CountDocuments(
        string ticker = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        DocumentType documentType = null,
        string itemNumber = null,
        bool includeFirstSeen = false,
        CancellationToken cancellationToken = default
    )
    {
        return await BuildDocumentsQuery(
                ticker,
                startDate,
                endDate,
                documentType,
                itemNumber,
                includeFirstSeen
            )
            .CountAsync(cancellationToken);
    }

    public async Task<int> CountFirstSeen(
        string ticker,
        CancellationToken cancellationToken = default
    )
    {
        var types = DocumentType.GetAll().Where(t => t.DatedByFirstSeen).ToList();
        return types.Count == 0
            ? 0
            : await _documentRepository
                .GetByOptionalTicker(ticker, includeFirstSeen: true)
                .CountAsync(d => types.Contains(d.DocumentType), cancellationToken);
    }

    public async Task<SearchScopeCount> CountSearchScope(
        string ticker,
        DateTime? startDate,
        DateTime? endDate,
        IReadOnlyCollection<DocumentType> documentTypes,
        CancellationToken cancellationToken = default
    )
    {
        var scoped = EachReportOnce(FilerInWindow(ticker, startDate, endDate));
        if (documentTypes is { Count: > 0 })
            scoped = scoped.Where(d => documentTypes.Contains(d.DocumentType));
        var matching = await scoped
            .GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Unindexed = g.Count(d => d.ChunkedAt == null) })
            .FirstOrDefaultAsync(cancellationToken);
        var unfiltered = await EachReportOnce(FilerInWindow(ticker, null, null))
            .CountAsync(cancellationToken);
        return new SearchScopeCount(matching?.Total ?? 0, matching?.Unindexed ?? 0, unfiltered);
    }

    private IQueryable<Document> EachReportOnce(IQueryable<Document> documents) =>
        _eachReportOnce ? _documentRepository.EachReportOnce(documents) : documents;

    private IQueryable<Document> FilerInWindow(
        string ticker,
        DateTime? startDate,
        DateTime? endDate
    )
    {
        var query = _documentRepository.GetByOptionalTicker(ticker, includeFirstSeen: false);

        if (startDate.HasValue)
        {
            var startDateOnly = DateOnly.FromDateTime(startDate.Value);
            query = query.Where(d => d.ReportingDate >= startDateOnly);
        }

        if (endDate.HasValue)
        {
            var endDateOnly = DateOnly.FromDateTime(endDate.Value);
            query = query.Where(d => d.ReportingDate <= endDateOnly);
        }

        return query;
    }

    // Documents of one type dated by the day they were first stored, bounded by the period they cover:
    // that day says nothing about when they came out, so no caller's window is held against it.
    private IQueryable<Document> FirstSeenInPeriod(
        string ticker,
        DateTime? startDate,
        DateTime? endDate
    )
    {
        var query = _documentRepository.GetByOptionalTicker(ticker, includeFirstSeen: true);

        if (startDate.HasValue)
        {
            var startDateOnly = DateOnly.FromDateTime(startDate.Value);
            query = query.Where(d => d.ReportingForDate >= startDateOnly);
        }

        if (endDate.HasValue)
        {
            var endDateOnly = DateOnly.FromDateTime(endDate.Value);
            query = query.Where(d => d.ReportingForDate <= endDateOnly);
        }

        return query;
    }

    private IQueryable<Document> BuildDocumentsQuery(
        string ticker,
        DateTime? startDate,
        DateTime? endDate,
        DocumentType documentType,
        string itemNumber,
        bool includeFirstSeen
    )
    {
        // Only a request for such a type opens it, so a list of mixed types never holds one.
        var query =
            includeFirstSeen && documentType?.DatedByFirstSeen == true
                ? FirstSeenInPeriod(ticker, startDate, endDate)
                : FilerInWindow(ticker, startDate, endDate);

        if (documentType != null)
        {
            query = query.Where(d => d.DocumentType == documentType);
            if (documentType.IsEsef())
                query = EachReportOnce(query);
        }
        else
        {
            // No explicit type filter: honor DocumentType.HiddenFromFilingLists — types registered
            // as hidden (e.g. investor-relations news) are news-like content, not filings, and must
            // not crowd real filings out of the recent-documents list. They stay reachable through
            // search and through an explicit documentType request. A listing outside the US files
            // its annual and interim reports under ESEF, so its own list keeps them.
            var venueScope =
                !string.IsNullOrWhiteSpace(ticker)
                && DocumentTickerQueryExtensions.IsVenueSymbol(ticker);
            var hiddenTypes = DocumentType
                .GetAll()
                .Where(t => t.HiddenFromFilingLists && !(venueScope && t.IsEsef()))
                .ToList();
            if (hiddenTypes.Count > 0)
            {
                query = query.Where(d => !hiddenTypes.Contains(d.DocumentType));
            }
            if (venueScope)
                query = EachReportOnce(query);
        }

        if (itemNumber != null)
        {
            query = query.ReportingItem(itemNumber);
        }

        return query;
    }
}
