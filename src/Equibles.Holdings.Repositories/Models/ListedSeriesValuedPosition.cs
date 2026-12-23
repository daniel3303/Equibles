namespace Equibles.Holdings.Repositories.Models;

/// <summary>One 13F common-share row of a listed series with the value its filer stated.</summary>
public sealed class ListedSeriesValuedPosition
{
    public Guid HoldingId { get; init; }
    public string AccessionNumber { get; init; }
    public long Shares { get; init; }
    public long? FiledValue { get; init; }
}
