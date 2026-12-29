using System.Globalization;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The wording every surface uses for the debt section a report states on a holding
/// (<see cref="NportHolding.DebtSectionStated"/>). It returns plain text: each caller encodes it for
/// its own output, as it does any other filed text.
/// </summary>
public static class NportDebtTerms
{
    public const string ColumnTitle = "Debt terms";

    /// <summary>What a surface showing the column says about it.</summary>
    public const string Note =
        "Debt terms are what the fund's report states for each position as of its report date. The annualized rate is in percent, as filed. \"Default\" says whether the position is in default; \"arrears\" whether interest is in arrears or the issuer has legally deferred coupon payments; \"in kind\" whether any interest is paid in kind. Unknown means the report gives no usable answer, never no. Coupon None is the kind the report states, not a zero rate.";

    // Every digit a decimal can hold, so a filed rate is never rounded.
    private const string RateFormat = "0.############################";

    /// <summary>
    /// Whether the rows shown need the column: one states a debt section, or rows read as having
    /// none stand beside rows never read, which <see cref="UnreadNote"/> counts but cannot name.
    /// </summary>
    public static bool NeedsColumn(IReadOnlyCollection<NportHolding> shown) =>
        shown.Any(holding => holding.DebtSectionStated == true)
        || shown.Select(holding => holding.DebtSectionStated).Distinct().Count() > 1;

    /// <summary>
    /// One holding's terms, for example "maturity 2031-01-31, coupon Floating, annualized rate 10.88%,
    /// default N, arrears N, in kind N".
    /// </summary>
    public static string Describe(NportHolding holding)
    {
        if (holding.DebtSectionStated == null)
            return "not read";
        if (holding.DebtSectionStated == false)
            return "no debt section";
        if (
            holding.DebtMaturityDate == null
            && holding.DebtCouponKind == null
            && holding.DebtAnnualizedRate == null
            && holding.DebtInDefault == null
            && holding.DebtInterestInArrears == null
            && holding.DebtInterestPaidInKind == null
        )
            return "terms unavailable";

        var maturity = holding.DebtMaturityDate is { } date
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "unknown";
        var rate = holding.DebtAnnualizedRate is { } value
            ? value.ToString(RateFormat, CultureInfo.InvariantCulture) + "%"
            : "unknown";
        return $"maturity {maturity}, coupon {holding.DebtCouponKind ?? "unknown"}, annualized rate {rate}, "
            + $"default {Flag(holding.DebtInDefault)}, arrears {Flag(holding.DebtInterestInArrears)}, in kind {Flag(holding.DebtInterestPaidInKind)}";
    }

    /// <summary>
    /// What to say when the rows shown include some whose debt section was never looked for; null
    /// when every row was read. Unread rows look like any other, so silence would pass for "no debt".
    /// </summary>
    public static string UnreadNote(IReadOnlyCollection<NportHolding> shown)
    {
        var unread = shown.Count(holding => holding.DebtSectionStated == null);
        if (unread == 0)
            return null;
        var rows =
            unread == shown.Count
                ? "any of the rows shown"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"{unread} of the {shown.Count} rows shown"
                );
        return $"Loan and bond terms have not been read for {rows}, so an unread row may still be debt.";
    }

    private static string Flag(bool? value) =>
        value switch
        {
            true => "Y",
            false => "N",
            null => "unknown",
        };
}
