namespace Equibles.Core.Contracts;

/// <summary>What a payment's type is, and how much of its amount is special.</summary>
/// <param name="Type">The type of the whole payment.</param>
/// <param name="SpecialAmountPerShare">
/// The special part of the payment's amount, in its currency: zero for a regular payment, the whole
/// amount for a special one, the part for a mixed one, and null only while the type is unknown.
/// </param>
public sealed record StatedDividendType(DividendType Type, decimal? SpecialAmountPerShare)
{
    public static readonly StatedDividendType Unknown = new(DividendType.Unknown, null);
}
