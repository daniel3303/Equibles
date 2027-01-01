namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>A qualified name by what it stands for: its namespace and local name, whatever the prefix.</summary>
internal readonly record struct XbrlName(string Namespace, string Local);
