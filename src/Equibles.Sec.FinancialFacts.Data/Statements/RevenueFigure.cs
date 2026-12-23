namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One revenue figure as a reader shows it: the filing and exact period it is read from, and the tag it is read under.</summary>
public readonly record struct RevenueFigure(RevenueFiling Filing, Guid ConceptId);
