using System.Text.RegularExpressions;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Data;

/// <summary>
/// One spelling of the holder a row names. Filers write the same vehicle as "by HCWG LLC." and "HCWG
/// LLC" from one filing to the next, and number a footnote inside the name, so matching an amendment
/// to its original and reading their positions both compare this form.
/// </summary>
public static partial class InsiderOwnershipNature
{
    [GeneratedRegex(
        @"\b(?:SEE\s+)?FOOT\s?NOTES?\b(?:[\s,()#&]*(?:AND\s+)?F?\d{1,2}\b\)?)*|\(\s*F?\d{1,2}\s*\)",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Footnotes();

    [GeneratedRegex(@"[.'’]", RegexOptions.CultureInvariant)]
    private static partial Regex InsideWords();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex BetweenWords();

    /// <summary>
    /// The name without case, spacing, punctuation, a leading "by" and footnote references; empty when
    /// the text names no holder.
    /// </summary>
    public static string Normalize(string nature)
    {
        if (string.IsNullOrWhiteSpace(nature))
            return string.Empty;
        var text = Footnotes().Replace(nature.ToUpperInvariant(), " ");
        text = BetweenWords().Replace(InsideWords().Replace(text, string.Empty), " ").Trim();
        return text == "BY" ? string.Empty
            : text.StartsWith("BY ", StringComparison.Ordinal) ? text[3..]
            : text;
    }

    /// <summary>
    /// Whether the row says who holds the shares. Indirect rows that only point at a footnote can be
    /// several vehicles under one text.
    /// </summary>
    public static bool NamesHolder(InsiderTransaction row) =>
        row.OwnershipNature == OwnershipNature.Direct
        || Normalize(row.NatureOfOwnership).Length > 0;
}
