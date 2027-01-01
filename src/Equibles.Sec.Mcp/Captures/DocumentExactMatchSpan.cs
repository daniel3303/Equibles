namespace Equibles.Sec.Mcp.Captures;

// One contiguous block of an exact search's answer, 1-based and inclusive: its lines with the context line on
// each side, and the first line in it that matched.
public sealed record DocumentExactMatchSpan(int FromLine, int ToLine, int FirstMatchLine);
