using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Mcp.Captures;

// What one exact-mode SearchDocument answer showed, for McpResultCapture: the blocks it printed in document
// order, and how many lines of the document match when the answer kept only the first ones.
public sealed record DocumentExactMatchCapture(
    Guid DocumentId,
    DocumentType DocumentType,
    IReadOnlyList<DocumentExactMatchSpan> Blocks,
    int TotalMatches
);
