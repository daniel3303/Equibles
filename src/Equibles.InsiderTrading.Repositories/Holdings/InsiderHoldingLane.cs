namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>One person's reports of one vehicle in one share class, across filings.</summary>
internal readonly record struct InsiderHoldingLane(
    string Owner,
    string ShareClass,
    bool IsDirect,
    string Vehicle
);
