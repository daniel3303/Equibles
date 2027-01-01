namespace Equibles.TestSupport;

/// <summary>
/// The lines year-end earnings releases print around revenue and net income of the fourth quarter and the
/// full year, as filed. Lines the figures path does not need are left out.
/// </summary>
public static class YearEndFigureReleases
{
    /// <summary>Bank of America, 14 January 2026: the statement of income, columns named by quarter.</summary>
    public const string BankOfAmerica = """
        | Bank of America Corporation and Subsidiaries | | | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- |
        | Consolidated Statement of Income | | | | | | | |
        | (In millions, except per share information) | | | | | | | |
        | | Year Ended December 31 | | Fourth Quarter 2025 | Third Quarter 2025 | Second Quarter 2025 | First Quarter 2025 | Fourth Quarter 2024 |
        | | 2025 | 2024 | | | | | |
        | Net interest income | | | | | | | |
        | Interest income | 138,566 | 146,607 | 34,261 | 35,366 | 34,873 | 34,066 | 35,977 |
        | Net interest income | 60,096 | 56,060 | 15,750 | 15,233 | 14,670 | 14,443 | 14,359 |
        | Total noninterest income | 53,001 | 49,796 | 12,617 | 13,807 | 12,773 | 13,804 | 12,116 |
        | Total revenue, net of interest expense | 113,097 | 105,856 | 28,367 | 29,040 | 27,443 | 28,247 | 26,475 |
        | Net income | 30,509 | 26,973 | 7,647 | 8,332 | 7,170 | 7,360 | 6,806 |
        | Preferred stock dividends | 1,454 | 1,629 | 328 | 429 | 291 | 406 | 266 |
        | Net income applicable to common shareholders | 29,055 | 25,344 | 7,319 | 7,903 | 6,879 | 6,954 | 6,540 |
        | Per common share information | | | | | | | |
        | Diluted earnings | 3.81 | 3.19 | 0.98 | 1.04 | 0.90 | 0.89 | 0.83 |
        """;

    /// <summary>The same release: revenue again under the same label, on a tax-equivalent basis.</summary>
    public const string BankOfAmericaTaxEquivalent = """
        | Bank of America Corporation and Subsidiaries | | | | | | | | | | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | Supplemental Financial Data | | | | | | | | | | | | | | |
        | (Dollars in millions) | | | | | | | | | | | | | | |
        | | Year Ended December 31 | | | | Fourth Quarter 2025 | | Third Quarter 2025 | | Second Quarter 2025 | | First Quarter 2025 | | Fourth Quarter 2024 | |
        | | 2025 | | 2024 | | | | | | | | | | | |
        | FTE basis data (1) | | | | | | | | | | | | | | |
        | Net interest income | 60,705 | | 56,679 | | 15,915 | | 15,387 | | 14,815 | | 14,588 | | 14,513 | |
        | Total revenue, net of interest expense | 113,706 | | 106,475 | | 28,532 | | 29,194 | | 27,588 | | 28,392 | | 26,629 | |
        | Net interest yield | 2.01 % | % | 1.95 % | % | 2.08 % | % | 2.01 % | % | 1.94 % | % | 1.99 % | % | 1.97 % | % |
        | Efficiency ratio | 61.32 | | 62.75 | | 61.11 | | 59.39 | | 62.28 | | 62.59 | | 63.04 | |
        """;

    /// <summary>Occidental Petroleum, 18 February 2026: "Qtr 4" beside "TY" under a year of its own.</summary>
    public const string Occidental = """
        | | 2024 | | | | | 2025 | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | Qtr 1 | Qtr 2 | Qtr 3 | Qtr 4 | TY | Qtr 1 | Qtr 2 | Qtr 3 | Qtr 4 | TY |
        | REVENUES AND OTHER INCOME | | | | | | | | | | |
        | Net sales | | | | | | | | | | |
        | Oil & Gas | 4,915 | 5,469 | 5,697 | 5,624 | 21,705 | 5,683 | 5,009 | 5,404 | 4,806 | 20,902 |
        | Midstream & Marketing | 78 | 257 | 399 | 152 | 886 | 173 | 390 | 265 | 451 | 1,279 |
        | Eliminations | (146) | (146) | (141) | (139) | (572) | (152) | (141) | (150) | (145) | (588) |
        | Total | 4,847 | 5,580 | 5,955 | 5,637 | 22,019 | 5,704 | 5,258 | 5,519 | 5,112 | 21,593 |
        | Interest, dividends and other income | 37 | 45 | 63 | 47 | 192 | 53 | 48 | 60 | 58 | 219 |
        | Total | 4,883 | 5,653 | 5,939 | 5,720 | 22,195 | 5,738 | 5,301 | 5,613 | 5,423 | 22,075 |
        | COSTS AND OTHER DEDUCTIONS | | | | | | | | | | |
        | Oil and gas lease operating expense | 1,161 | 1,179 | 1,207 | 1,191 | 4,738 | 1,217 | 1,135 | 1,174 | 1,155 | 4,681 |
        | Total | 4,405 | 4,519 | 4,789 | 5,217 | 18,930 | 4,675 | 4,737 | 4,773 | 4,838 | 19,023 |
        | INCOME FROM CONTINUING OPERATIONS | 507 | 946 | 900 | 513 | 2,866 | 830 | 338 | 706 | 233 | 2,107 |
        | Discontinued operations, net of taxes | 381 | 224 | 240 | (633) | 212 | 115 | 130 | 136 | (119) | 262 |
        | NET INCOME (LOSS) | 888 | 1,170 | 1,140 | (120) | 3,078 | 945 | 468 | 842 | 114 | 2,369 |
        | Less: Net income attributable to noncontrolling interest | — | (8) | (7) | (7) | (22) | (9) | (10) | (12) | (12) | (43) |
        | NET INCOME (LOSS) ATTRIBUTABLE TO COMMON STOCKHOLDERS | 718 | 992 | 964 | (297) | 2,377 | 766 | 288 | 661 | (68) | 1,647 |
        | EARNINGS PER SHARE | | | | | | | | | | |
        | DILUTED EARNINGS PER COMMON SHARE | 0.75 | 1.03 | 0.98 | (0.30) | 2.44 | 0.77 | 0.26 | 0.65 | (0.07) | 1.61 |
        """;

    /// <summary>Global Payments, 18 February 2026: revenue of the continuing business.</summary>
    public const string GlobalPayments = """
        | | Three Months Ended | | | | | | Year Ended | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | December 31, | | | | | | December 31, | | | | | |
        | | 2025 | | 2024 | | % Change | | 2025 | | 2024 | | % Change | |
        | Revenues | $ | 1,896,765 | $ | 1,898,345 | \(0.1\) | % | $ | 7,705,878 | $ | 7,735,970 | \(0.4\) | % |
        | Operating expenses: | | | | | | | | | | | | |
        | Cost of service | 557,343 | | 505,608 | | 10.2 | % | 2,113,381 | | 2,033,471 | | 3.9 | % |
        | Income from continuing operations | 168,577 | | 515,675 | | | | 1,128,676 | | 1,358,983 | | | |
        | Income from discontinued operations,net of tax | 68,005 | | 82,608 | | | | 327,371 | | 285,170 | | | |
        | Net income | 236,582 | | 598,283 | | \(60.5\) | % | 1,456,047 | | 1,644,153 | | \(11.4\) | % |
        | Less: Net income attributable to noncontrolling interests | \(19,058\) | | \(31,110\) | | \(38.7\) | % | \(55,940\) | | \(73,788\) | | \(24.2\) | % |
        | Net income attributable to Global Payments | $ | 217,524 | $ | 567,173 | \(61.6\) | % | $ | 1,400,107 | $ | 1,570,365 | \(10.8\) | % |
        """;

    /// <summary>Sun Communities, 2026: a marina business sold in the year, on a header shorter than its rows.</summary>
    public const string SunCommunities = """
        | | Quarter Ended December 31, | | | | Year Ended December 31, | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | 2025 | | 2024 | | % Change | | 2025 | | 2024 | | % Change | |
        | Revenues | | | | | | | | | | | | |
        | Home sales | 70.9 | | 88.2 | | \(19.6\) | % | 333.8 | | 369.9 | | \(9.8\) | % |
        | Total Revenues | 515.2 | | 514.6 | | 0.1 | % | 2,306.1 | | 2,260.5 | | 2.0 | % |
        | Total Expenses | 509.9 | | 743.5 | | \(31.4\) | % | 2,534.3 | | 2,413.6 | | 5.0 | % |
        | Net Income / \(Loss\) from Continuing Operations | 119.6 | | \(241.5\) | | N/M | | 0.6 | | 32.9 | | \(98.2\) | % |
        | Income from discontinued operations, net\(a\) | 11.0 | | 10.5 | | 4.8 | % | 1,429.6 | | 74.2 | | N/M | |
        | Net Income / \(Loss\) | 130.6 | | \(231.0\) | | N/M | | 1,430.2 | | 107.1 | | N/M | |
        | Less: Income / \(loss\) attributable to noncontrolling interests | 5.6 | | \(9.8\) | | N/M | | 56.4 | | 5.3 | | N/M | |
        | Net Income / \(Loss\) Attributable to SUI Common Shareholders | $ | 121.9 | $ | \(224.4\) | N/M | | $ | 1,361.2 | $ | 89.0 | N/M | |
        """;

    /// <summary>Mechanics Bancorp, 30 January 2026: the quarter before stands between the two columns.</summary>
    public const string Mechanics = """
        | | Quarter Ended | | | | | | Year Ended | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | \(dollars in thousands, except per share amounts\) | December 31, 2025 | | September 30, 2025 | | December 31, 2024 | | December 31, 2025 | | December 31, 2024 | |
        | INTEREST INCOME | | | | | | | | | | |
        | Total interest income | 255,138 | | 204,888 | | 176,852 | | 811,764 | | 735,718 | |
        | Net interest income | 181,465 | | 145,670 | | 128,400 | | 585,718 | | 519,169 | |
        | NONINTEREST INCOME \(LOSS\) | | | | | | | | | | |
        | Total noninterest income \(loss\) | 78,521 | | 109,778 | | 18,535 | | 222,905 | | \(139,120\) | |
        | NET INCOME | $ | 124,302 | $ | 55,161 | $ | 51,663 | $ | 265,739 | $ | 28,999 |
        | Basic earnings per share | | | | | | | | | | |
        | Class A common stock | $ | 0.54 | $ | 0.25 | $ | 0.24 | $ | 1.22 | $ | 0.14 |
        """;
}
