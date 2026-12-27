namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>Why a company's shares outstanding differ from the count on its report's cover page.</summary>
public enum ShareCountCorrectionReason
{
    /// <summary>The cover page repeats the issued shares, so it counts the company's own shares too.</summary>
    OwnShares = 1,

    /// <summary>The cover page counts the shares that a company of the group holds.</summary>
    GroupHeldShares,

    /// <summary>The cover page counts the shares in an employee trust, which the company's own average leaves out.</summary>
    EmployeeTrust,

    /// <summary>The cover page leaves out a class of common stock that the balance sheet counts.</summary>
    ClassLeftOut,
}

/// <summary>
/// The count of a cover page, or of the balance sheet that stands in for it, and what the report proves it to hold
/// beyond, or lack of, the common stock of outside owners. Every count is on the split basis of the day it is stated for.
/// </summary>
/// <param name="Reason">Which proof changed the count.</param>
/// <param name="CoverShares">The common stock the report states.</param>
/// <param name="MovedShares">The shares taken off, or added.</param>
/// <param name="Shares">The common stock held by outside owners.</param>
/// <param name="IssuedShares">The issued shares the proof compared the cover page with, if any.</param>
/// <param name="BasicAverage">The basic average of the quarter that picked the count, if one did.</param>
public sealed record ShareCountCorrection(
    ShareCountCorrectionReason Reason,
    decimal CoverShares,
    decimal MovedShares,
    decimal Shares,
    decimal? IssuedShares = null,
    decimal? BasicAverage = null
);
