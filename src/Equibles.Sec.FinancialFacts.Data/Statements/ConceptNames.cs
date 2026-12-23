using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A company line's name as the reported-parts rules match it: its tag and label with spaces and punctuation removed,
/// so "write-down", "write down" and "WriteDown" read alike.
/// </summary>
internal static class ConceptNames
{
    private static readonly Regex Separators = new(
        @"[\s\-_.,:;()/'’–—]",
        RegexOptions.CultureInvariant
    );

    public static string Squeezed(string name) => name == null ? "" : Separators.Replace(name, "");
}
