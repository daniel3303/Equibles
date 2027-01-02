using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.Mcp.Captures;

/// <summary>
/// One listed holding row. <see cref="Carried"/> marks a combined view's prior-quarter row and
/// <see cref="Withheld"/> one whose filer reported the newest quarter under confidential treatment.
/// <see cref="PercentOfTotal"/> is of the common shares 13F filers hold outright, null on an option row.
/// </summary>
public sealed record TopHoldersCaptureRow(
    Guid HoldingId,
    Guid HolderId,
    string Name,
    string Cik,
    long Shares,
    long Value,
    double? PercentOfTotal,
    DateOnly ReportDate,
    string ListedTicker,
    OptionType? OptionType,
    ShareType ShareType,
    HolderEntityType? EntityType,
    HolderStyleBand? StyleBand,
    bool Carried,
    bool Withheld
)
{
    /// <summary>The holder name on file, also used to build its canonical link.</summary>
    public string FiledName { get; init; } = Name;
}
