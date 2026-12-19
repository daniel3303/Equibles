using Equibles.Media.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Mcp.Helpers;

internal sealed class FactDocuments
{
    private readonly HashSet<FinancialFact> _reported = [];

    public static FactDocuments Empty { get; } = new();

    public static async Task<FactDocuments> Load(
        DocumentRepository documents,
        IEnumerable<FinancialFact> rows
    )
    {
        if (documents == null)
            return Empty;

        // A sum can inherit the filing of just one component when the component is restamped.
        var candidates = rows.Where(f =>
                f?.DocumentId != null
                && f.Form != null
                && f.FinancialConceptId != BankTopLine.ConceptId
                && !DepreciationTotal.IsSum(f)
                && AnchoredStandIns.Of(f)?.ReadsParts != true
            )
            .ToList();
        var ids = candidates.Select(f => f.DocumentId.Value).Distinct().ToArray();
        if (ids.Length == 0)
            return Empty;

        var readable = await documents
            .GetAll()
            .Where(d => ids.Contains(d.Id) && d.LineCount > 0)
            .Where(d =>
                d.Content.StorageProvider == StorageProvider.Database
                    ? d.Content.FileContent.Bytes.Length > 0
                    : d.Content.Size > 0 && !string.IsNullOrEmpty(d.Content.RelativePath)
            )
            .Select(d => new
            {
                d.Id,
                d.EquityIssuerId,
                d.DocumentType,
            })
            .ToDictionaryAsync(d => d.Id);

        var sources = new FactDocuments();
        foreach (var fact in candidates)
        {
            if (
                readable.TryGetValue(fact.DocumentId.Value, out var document)
                && document.EquityIssuerId == fact.EquityIssuerId
                && document.DocumentType == StatementTableForms.Filed(fact.Form)
            )
                sources._reported.Add(fact);
        }
        return sources;
    }

    public Guid? IdFor(FinancialFact fact) => _reported.Contains(fact) ? fact.DocumentId : null;

    public string Header => _reported.Count > 0 ? " documentId |" : "";
    public string Separator => _reported.Count > 0 ? "------------|" : "";

    public string Cell(Guid? id) => _reported.Count > 0 ? $" {id} |" : "";

    public string Note =>
        _reported.Count > 0
            ? "\n_Pass documentId to ReadDocumentLines or SearchDocument to read the source filing._\n"
            : "";
}
