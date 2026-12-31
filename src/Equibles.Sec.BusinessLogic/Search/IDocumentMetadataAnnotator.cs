using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Optional host-supplied metadata lines attached to documents returned by search and document-reading
/// tools. Called once per answer with the distinct returned documents so a host can batch lookups.
/// Deployments without extra document metadata register nothing and answers stay byte-identical.
/// </summary>
public interface IDocumentMetadataAnnotator
{
    /// <summary>
    /// Returns at most one plain-text metadata line per document ID. Missing keys and blank values
    /// emit nothing.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> Annotate(
        IReadOnlyList<Document> documents,
        CancellationToken cancellationToken = default
    );
}
