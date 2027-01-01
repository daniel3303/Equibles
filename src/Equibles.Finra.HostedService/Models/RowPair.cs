namespace Equibles.Finra.HostedService.Models;

/// <summary>Two listings' rows of one dataset and date.</summary>
public class RowPair<TRow>
{
    public Guid LeftListingId { get; init; }
    public Guid RightListingId { get; init; }
    public DateOnly Date { get; init; }
    public TRow Left { get; init; }
    public TRow Right { get; init; }
}
