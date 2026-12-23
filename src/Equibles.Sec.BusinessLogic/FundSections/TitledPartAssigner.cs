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
        if (
            line.OpensPart
            || line.Kind is FundReportLineKind.Legend or FundReportLineKind.FormItem
        )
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

        // The open fund's name first is the foot of its last page, when another name follows.
        if (named.Count > 1 && named[0] == _open)
        {
            while (!lines[start].Funds.Any(fund => fund != _open))
                start++;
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

    private int FirstPart(int start, int end) =>
        Enumerable
            .Range(start, end - start)
            .FirstOrDefault(index => lines[index].OpensPart, None);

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
        for (var above = legend - 1; above >= 0; above--)
        {
            var line = lines[above];
            if (line.Kind == FundReportLineKind.Blank)
                continue;
            if (
                line.InTable
                || line.Kind == FundReportLineKind.PageBreak
                || !titles.IsPieceOf(fund, line.Key)
            )
                break;
            start = above;
        }
        return start;
    }

    private List<int> Named(int start, int end) =>
        lines
            .GetRange(start, end - start)
            .Where(line => line.Kind == FundReportLineKind.Title)
            .SelectMany(line => line.Funds)
            .Distinct()
            .ToList();
}
