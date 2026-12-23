using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// The words that may stand beside a fund's name in a title without changing which fund it names: the parts of a fund
/// report that Regulation S-X and Form N-CSR prescribe, dates, page numbers and where the shares are listed.
/// Everything is matched on <see cref="FundTitleKey"/>.
/// </summary>
internal static class FundReportWords
{
    // The parts of a report. One of these over no fund's name opens a part shared by all funds.
    private const string Part =
        "statements?of(?:assets(?:and)?liabilities|operations|(?:changesin)?netassets|cashflows?|financialcondition)"
        + "|(?:schedules?|portfolios?|summary|summaries)of(?:portfolio)?(?:investments?|holdings)"
        + "|schedules?of(?:open|purchased|written|sold|short|futures|forward|foreign|currency|exchange|options?|swaps?"
        + "|swaptions?|total|return|credit|default|interest|rate|reverse|repurchase|agreements?|securities|contracts?|and)+"
        + "|financialhighlights|financialstatements"
        + "|notesto(?:the)?(?:consolidated)?(?:financialstatements|(?:schedules?|portfolios?)ofinvestments)"
        + "|reportofindependentregisteredpublicaccountingfirm|tableofcontents|contents"
        + "|(?:additional|other|supplemental|general|federal(?:income)?tax|tax)information"
        + "|(?:trustees|directors)andofficers|(?:shareholder|fund)?expenseexamples?|glossary(?:ofterms)?|privacy(?:policy|notice)";

    private const string Neutral =
        "[0-9]+|january|february|march|april|may|june|july|august|september|october|november|december"
        + "|continued|contd|concluded|unaudited|audited|consolidated|condensed|annual|semi|quarterly|tailored|core|summary"
        + "|shareholders?|stockholders?|reports?|updated?|page|the|a|of|and|or|for|to|from|through|at|as|on|in|by"
        + "|six|twelve|months?|years?|periods?|days?|ended|ending|fiscal|since|commencementofoperations|inception|date"
        + "|class|shares?|funds?|etfs?|tickers?|symbols?|principal|us|listing|listed|exchanges?|traded"
        + "|nasdaq|nyse|arca|cboe|bzx|bats|newyork|stock|global|market|inc|llc"
        // The notice Form N-1A requires beside the title when a fund changed during the period.
        + "|thisreportdescribes(?:material)?changestothefundthatoccurredduringthereportingperiod";

    private static readonly Regex Words = new(
        $"^(?:{Part}|{Neutral})*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    private static readonly Regex Parts = new(
        $"^(?:{Neutral})*(?:{Part})(?:{Part}|{Neutral})*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    // A board's review of the advisory contracts runs on in its own words.
    private static readonly Regex Reviews = new(
        "^(?:(?:board|considerations?|approval|disclosure|basisfor|statement)[a-z]{0,80}agreements?(?:unaudited)?$)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    private static readonly Regex Items = new(
        "^item[0-9]{1,2}(?:[a-z]|$)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    /// <summary>The same words and a fund's own: its classes and tickers.</summary>
    public static Regex With(IEnumerable<string> own) =>
        new(
            $"^(?:{string.Join('|', own.Select(Regex.Escape).Append(Part).Append(Neutral))})*$",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
        );

    public static bool Only(string key) => Words.IsMatch(key);

    public static bool OpensPart(string key) => Parts.IsMatch(key) || Reviews.IsMatch(key);

    /// <summary>An item of Form N-CSR. Each covers the whole filing until a fund is named again.</summary>
    public static bool IsFormItem(string key) => Items.IsMatch(key);
}
