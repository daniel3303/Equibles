using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// One filing of a family, an original Form 3, 4 or 5 or an amendment of it, with the rows it
/// reports. A row's <see cref="InsiderTransaction.ReportedPricePerShare"/> holds its filed price.
/// </summary>
public sealed record InsiderFamilyFiling(
    string AccessionNumber,
    DateOnly FilingDate,
    bool IsAmendment,
    bool DeclaresNoSecurities,
    IReadOnlyList<InsiderTransaction> Rows
);

/// <summary>
/// An earlier row an amendment restated. <paramref name="Amended"/> is null where several rows of
/// one trade key were replaced together, as the filings do not say which became which.
/// </summary>
public sealed record InsiderRowReplacement(
    InsiderTransaction Original,
    InsiderTransaction Amended,
    bool CorrectsDayOrCode
);
