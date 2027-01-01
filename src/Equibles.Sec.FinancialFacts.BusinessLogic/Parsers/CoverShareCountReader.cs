using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Reads the number of a cover share count under the exact rules of its tag. The fact parser takes a figure it can make
/// sense of; a count kept as proof has to be stated: a registered format its text fits, a whole scale, and a unit that
/// is <c>xbrli:shares</c> by namespace.
/// </summary>
internal static partial class CoverShareCountReader
{
    // Past the digits a decimal holds, a scale is a typing error.
    private const int MaxScale = 28;

    // The most digits a decimal holds, though not every number of that length.
    private const int MaxDigits = 29;

    /// <summary>
    /// The number and its precision; a null fact when the tag states none, such as "None" in words.
    /// <c>IsValid</c> is false when the tag cannot be read as written.
    /// </summary>
    public static (bool IsValid, ParsedXbrlFact Fact) Read(IElement element, XbrlNameScope names)
    {
        var text = element.TextContent.Trim();
        var format = element.GetAttribute("format");
        string digits;
        if (string.IsNullOrWhiteSpace(format))
            digits = PlainNumber().IsMatch(text) ? text : null;
        else
        {
            if (names.Read(element, format) is not { } name)
                return (false, null);
            if (SecTransformations().IsMatch(name.Namespace))
                return (name.Local == "numwordsen" && NoNumber().IsMatch(text), null);
            if (!StandardTransformations().IsMatch(name.Namespace))
                return (false, null);
            digits = name.Local switch
            {
                "numdotdecimal" or "num-dot-decimal" => DotDecimal().IsMatch(text)
                    ? Grouping().Replace(text, "").Replace(",", "")
                    : null,
                "numcommadecimal" or "num-comma-decimal" => CommaDecimal().IsMatch(text)
                    ? Grouping().Replace(text, "").Replace(".", "").Replace(',', '.')
                    : null,
                "fixed-zero" or "zerodash" or "numdash" => "0",
                _ => null,
            };
        }

        // A count is never negative, so a sign is a mistake in the tag as much as a scale that is no whole number.
        if (digits == null || element.GetAttribute("sign") != null)
            return (false, null);
        if (
            !TryReadWhole(element.GetAttribute("scale"), out var scale)
            || scale is < -MaxScale or > MaxScale
        )
            return (false, null);
        if (
            !TryScale(digits, scale, out var value)
            || !TryReadPrecision(element.GetAttribute("decimals"), out var decimals)
        )
            return (false, null);
        return (true, new ParsedXbrlFact { Value = value, Decimals = decimals });
    }

    private static bool TryReadWhole(string text, out int whole)
    {
        whole = 0;
        return text == null
            || int.TryParse(
                text.Trim(),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out whole
            );
    }

    private static bool TryReadPrecision(string text, out int? decimals)
    {
        decimals = text?.Trim() == "INF" ? int.MaxValue : null;
        if (text == null || decimals != null)
            return true;
        if (!TryReadWhole(text, out var whole))
            return false;
        decimals = whole;
        return true;
    }

    // Moves the decimal point over the digits as printed. A decimal rounds what it cannot hold, down to zero, both when
    // it is parsed and when it is divided; a number it cannot hold exactly is refused here instead.
    private static bool TryScale(string digits, int scale, out decimal value)
    {
        value = 0m;
        var point = digits.IndexOf('.');
        var fractionLength = point < 0 ? 0 : digits.Length - point - 1;
        var significant = digits.Replace(".", "").TrimStart('0');
        var trimmed = significant.TrimEnd('0');
        if (trimmed.Length == 0)
            return true;
        // value = trimmed * 10^exponent, with no zero left to move.
        var exponent = scale - fractionLength + significant.Length - trimmed.Length;
        if (exponent < -MaxScale || trimmed.Length + Math.Max(exponent, 0) > MaxDigits)
            return false;
        var whole = trimmed + new string('0', Math.Max(exponent, 0));
        if (!decimal.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            return false;
        var bits = decimal.GetBits(value);
        value = new decimal(bits[0], bits[1], bits[2], false, (byte)Math.Max(-exponent, 0));
        return true;
    }

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    // Thousands are grouped by one separator throughout or not at all.
    [GeneratedRegex(
        @"^(?:[0-9]+|[0-9]{1,3}([,\u0020\u00A0\u202F\u2009])[0-9]{3}(?:\1[0-9]{3})*)(?:\.[0-9]+)?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DotDecimal();

    [GeneratedRegex(
        @"^(?:[0-9]+|[0-9]{1,3}([.\u0020\u00A0\u202F\u2009])[0-9]{3}(?:\1[0-9]{3})*)(?:,[0-9]+)?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex CommaDecimal();

    [GeneratedRegex(@"[\u0020\u00A0\u202F\u2009]", RegexOptions.CultureInvariant)]
    private static partial Regex Grouping();

    [GeneratedRegex(
        "^(?:none|no|nil|zero)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase
    )]
    private static partial Regex NoNumber();

    [GeneratedRegex(
        @"^http://www\.xbrl\.org/inlineXBRL/transformation/[0-9]{4}-[0-9]{2}-[0-9]{2}$",
        RegexOptions.CultureInvariant
    )]
    internal static partial Regex StandardTransformations();

    [GeneratedRegex(
        @"^http://www\.sec\.gov/inlineXBRL/transformation/[0-9]{4}-[0-9]{2}-[0-9]{2}$",
        RegexOptions.CultureInvariant
    )]
    internal static partial Regex SecTransformations();
}
