namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What the handover rules need of one registrant's own filing list on EDGAR.</summary>
/// <param name="From">
/// The day the list was read back to; <see cref="DateOnly.MinValue"/> when it was read to its start.
/// </param>
/// <param name="Through">The last day the read covers.</param>
/// <param name="FirstPeriodicOn">Its first annual or quarterly report; null when there is none.</param>
public sealed record RegistrantFilingList(
    string Cik,
    DateOnly From,
    DateOnly Through,
    IReadOnlyCollection<DateOnly> EightKs,
    IReadOnlyCollection<DateOnly> Bankruptcies,
    IReadOnlyCollection<DateOnly> SuccessionNotices,
    IReadOnlyCollection<DateOnly> Exits,
    DateOnly? FirstPeriodicOn
);
