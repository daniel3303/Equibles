namespace Equibles.Integrations.Lse.Models;

// One publication of the instrument list: the workbook's own as-at date and stated count travel with it.
public sealed class LseInstrumentList
{
    public Uri PageUrl { get; set; }
    public Uri SourceUrl { get; set; }
    public DateOnly PublishedOn { get; set; }
    public DateOnly AsAt { get; set; }
    public int StatedCount { get; set; }
    public DateTime CapturedAt { get; set; }
    public List<LseInstrument> Instruments { get; set; } = [];
    public LseReceiptObservations ReceiptObservations { get; set; }
}

public sealed record LseReceiptObservations(string Sheet, LseInstrumentList List, string ReadError);
