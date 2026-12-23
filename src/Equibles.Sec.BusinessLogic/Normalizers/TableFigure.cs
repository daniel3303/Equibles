using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.Normalizers;

internal static class TableFigure
{
    // A figure as filings print it: grouped digits or a decimal, signed by parentheses, a dash or a
    // currency sign, or a lone dash for nil. A bare four-digit year is a header, never a figure.
    private static readonly Regex Figure = new(
        @"^\(?[-−–]?\$?\s?(?:\d{1,3}(?:,\d{3})*(?:\.\d+)?|\d+\.\d+)\)?%?$|^[-−–—]$",
        RegexOptions.Compiled
    );

    public static bool IsMatch(string cellText) => Figure.IsMatch(cellText);
}
