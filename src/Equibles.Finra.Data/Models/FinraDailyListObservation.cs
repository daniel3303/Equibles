namespace Equibles.Finra.Data.Models;

public sealed record FinraDailyListObservation(
    string SourceId,
    string PayloadDigest,
    bool MissingFromCapture = false
);
