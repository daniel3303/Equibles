using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser.Tokens.Struct;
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

    // A mention in a longer or conflicting style can only rule a table out. Only HiddenStyle
    // can qualify a cell for removal.
    private static readonly Regex MentionsHidden = new(
        @"display(?:\s|/\*.*?\*/)*:(?:\s|/\*.*?\*/)*none",
        RegexOptions.IgnoreCase
            | RegexOptions.CultureInvariant
            | RegexOptions.Singleline
            | RegexOptions.NonBacktracking
    );

    private readonly record struct CellPosition(IElement Cell, IElement Row, int Column);

    private readonly Dictionary<IElement, int> _offsets = [];
    private readonly HashSet<int> _duplicateStyles = [];
    private int _lastStyleOffset = -1;
    private Dictionary<IElement, List<CellPosition>> _original;

    // AngleSharp discards later style attributes, which could be the ones hiding a cell or row.
    // Observe the attribute names before that happens without changing what the parser emits.
    public bool ObserveAttribute(ref StructHtmlToken token, ReadOnlyMemory<char> name)
    {
        if (name.Span.Equals("style", StringComparison.OrdinalIgnoreCase))
        {
            if (_lastStyleOffset == token.Position.Index)
                _duplicateStyles.Add(token.Position.Index);
            _lastStyleOffset = token.Position.Index;
        }
        return true;
    }

    public void RecordPosition(IElement element, TextPosition position)
    {
        if (position.Index == _lastStyleOffset && element.LocalName is "td" or "th" or "tr")
            _offsets[element] = position.Index;
    }

    public void KeepOriginalCandidates(IHtmlDocument document) =>
        _original = _offsets.Count == 0 ? [] : CandidatesByTable(document);

    // Removing only one side of a shared spacer shifts the figures. XBRL cleanup may empty
    // a cell, so both snapshots must agree on every hidden cell before any are removed.
    public void Remove(IHtmlDocument document)
    {
        if (_original.Count == 0)
            return;

        var current = CandidatesByTable(document);
        foreach (var (table, cells) in _original)
        {
            if (!current.TryGetValue(table, out var remaining) || !cells.SequenceEqual(remaining))
                continue;
            foreach (var item in cells)
                item.Cell.Remove();
        }
    }

    private Dictionary<IElement, List<CellPosition>> CandidatesByTable(IHtmlDocument document)
    {
        var groups = new Dictionary<IElement, List<CellPosition>>();
        var blocked = new HashSet<IElement>();
        // Count cells once per row, including visible ones, to detect moves within a row.
        var columns = new Dictionary<IElement, int>();
        foreach (var element in document.QuerySelectorAll("tr, td, th"))
        {
            var parent = element.ParentElement;
            var column = 0;
            if (element.LocalName != "tr")
            {
                column = columns.GetValueOrDefault(parent);
                columns[parent] = column + 1;
            }

            var offset = _offsets.GetValueOrDefault(element, -1);
            var duplicate = _duplicateStyles.Contains(offset);
            if (
                !duplicate
                && (
                    element.GetAttribute("style") is not { } style || !MentionsHidden.IsMatch(style)
                )
            )
                continue;

            var table = element.Closest("table");
            if (table == null || blocked.Contains(table))
                continue;
            if (duplicate || element.LocalName == "tr" || !IsEligible(element, offset))
            {
                blocked.Add(table);
                groups.Remove(table);
                continue;
            }

            if (!groups.TryGetValue(table, out var cells))
                groups[table] = cells = [];
            cells.Add(new CellPosition(element, parent, column));
        }
        return groups;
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
