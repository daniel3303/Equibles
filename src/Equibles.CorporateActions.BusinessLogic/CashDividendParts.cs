using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// What one payment is made of: its kinds, the capital part they measure, and the part paid in shares, which is null
/// while the form of payment is open and zero where it is established as all cash. A payment can be established as cash
/// while its kinds are unknown. Rows, refusals and captures share these rules, so none of them loses a part.
/// </summary>
internal readonly record struct CashDividendParts(
    CashDividendKinds Kinds,
    decimal? ReturnOfCapital,
    decimal? InKind
)
{
    /// <summary>
    /// These parts after a source states the payment again. Without kinds it takes none back while the amount stands; an
    /// all-cash statement does replace a part in shares. Kinds without the form replace a part in shares, which they no
    /// longer name, and leave a payment established as cash.
    /// </summary>
    public CashDividendParts RestatedBy(CashDividendParts stated, bool amountChanged)
    {
        if (stated.Kinds == CashDividendKinds.None)
            return amountChanged || (stated.InKind == 0m && InKind > 0m)
                ? stated
                : this with
                {
                    InKind = stated.InKind ?? InKind,
                };
        return stated with
        {
            InKind = stated.InKind ?? (!amountChanged && InKind == 0m ? 0m : null),
        };
    }

    /// <summary>
    /// These parts on a row that keeps an amount a rounding source holds a fraction off the stated one: a payment that is
    /// all of one part stays so, and the parts never exceed the kept amount.
    /// </summary>
    public CashDividendParts Within(decimal keptAmount, decimal statedAmount)
    {
        var capital = Part(ReturnOfCapital, keptAmount, keptAmount, statedAmount);
        return this with
        {
            ReturnOfCapital = capital,
            InKind = Part(InKind, keptAmount, keptAmount - (capital ?? 0m), statedAmount),
        };
    }

    private static decimal? Part(
        decimal? part,
        decimal keptAmount,
        decimal room,
        decimal statedAmount
    ) =>
        part == null ? null
        : part == statedAmount ? keptAmount
        : Math.Min(part.Value, room);

    public static CashDividendParts Of(CapturedDividend dividend) =>
        new(dividend.Kinds, dividend.ReturnOfCapitalPerShare, dividend.InKindPerShare);

    public static CashDividendParts Of(CashDividend row) =>
        new(row.Kinds, row.ReturnOfCapitalPerShare, row.InKindPerShare);

    public static CashDividendParts Of(CashDividendRefusal refusal) =>
        new(refusal.Kinds, refusal.ReturnOfCapitalPerShare, refusal.InKindPerShare);
}
