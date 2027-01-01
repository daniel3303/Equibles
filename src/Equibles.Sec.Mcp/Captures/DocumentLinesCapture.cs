using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Mcp.Captures;

// What one ReadDocumentLines answer showed, for McpResultCapture: the document and the lines it returned,
// 1-based and inclusive, after the requested range was clamped to the document and cut to the per-read limit.
public sealed record DocumentLinesCapture(
    Guid DocumentId,
    DocumentType DocumentType,
    int StartLine,
    int EndLine,
    int TotalLines
);
