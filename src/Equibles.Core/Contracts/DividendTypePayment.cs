namespace Equibles.Core.Contracts;

/// <summary>
/// A stored payment whose type is asked for. The currency and amount let a reader refuse a type that
/// was stated for another version of the payment.
/// </summary>
public sealed record DividendTypePayment(
    Guid Id,
    DateOnly ExDate,
    string Currency,
    decimal AmountPerShare
);
