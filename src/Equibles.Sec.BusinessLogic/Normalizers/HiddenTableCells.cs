using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Text;

namespace Equibles.Sec.BusinessLogic.Normalizers;

internal sealed class HiddenTableCells(string source)
{
    private const string Whitespace = " \t\r\n\f";

    private static readonly Regex HiddenStyle = new(
        @"\A[ \t\r\n\f]*display[ \t\r\n\f]*:[ \t\r\n\f]*none[ \t\r\n\f]*(?:;[ \t\r\n\f]*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // AngleSharp merges duplicate attributes. Check only the opening tag at the parser's
    // offset so a second style or span cannot pass as a single declaration.
    private static readonly Regex OpeningTag = new(
        """\G<t[dh](?:[ \t\r\n\f]+(style|colspan|rowspan)[ \t\r\n\f]*=[ \t\r\n\f]*(?:"[^"<>]*"|'[^'<>]*'|[0-9]+)){1,3}[ \t\r\n\f]*/?>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly Regex PositiveSpan = new(@"\A(?:[1-9][0-9]{0,2}|1000)\z");

    private readonly List<(IElement Cell, int Offset)> _cells = [];

    // The creation callback runs before attributes are set. Saving just cell offsets
    // avoids retaining source tokens for every element in a filing.
    public void RecordPosition(IElement element, TextPosition position)
    {
        if (element.LocalName is "td" or "th")
            _cells.Add((element, position.Index));
    }

    // Stripping XBRL can leave a previously occupied cell empty. Recheck only the same
    // elements that qualified before any transformation.
    public void KeepOriginalCandidates() =>
        _cells.RemoveAll(item => !IsEligible(item.Cell, item.Offset));

    public void Remove()
    {
        foreach (var (cell, offset) in _cells)
            if (IsEligible(cell, offset))
                cell.Remove();
    }

    private bool IsEligible(IElement cell, int offset)
    {
        if (
            cell.GetAttribute("style") is not { } style
            || !HiddenStyle.IsMatch(style)
            || !Ascii.IsValid(style)
            || cell.ParentElement?.LocalName != "tr"
            || cell.Closest("table") == null
            || !cell.Owner.Contains(cell)
            || offset < 0
            || offset >= source.Length
        )
            return false;

        foreach (var child in cell.ChildNodes)
            if (child is not IText text || !text.Data.AsSpan().Trim(Whitespace).IsEmpty)
                return false;

        foreach (var attribute in cell.Attributes)
            if (
                attribute.Name != "style"
                && (
                    attribute.Name is not ("rowspan" or "colspan")
                    || !PositiveSpan.IsMatch(attribute.Value)
                )
            )
                return false;

        var tag = OpeningTag.Match(source, offset);
        return tag.Success
            && Ascii.IsValid(tag.ValueSpan)
            && tag.Groups[1].Captures.Count == cell.Attributes.Length;
    }
}
