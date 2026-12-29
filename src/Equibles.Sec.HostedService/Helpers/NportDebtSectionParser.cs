using System.Globalization;
using System.Xml.Linq;
using Equibles.Sec.Data.Models;
using static Equibles.Sec.HostedService.Helpers.EdgarXmlSubmissionParser;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads a Form NPORT-P holding's <c>debtSec</c> (Item C.9) onto its row. A term is stored only when
/// the report states it once and in the form's own notation; anything else is left null, because a
/// repaired or guessed term would read like a filed one.
/// </summary>
internal static class NportDebtSectionParser
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd"];

    // The form's closed list. Free text or a mask such as "XXXX" is not a coupon kind.
    private static readonly HashSet<string> CouponKinds = new(StringComparer.Ordinal)
    {
        "Fixed",
        "Floating",
        "Variable",
        "None",
    };

    public static void Read(XElement holding, NportHolding row)
    {
        var sections = Els(holding, "debtSec").ToList();
        row.DebtSectionStated = sections.Count > 0;
        // Nothing says which of several sections describes the position.
        if (sections.Count != 1)
            return;

        var section = sections[0];
        row.DebtMaturityDate = ParseDate(Term(section, "maturityDt"), DateFormats);
        row.DebtCouponKind =
            Term(section, "couponKind") is { } kind && CouponKinds.Contains(kind) ? kind : null;
        row.DebtAnnualizedRate = Rate(Term(section, "annualizedRt"));
        row.DebtInDefault = Flag(Term(section, "isDefault"));
        row.DebtInterestInArrears = Flag(Term(section, "areIntrstPmntsInArrs"));
        row.DebtInterestPaidInKind = Flag(Term(section, "isPaidKind"));
    }

    // Null for a field stated twice, or holding elements where the form has plain text.
    private static string Term(XElement section, string name)
    {
        var fields = Els(section, name).Take(2).ToList();
        return fields is [{ HasElements: false } field] ? field.Value.Trim() : null;
    }

    private static bool? Flag(string value) =>
        value switch
        {
            "Y" => true,
            "N" => false,
            _ => null,
        };

    // Filers write 0.75 as ".75". Decimal parsing rounds what it cannot hold without saying so,
    // hence the digit-by-digit comparison with what was filed.
    private static decimal? Rate(string value) =>
        decimal.TryParse(
            value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var rate
        )
        && SignificantDigits(value)
            == SignificantDigits(rate.ToString(CultureInfo.InvariantCulture))
            ? rate
            : null;

    private static (string Whole, string Fraction) SignificantDigits(string number)
    {
        var parts = number.TrimStart('+', '-').Split('.');
        return (parts[0].TrimStart('0'), parts.Length > 1 ? parts[1].TrimEnd('0') : "");
    }
}
