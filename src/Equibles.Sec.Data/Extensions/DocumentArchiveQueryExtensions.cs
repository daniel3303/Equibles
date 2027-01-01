using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Data.Extensions;

/// <summary>
/// Separates live SEC documents from rows kept only in the filing archive (<see cref="SecArchiveDocument"/>).
/// </summary>
public static class DocumentArchiveQueryExtensions
{
    public static IQueryable<Document> ExcludeArchived(
        this IQueryable<Document> documents,
        IQueryable<SecArchiveDocument> archived
    ) => documents.Where(document => !archived.Any(a => a.DocumentId == document.Id));
}
