namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// What is known of one filing's share classes. A total without a class says nothing by itself: only a filing read with
/// its XBRL dimensions can show that it states none.
/// </summary>
/// <param name="IsRead">The filing's own XBRL was read, dimensions included.</param>
/// <param name="StatesClasses">It states a count or earnings per share for a class of stock.</param>
public sealed record ShareCountFiling(
    string Accession,
    DateOnly Filed,
    bool IsRead,
    bool StatesClasses
);
