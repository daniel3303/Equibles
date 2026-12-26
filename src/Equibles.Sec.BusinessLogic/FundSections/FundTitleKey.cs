using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// Reduces a line to its lower-case letters and digits. Reports set one fund's name in capitals, across bold runs, with
/// or without its trademark sign, or glued to the next word; the header's form of the name differs again. All of
/// those have the same key.
/// </summary>
internal static class FundTitleKey
{
    // Images, link targets, footnote marks and a ticker in brackets are not words of the name.
    private static readonly Regex Markup = new(
        @"!\[[^\]]*\]\([^)]*\)|\]\([^)]*\)|\^[^\^]{1,40}\^|\((?:R|TM|SM)\)|(?-i:\([A-Z]{3,5}\))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    public static string Of(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return "";
        line = WithoutMarkup(line);

        var key = new StringBuilder(line.Length);
        foreach (var character in line)
        {
            if (char.IsLetterOrDigit(character))
                key.Append(char.ToLowerInvariant(character));
            else if (character == '&')
                key.Append("and");
        }
        return key.ToString();
    }

    public static string WithoutMarkup(string line) =>
        line.AsSpan().ContainsAny('(', '^') ? Markup.Replace(line, " ") : line;
}
