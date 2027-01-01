using Equibles.Sec.BusinessLogic.Search.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.Search;

public interface ISecDocumentService
{
    Task<List<SecDocumentInfo>> GetRecentDocuments(
        string ticker = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        int maxItems = 10,
        int page = 1,
        DocumentType documentType = null,
        string itemNumber = null,
        bool includeFirstSeen = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Counts the documents <see cref="GetRecentDocuments"/> would page through for the same
    /// filters — including the hidden-type exclusion applied when no explicit type is requested —
    /// so callers can report totals and page counts alongside a page of results.
    /// </summary>
    Task<int> CountDocuments(
        string ticker = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        DocumentType documentType = null,
        string itemNumber = null,
        bool includeFirstSeen = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// How many documents of <paramref name="ticker"/> are dated by the day they were first stored
    /// (<see cref="DocumentType.DatedByFirstSeen"/>). The two readers above leave them out unless their
    /// <c>includeFirstSeen</c> is set and their type is asked for, by a caller that words their date as
    /// first seen; they are then ordered and bounded by the period they cover, never by that day.
    /// </summary>
    Task<int> CountFirstSeen(string ticker, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts what a filtered text search for <paramref name="ticker"/> covered, every document type included
    /// unless <paramref name="documentTypes"/> narrows them (search, unlike the filing list, hides no type), so an
    /// empty search can say whether the filters excluded everything or the matching filings await indexing.
    /// </summary>
    Task<SearchScopeCount> CountSearchScope(
        string ticker,
        DateTime? startDate,
        DateTime? endDate,
        IReadOnlyCollection<DocumentType> documentTypes,
        CancellationToken cancellationToken = default
    );
}
