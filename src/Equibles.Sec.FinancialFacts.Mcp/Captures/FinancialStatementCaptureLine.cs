namespace Equibles.Sec.FinancialFacts.Mcp.Captures;

// One printed statement line. Concept is the alias GetFinancialFact reads the same line through, null for a line the
// filer states that no alias names; Basis is the printed Reported, Derived quarter, Derived quarter (as first
// filed), Derived, Sum of reported parts or, for a figure a host calculated, its FactCalculation.Basis (before the
// stand-in's own where the line has both), or the Basis of a noted figure (Fact.Noted), which is printed and never
// computed with; empty for a figure a host states that no one filing states.
public sealed record FinancialStatementCaptureLine(
    string Label,
    string Concept,
    string Basis,
    FinancialFactCaptureRow Fact
);
