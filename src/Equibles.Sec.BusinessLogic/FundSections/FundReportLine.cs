namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>One line of a filing's stored text and what it says about whose text it is.</summary>
internal sealed class FundReportLine(int start, FundReportLineKind kind)
{
    public int Start { get; } = start;
    public FundReportLineKind Kind { get; set; } = kind;
    public string Key { get; init; } = "";
    public IReadOnlyList<int> Funds { get; set; } = [];
    public bool HasFigure { get; init; }
    public bool IsShort { get; init; }
    public bool IsTitleText { get; init; }
    public bool OpensPart { get; set; }
    public bool IsTitleRow { get; init; }
    public bool InTable { get; set; }
    public int Page { get; init; }
    public int? Note { get; set; }
    public int? TickerFund { get; init; }

    /// <summary>The fund one cell of the row names, whatever else the row holds.</summary>
    public int? CellFund { get; init; }

    /// <summary>See <see cref="UndeclaredTitle"/>.</summary>
    public string UndeclaredName { get; set; }

    public bool NamesOtherThan(int fund) =>
        Funds.Any(named => named != fund) || (CellFund is { } one && one != fund);
}
