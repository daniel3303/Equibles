using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

internal static class DocumentReadVisibility
{
    internal static IQueryable<Guid> ChunkParentIds(
        EquiblesFinancialDbContext context,
        IDocumentReadVisibility visibility
    ) =>
        // Passage endpoints can already search first-seen documents by id.
        visibility
            .Apply(context.Set<Document>().IgnoreQueryFilters([Document.FirstSeenFilter]))
            .Select(document => document.Id);
}
