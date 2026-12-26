using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories.Extensions;

public static class RepeatedReportQueryExtensions
{
    /// <summary>Leaves out the documents another copy of the same report stands for.</summary>
    public static IQueryable<Document> EachReportOnce(
        this IQueryable<Document> documents,
        EquiblesFinancialDbContext context
    ) =>
        documents.Where(document =>
            !context.Set<RepeatedReport>().Any(repeated => repeated.DocumentId == document.Id)
        );
}
