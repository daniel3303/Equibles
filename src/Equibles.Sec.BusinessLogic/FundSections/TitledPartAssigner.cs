using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// Gives each line to the fund whose title it stands under. Neighbouring title lines are read as one, so the fund's
/// name, the statement's and the date may come in any order, and a list of funds never opens a part for its last one.
/// </summary>
internal sealed class TitledPartAssigner(
    List<FundReportLine> lines,
    int[] owners,
    FundTitleReader titles
)
{
    private const int None = -1;
    private const int MaxLegendTitleLookbehind = 16;

    private static readonly Regex PageMarker = new(
        "page[0-9]",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    private int _open = None;
    private int _openedAt;

    private int _note;
    private int _noteAt = None;
    private bool _inSharedNotes;

    private bool _onlyTable;
    private bool _tableSeen;

    public void Assign()
    {
        for (var index = 0; index < lines.Count; )
        {
            var line = lines[index];
            CloseWhereSharedNotesResume(index);

            if (line.Kind == FundReportLineKind.Title)
            {
                CloseUnderUndeclaredName(index);
                index = ReadTitle(index);
                continue;
            }

            if (line.Kind == FundReportLineKind.Legend)
                ReadLegend(index);
            else if (line.Kind is FundReportLineKind.SharedColumns or FundReportLineKind.FormItem)
                Close(index);
            else if (line.Kind == FundReportLineKind.NumberedPage)
            {
                if (line.Funds[0] != _open)
                    Close(index);
            }
            else
                CloseUnderUndeclaredName(index);
            index++;
        }
        Open(lines.Count, None);
    }

    private void Open(int at, int fund)
    {
        Array.Fill(owners, _open, _openedAt, at - _openedAt);
        _openedAt = at;
        _open = fund;
        _onlyTable = false;
    }

    private void Close(int at)
    {
        if (_open != None)
            Open(at, None);
    }

    private void CloseUnderUndeclaredName(int index)
    {
        if (
            _open != None
            && lines[index].UndeclaredName is { } name
            && !titles.IsPieceOf(_open, name)
        )
            Close(index);
    }

    private void CloseWhereSharedNotesResume(int index)
    {
        var line = lines[index];

        // A numbered note that goes on from one before the fund's title: the shared notes resume after a passage
        // about that fund.
        if (line.Note is { } number)
        {
            var goesOn = _note > 0 && number == _note + 1;
            if (goesOn && _noteAt < _openedAt && line.Kind != FundReportLineKind.Title)
                Close(index);
            if (goesOn || number == 1)
                (_note, _noteAt, _inSharedNotes) = (number, index, _open == None);
        }
        if (line.OpensPart || line.Kind is FundReportLineKind.Legend or FundReportLineKind.FormItem)
            _inSharedNotes = false;

        // Within shared notes a fund's name heads its table. The prose after that table is every fund's again.
        if (!_onlyTable)
            return;
        if (line.InTable)
            _tableSeen = true;
        else if (_tableSeen && line.Kind == FundReportLineKind.Other)
            Close(index);
    }

    private void ReadLegend(int index)
    {
        var fund = lines[index].Funds.Count == 1 ? lines[index].Funds[0] : None;
        if (fund == _open)
            return;
        Open(fund == None ? index : Math.Max(_openedAt, TitleAbove(index, fund)), fund);
    }

    private int ReadTitle(int start)
    {
        var end = EndOfTitle(start);
        var named = Named(start, end);

        // The open fund's running footer can stand immediately above the next fund's opening title.
        if (
            named.Count > 1
            && named[0] == _open
            && TrySkipClosingFooter(start, end, out var nextStart)
        )
        {
            start = nextStart;
            named = Named(start, end);
        }

        if (named.Count > 1)
            Open(start, None);
        else if (named.Count == 1 && named[0] != _open)
        {
            Open(start, named[0]);
            _onlyTable = _inSharedNotes && FirstPart(start, end) == None;
            _tableSeen = false;
        }
        else if (named.Count == 0 && FirstPart(start, end) is var part and not None)
            Close(part);
        return end;
    }

    private bool TrySkipClosingFooter(int start, int end, out int nextStart)
    {
        nextStart = start;
        var footer = lines[start];
        if (
            _open == None
            || footer.OpensPart
            || footer.Funds.Count != 1
            || footer.Funds[0] != _open
            || !HasBody(_openedAt, start)
        )
            return false;

        var split = start + 1;
        while (split < end && lines[split].Kind == FundReportLineKind.Blank)
            split++;
        if (
            split >= end
            || lines[split].OpensPart
            || lines[split].Funds is not [var next]
            || next == _open
        )
            return false;

        var remaining = Named(split, end);
        if (remaining.Count != 1 || remaining[0] != next)
            return false;

        var isPageFooter = PageMarker.IsMatch(footer.Key) && !PageMarker.IsMatch(lines[split].Key);
        var isRepeatedBanner =
            !titles.IsName(footer.Key)
            && footer.TickerFund == null
            && HasEarlierTitleKey(_openedAt, start, footer.Key);
        if (!isPageFooter && !isRepeatedBanner)
            return false;

        nextStart = split;
        return true;
    }

    private bool HasBody(int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            if (lines[index].Kind is not (FundReportLineKind.Title or FundReportLineKind.Blank))
                return true;
        }
        return false;
    }

    private bool HasEarlierTitleKey(int from, int to, string key)
    {
        for (var index = from; index < to; index++)
        {
            if (lines[index].Kind == FundReportLineKind.Title && lines[index].Key == key)
                return true;
        }
        return false;
    }

    private int FirstPart(int start, int end) =>
        Enumerable.Range(start, end - start).FirstOrDefault(index => lines[index].OpensPart, None);

    private int EndOfTitle(int start)
    {
        var end = start + 1;
        var last = start;
        while (end < lines.Count)
        {
            if (lines[end].Kind == FundReportLineKind.Title)
            {
                last = end++;
                continue;
            }
            if (lines[end].Kind == FundReportLineKind.Blank)
            {
                end++;
                continue;
            }

            // A list of funds can hold one whose name the header writes differently. It must not cut the list in two,
            // or the fund after it would take everything that follows.
            var next = end + 1;
            while (next < lines.Count && lines[next].Kind == FundReportLineKind.Blank)
                next++;
            if (
                next == lines.Count
                || !lines[end].IsShort
                || lines[next].Kind != FundReportLineKind.Title
                || lines[last].Funds.Count == 0
                || lines[next].Funds.Count == 0
                || lines[next].Funds.SequenceEqual(lines[last].Funds)
            )
                break;
            end = next;
        }
        return end;
    }

    // A legend names its fund in full where the title above it may set the name over two lines.
    private int TitleAbove(int legend, int fund)
    {
        var start = legend;
        var floor = Math.Max(_openedAt, legend - MaxLegendTitleLookbehind);
        for (var above = legend - 1; above >= floor; above--)
        {
            var line = lines[above];
            if (line.InTable)
                break;
            if (line.Kind == FundReportLineKind.Blank)
                continue;
            if (!IsLegendTitleLine(line, fund))
                break;
            start = above;
        }
        return start;
    }

    private bool IsLegendTitleLine(FundReportLine line, int fund) =>
        line.Kind switch
        {
            FundReportLineKind.Title => !line.OpensPart
                && !line.NamesOtherThan(fund)
                && titles.IsPieceOf(fund, line.Key),
            FundReportLineKind.Other => line.IsTitleText
                && (line.UndeclaredName == null || titles.IsPieceOf(fund, line.UndeclaredName))
                && titles.IsPieceOf(fund, line.Key),
            _ => false,
        };

    private List<int> Named(int start, int end) =>
        lines
            .GetRange(start, end - start)
            .Where(line => line.Kind == FundReportLineKind.Title)
            .SelectMany(line => line.Funds)
            .Distinct()
            .ToList();
}
