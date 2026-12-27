using Equibles.Finra.Data.Models;

namespace Equibles.Finra.BusinessLogic.Models;

public sealed record OtcDailyListEvidence(
    OtcDailyListCoverage Coverage,
    long? Generation,
    string Digest,
    DateOnly? VerifiedThrough,
    IReadOnlyList<FinraDailyListEntry> Candidates,
    IReadOnlyList<FinraDailyListObservation> PendingReconciliations
);
