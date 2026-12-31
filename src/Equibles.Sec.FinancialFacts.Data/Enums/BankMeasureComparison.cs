namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>Whether annual bank revenue figures may be compared or added up, by what the filings prove of each.</summary>
public enum BankMeasureComparison
{
    /// <summary>Each is proven to be the same measure.</summary>
    Same = 1,

    /// <summary>One is proven net and another before interest expense.</summary>
    Changed = 2,

    /// <summary>
    /// One measure is not proven, and there is a reason to doubt it: a figure's own report contradicts both measures, or
    /// the bank's history holds both.
    /// </summary>
    Unconfirmed = 3,

    /// <summary>Not every measure is proven, and nothing filed gives a reason to doubt them.</summary>
    Unquestioned = 4,
}
