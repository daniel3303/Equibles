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

        // BankTopLine keeps a document only when both components identify it.
        var candidates = rows.Where(f =>
                f?.Form != null
                && !DepreciationTotal.IsSum(f)
                && AnchoredStandIns.Of(f)?.ReadsParts != true
            )
            .Select(f => (Fact: f, DocumentId: f.DocumentId.GetValueOrDefault()))
            .Where(c => c.DocumentId != Guid.Empty)
            .ToList();
        var ids = candidates.Select(c => c.DocumentId).Distinct().ToArray();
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
                d.AccessionNumber,
            })
            .ToDictionaryAsync(d => d.Id);

        var sources = new FactDocuments();
        sources._reported.UnionWith(
            candidates
                .Where(c =>
                    readable.TryGetValue(c.DocumentId, out var document)
                    && document.EquityIssuerId == c.Fact.EquityIssuerId
                    && document.DocumentType == StatementTableForms.Filed(c.Fact.Form)
                    && (
                        c.Fact.FinancialConceptId != BankTopLine.ConceptId
                        || !string.IsNullOrWhiteSpace(c.Fact.AccessionNumber)
                            && document.AccessionNumber == c.Fact.AccessionNumber
                    )
                )
                .Select(c => c.Fact)
        );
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
