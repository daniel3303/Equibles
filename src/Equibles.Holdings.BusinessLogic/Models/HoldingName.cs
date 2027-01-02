namespace Equibles.Holdings.BusinessLogic.Models;

/// <summary>
/// The resolved presentation name for one 13F holding. <see cref="IsFund"/> is true when
/// <c>FundSecurities</c> classified the listing as a fund, including when the product name is
/// unproved and <see cref="Name"/> is null.
/// </summary>
public readonly record struct HoldingName(string Name, bool IsFund);
