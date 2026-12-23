namespace Equibles.Holdings.Repositories.Models;

public class Stock13FQuarterSummaryBatch
{
    public bool Supported { get; set; }
    public int Published { get; set; }
    public int Oversized { get; set; }
    public int Retired { get; set; }
    public int BooksProbed { get; set; }
    public int PositionLines { get; set; }
}
