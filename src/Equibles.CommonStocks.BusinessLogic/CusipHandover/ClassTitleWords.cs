using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The words of a title that say nothing of which class it is. A tracking stock shares its letter with
/// its siblings and only a name tells them apart, so any word that is not here leaves the class unread.
/// </summary>
internal static partial class ClassTitleWords
{
    private static readonly FrozenSet<string> Securities = Words(
        "COMMON COM COMM COMN CMN ORDINARY ORD ORDI SHARE SHARES SHS SH SHR SHRS STOCK STOCKS STK "
            + "CAPITAL CAP EQUITY CS UNIT UNITS UT UTS ADS ADSS ADR ADRS RECEIPT RECEIPTS RCPT RCPTS "
            + "CERTIFICATE CERTIFICATES CERT CTF CTFS INTEREST INTERESTS"
    );

    private static readonly FrozenSet<string> Generic = Words(
        "NEW ADDED DELETED NPV AS OF THE AND EACH PER AN IN BY WITH REIT REGISTERED REG "
            + "BENEFICIAL BENEFICIARY BEN BENEF INT INTS PROPRIETARY PROP TRUST TR LIMITED LTD LT "
            + "PARTNER PARTNERS PARTNERSHIP PARTN PARTNERSHP PTN PTNR PRTNR LP REPRESENTING REPRESENTS "
            + "REPRESENT REP RP MEMBERSHIP LLC"
    );

    // Elsewhere these are parts of names.
    private static readonly FrozenSet<string> OfReceipts = Words(
        "AMERICAN AMERN GLOBAL DEPOSITARY DEPOSITORY DEP SPONSORED SPONSORD SPONS SPON UNSPONSORED "
            + "EVIDENCED"
    );

    // They set a class apart from the common one, and a letter beside them says which.
    private static readonly FrozenSet<string> NeedingALetter = Words(
        "VOTING VTG VOTE VOTES NON NONVOTING SUBORDINATE SUBORDINATED SUBORD SUB MULTIPLE MULT SUPER "
            + "FOUNDER FOUNDERS EXCHANGEABLE EXCH CONVERTIBLE CONV"
    );

    // What a lowercase "a" follows when it is the article.
    private static readonly FrozenSet<string> BeforeAnArticle = Words(
        "OF IN EACH REPRESENTING REPRESENTS WITH"
    );

    /// <summary>Takes out what a title says of amounts and of rights attached to the share.</summary>
    /// <param name="folded">In the letters of the title, which tell the article from a class.</param>
    public static string WithoutClauses(string folded, bool isReceipt)
    {
        var rest = Replace(folded, ParValue(), _ => " ; ");
        if (isReceipt)
            rest = Replace(rest, SharesPerReceipt(), _ => " EACH ");
        rest = Replace(
            rest,
            AttachedRights(),
            match =>
                match.Groups["attached"].Success || match.Groups["purchase"].Success
                    ? " ; "
                    : match.Value
        );
        return Replace(rest, SubShare(), _ => "SHARE");
    }

    /// <summary>Whether every word left beside the class is known to say nothing of it.</summary>
    /// <param name="rest">The title without its clauses and without the class itself.</param>
    /// <param name="designator">The class; empty when the title names none.</param>
    public static bool IsGeneric(string rest, string designator, bool isReceipt)
    {
        var isSecurity = false;
        string before = null;
        foreach (Match match in Word().Matches(rest))
        {
            var stated = Possessive()
                .Replace(match.Value.Trim('\'', '.'), string.Empty)
                .Replace(".", string.Empty);
            if (stated.Length == 0)
                continue;
            var word = stated.ToUpperInvariant();
            if (Securities.Contains(word))
                isSecurity = true;
            else if (
                !(
                    Generic.Contains(word)
                    || isReceipt && OfReceipts.Contains(word)
                    || designator.Length > 0 && NeedingALetter.Contains(word)
                    || stated == "a" && (before == null || BeforeAnArticle.Contains(before))
                    // "Class A Common Stock (A Shares)"
                    || stated == designator && !char.IsDigit(word[0])
                )
            )
                return false;
            before = word;
        }
        return isSecurity || designator.Length > 0;
    }

    private static string Replace(string text, Regex pattern, MatchEvaluator with)
    {
        var rest = new System.Text.StringBuilder();
        var from = 0;
        // Uppercase text has the same length, so the matches are places in the title as stated.
        foreach (Match match in pattern.Matches(text.ToUpperInvariant()))
        {
            var replaced = with(match);
            rest.Append(text, from, match.Index - from);
            if (replaced == match.Value)
                rest.Append(text, match.Index, match.Length);
            else
                rest.Append(replaced);
            from = match.Index + match.Length;
        }
        return Spaces().Replace(rest.Append(text, from, text.Length - from).ToString(), " ").Trim();
    }

    private static FrozenSet<string> Words(string words) =>
        words.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"[\w.']+")]
    private static partial Regex Word();

    [GeneratedRegex(@"'[sS]\z")]
    private static partial Regex Possessive();

    [GeneratedRegex(" +")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\bSUB-SHARES?\b|\bSUB SHARES?(?= CERTIFICATES?\b)")]
    private static partial Regex SubShare();

    // One letter before a currency sign is no part of it: "COM A $0.01 PAR" names a class.
    private const string Currency =
        @"(?:U\.?S\.?|USD|HKD|HK|EUR|EUROS?|GBP|CHF|CAD|AUD|NZD|SGD|JPY|YEN|RMB|CNY|NIS|ILS|SEK|DKK|NOK"
        + @"|KRW|WON|BRL|INR|RS|TWD|NT|MXN|IDR|RUPIAH|ZAR)";
    private const string Money =
        @"(?:(?:"
        + Currency
        + @"\.? ?)?[$€£¥]|"
        + Currency
        + @"\b\.?|(?<![A-Z])"
        + Currency
        + @"(?=[.\d]))";
    private const string Amount = @"(?=[.,]?\d)(?:\d{1,3}(?:,\d{3})+|\d+)?(?:[.,]\d+)?(?![\d/])";
    private const string Coin = @"(?: ?(?:¢|CENTS?\b|PENCE\b|" + Currency + @"\b)|(?<=\d)P\b)";
    private const string PerShare =
        @"(?: (?:PER|EACH) (?:COMMON |ORDINARY |CAPITAL )?(?:SHARES?|SHS?|UNITS?)\b| EACH\b)?";
    private const string Par = @"(?:PAR|STATED|NOMINAL|NOM)\b\.?(?: VAL(?:UE)?\b\.?)?";

    // An amount goes only with the words that say what it is: "COM 1" may be a class. A bare number
    // before "PAR" is not one either, since "SER 1 PAR" names the class.
    [GeneratedRegex(
        @"\b(?:NO|WITHOUT|NIL|ZERO) (?:PAR|STATED|NOMINAL)\b(?: OR (?:PAR|STATED|NOMINAL))?(?: VAL(?:UE)?\b\.?)?"
            + PerShare
            + @"|\b"
            + Par
            + @"(?: OF| IS)?[ :=]*(?:"
            + Money
            + " ?)?"
            + Amount
            + Coin
            + "?"
            + PerShare
            + @"|(?<![\w.])(?:"
            + Money
            + " ?"
            + Amount
            + Coin
            + "?|"
            + Amount
            + Coin
            + @"|(?=\d*[.,]\d)"
            + Amount
            + ")[ ,]*"
            + Par
            + PerShare
            + @"|\b(?:PAR(?: VAL(?:UE)?\b\.?)?|(?:STATED|NOMINAL|NOM) VAL(?:UE)?)\b"
            + PerShare
            + @"|\bOF (?:"
            + Money
            + " ?"
            + Amount
            + Coin
            + "?|"
            + Amount
            + Coin
            + @") EACH\b"
    )]
    private static partial Regex ParValue();

    private const string Count =
        @"(?:ONE|TWO|THREE|FOUR|FIVE|SIX|SEVEN|EIGHT|NINE|TEN|TWELVE|FIFTEEN|TWENTY|THIRTY|FORTY|FIFTY"
        + @"|HUNDRED|HALF|THIRD|QUARTER|FOURTH|FIFTH|EIGHTH|TENTH|TWENTIETH|HUNDREDTH)";

    [GeneratedRegex(
        @"\b(?:REPRESENTING|REPRESENTS|REPRESENT|REP|RP|EACH)(?: AN?)? "
            + @"(?:(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?(?:/\d[\d,]*(?:TH|RD|ND)?)?|"
            + Count
            + "(?:[- ]"
            + Count
            + @")*)\b(?: ?\([\d,./]+\))?(?: OF(?: ONE| AN?)\b)?"
    )]
    private static partial Regex SharesPerReceipt();

    // Rights that belong to the share, at the end of its title. "Common Stock and Rights" can be both.
    [GeneratedRegex(
        @"[ ,(]*\b(?:(?<attached>INCLUDING)|AND|(?:TOGETHER )?WITH)\b(?: THE| ITS)?"
            + @"(?: (?<attached>ASSOCIATED|ATTACHED|RELATED|ACCOMPANYING))?(?: (?:PREFERRED|PREFERENCE|COMMON))?"
            + @"(?: (?:STOCK|SHARES?))?(?<purchase> PURCHASE)? RIGHTS?\b(?<attached> ATTACHED)?(?: THERETO)?[ ).;,]*\z"
    )]
    private static partial Regex AttachedRights();
}
