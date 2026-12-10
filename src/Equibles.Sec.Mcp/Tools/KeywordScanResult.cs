namespace Equibles.Sec.Mcp.Tools;

// ReadableNoMatch is set only when the document loaded with content and no line matched.
internal sealed record KeywordScanResult(string Text, bool ReadableNoMatch);
