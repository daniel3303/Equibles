using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Reads the class a 13F filer states for a position. Those titles have at most 16 characters and a
/// vocabulary of their own ("COM", "SHS", "*W EXP 08/2027"), which 12(b) titles do not share.
/// </summary>
public static partial class FiledClassTitle
{
    // The first kind that matches wins: "COM CL A *W EXP" is a warrant.
    private static readonly (Regex Pattern, ListedSecurityType Kind)[] Kinds =
    [
        (Warrant(), ListedSecurityType.Warrants),
        (Right(), ListedSecurityType.Rights),
        (Unit(), ListedSecurityType.Units),
        (Preferred(), ListedSecurityType.PreferredShares),
        (Debt(), ListedSecurityType.DebtSecurities),
        (Common(), ListedSecurityType.CommonShares),
    ];

    /// <summary>The kind the title names; unknown when it names none or is an option on the security.</summary>
    public static ListedSecurityType Kind(string title)
    {
        var normalized = Normalize(title);
        return Option().IsMatch(normalized)
            ? ListedSecurityType.Unknown
            : Kinds.FirstOrDefault(kind => kind.Pattern.IsMatch(normalized)).Kind;
    }

    /// <summary>The class or series letter the title names; empty when it names none.</summary>
    public static string Letter(string title)
    {
        var match = ClassLetter().Match(Normalize(title));
        return match.Success ? match.Groups["letter"].Value : string.Empty;
    }

    private static string Normalize(string title) =>
        Whitespace().Replace((title ?? string.Empty).ToUpperInvariant(), " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(?:CALLS?|PUTS?|OPT(?:ION)?S?|EQUITY OPTION|LST EQUITY OPTION)\b")]
    private static partial Regex Option();

    [GeneratedRegex(@"^\*W\b|\bW(?:TS?|RTS?|ARRANTS?|NTS?)\b")]
    private static partial Regex Warrant();

    [GeneratedRegex(@"\bRIGHTS?\b|\bRTS?\b")]
    private static partial Regex Right();

    [GeneratedRegex(@"\bUNITS?(?: [0-9]|$)")]
    private static partial Regex Unit();

    [GeneratedRegex(@"PREFERRED|\bPREF(?:ERENCE|S)?\b|\bPFDS?\b")]
    private static partial Regex Preferred();

    [GeneratedRegex(@"\bNOTES?\b|\bDEB(?:T|ENTURES?)?\b|\bBONDS?\b|\bNT\b")]
    private static partial Regex Debt();

    // "UNIT" followed by anything but a number is partnership equity ("UNIT LTD PARTN").
    [GeneratedRegex(
        @"\bCOM(?:M|MON)?\b|\bCMN\b|\bORD(?:INARY)?\b|\bSHS?\b|\bSHARES?\b|\bCL(?:ASS)? ?[A-Z0-9]\b|\bSER(?:IES)? [A-Z0-9]\b|\bAD[RS]S?\b|\bSTOCKS?\b|\bCS\b|\bUNIT"
    )]
    private static partial Regex Common();

    [GeneratedRegex(
        @"\b(?:CL(?:ASS)?|SER(?:IES)?) ?(?<letter>[A-Z0-9](?:-[0-9])?)\b(?!\s*(?:PFD|PREF))"
    )]
    private static partial Regex ClassLetter();
}
