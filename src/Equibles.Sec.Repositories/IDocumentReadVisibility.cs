using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Optionally restricts document readers and search. Register an implementation in the host's
/// service collection. With no registration, readers retain their normal scope.
/// </summary>
public interface IDocumentReadVisibility
{
    /// <summary>
    /// Adds server-translatable membership predicates to the supplied query, preserving the
    /// caller's scope. The filter is applied before pagination or final result selection.
    /// </summary>
    IQueryable<Document> Apply(IQueryable<Document> documents);
}
