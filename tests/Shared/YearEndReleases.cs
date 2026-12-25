namespace Equibles.TestSupport;

/// <summary>
/// The lines year-end earnings releases print around their earnings per share, as filed. Lines the
/// per-share reading does not use are left out.
/// </summary>
public static class YearEndReleases
{
    /// <summary>Caris Life Sciences, 26 February 2026: whole shares beside amounts in thousands.</summary>
    public const string Caris = """
        | \(amounts in thousands, except share and per share data\) | Three Months Ended December 31, |  |  |  | Years Ended December 31, |  |  |  |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        |  | 2025 |  | 2024 |  | 2025 |  | 2024 |  |
        | Net income \(loss\) | 81,957 |  | \(36,947\) |  | \(68,088\) |  | \(281,890\) |  |
        | Net income \(loss\) attributable to common shareholders | $ | 81,957 | $ | \(61,946\) | $ | \(537,957\) | $ | \(378,257\) |
        | Net income \(loss\) per share attributable to common shareholders: |  |  |  |  |  |  |  |  |
        | Basic | $ | 0.29 | $ | \(1.73\) | $ | \(3.22\) | $ | \(10.66\) |
        | Diluted | $ | 0.28 | $ | \(1.73\) | $ | \(3.22\) | $ | \(10.66\) |
        | Weighted-average shares used in computing net income \(loss\) per share attributable to common shareholders: |  |  |  |  |  |  |  |  |
        | Basic | 282,215,465 |  | 35,828,916 |  | 167,205,616 |  | 35,496,832 |  |
        | Diluted | 296,089,041 |  | 35,828,916 |  | 167,205,616 |  | 35,496,832 |  |
        """;

    /// <summary>Omada Health, 5 March 2026: the share counts stand in a table with no header.</summary>
    public const string Omada = """
        | Omada Health, Inc. |
        | --- |
        | Consolidated Statements of Operations and Comprehensive Loss |
        | \(in thousands, except per-share data\) |
        | \(unaudited\) ||  |  | Three Months Ended December 31, |  |  |  |  |  | Year Ended December 31, |  |  |  |  |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        |  | 2025 |  |  | 2024 |  |  | 2025 |  |  | 2024 |  |
        | Provision for income taxes |  | - |  |  | - |  |  | - |  |  | - |  |
        | Net income \(loss\) and comprehensive income \(loss\) |  | $ | 5,159 |  | $ | \(8,250\) |  | $ | \(12,778\) |  | $ | \(47,137\) |
        | Net income \(loss\) per share |  |  |  |  |  |  |  |  |  |  |  |  |
        | Basic |  | $ | 0.09 |  | $ | \(1.04\) |  | $ | \(0.35\) |  | $ | \(6.11\) |
        | Diluted |  | $ | 0.08 |  | $ | \(1.04\) |  | $ | \(0.35\) |  | $ | \(6.11\) |

        | Weighted-average shares outstanding |  |  |  |  |
        | --- | --- | --- | --- | --- |
        | Basic | 58,056 | 7,951 | 36,639 | 7,721 |
        | Diluted | 63,930 | 7,951 | 36,639 | 7,721 |
        """;

    /// <summary>Herc Holdings, 17 February 2026: shares and amounts in millions.</summary>
    public const string Herc = """
        | | Three Months Ended December 31, | | | | Year Ended December 31, | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | 2025 | | 2024 | | 2025 | | 2024 | |
        | Net income \(loss\) | $ | 24 | $ | \(46\) | $ | 1 | $ | 211 |
        | Weighted average shares outstanding: | | | | | | | | |
        | Basic | 33.3 | | 28.4 | | 31.3 | | 28.4 | |
        | Diluted | 33.4 | | 28.4 | | 31.4 | | 28.5 | |
        | Earnings \(loss\) per share: | | | | | | | | |
        | Basic | $ | 0.72 | $ | \(1.62\) | $ | 0.03 | $ | 7.43 |
        | Diluted | $ | 0.72 | $ | \(1.62\) | $ | 0.03 | $ | 7.40 |
        """;

    /// <summary>Lumentum, fiscal year ended 27 June 2026: each column dated in full.</summary>
    public const string Lumentum = """
        | | Three Months Ended | | | | Twelve Months Ended | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | June 27, 2026 | | June 28, 2025 | | June 27, 2026 | | June 28, 2025 | |
        | Net (loss) income (1) | $ | (7,161.7) | $ | 213.3 | $ | (6,935.1) | $ | 25.9 |
        | Net (loss) income per share: | | | | | | | | |
        | Basic | $ | (84.65) | $ | 3.06 | $ | (92.96) | $ | 0.38 |
        | Diluted | $ | (84.65) | $ | 2.96 | $ | (92.96) | $ | 0.37 |
        | Shares used to compute net (loss) income per share - common stock and preferred stock assuming conversion: | | | | | | | | |
        | Basic | 84.6 | | 69.6 | | 74.6 | | 69.0 | |
        | Diluted | 84.6 | | 72.0 | | 74.6 | | 69.6 | |
        """;

    /// <summary>SiTime, 4 February 2026: the quarter and the year are two statements.</summary>
    public const string SiTime = """
        | | Three months ended | | | | | |
        | --- | --- | --- | --- | --- | --- | --- |
        | | December 31, 2025 | | September 30, 2025 | | December 31, 2024 | |
        | | (in thousands, except per share data) | | | | | |
        | Net income (loss) | $ | 9,166 | $ | (8,014) | $ | (18,813) |
        | Net income (loss) per share attributable to common stockholders, basic | $ | 0.35 | $ | (0.31) | $ | (0.80) |
        | Net income (loss) per share attributable to common stockholders, diluted | $ | 0.34 | $ | (0.31) | $ | (0.80) |
        | Weighted-average shares used to compute basic net income (loss) per share | 26,201 | | 26,048 | | 23,467 | |
        | Weighted-average shares used to compute diluted net income (loss) per share | 27,070 | | 26,048 | | 23,467 | |

        SiTime Corporation Unaudited GAAP Condensed Consolidated Statements of Operations

        | | Year Ended | | | |
        | --- | --- | --- | --- | --- |
        | | December 31, 2025 | | December 31, 2024 | |
        | | (in thousands, except per share data) | | | |
        | Net loss | $ | (42,903) | $ | (93,601) |
        | Net loss per share attributable to common stockholders, basic | $ | (1.72) | $ | (4.05) |
        | Net loss per share attributable to common stockholders, diluted | $ | (1.72) | $ | (4.05) |
        | Weighted-average shares used to compute basic net loss per share | 24,967 | | 23,118 | |
        | Weighted-average shares used to compute diluted net loss per share | 24,967 | | 23,118 | |
        """;

    /// <summary>IonQ, 2025: basic times its shares is not the quarter's income (participating securities).</summary>
    public const string IonQ = """
        | | Three Months EndedDecember 31, | | | | | | Year EndedDecember 31, | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | 2025 | | | 2024 | | | 2025 | | | 2024 | | |
        | Net income \(loss\) | $ | 753,273 | | $ | \(201,998 | \) | $ | \(512,121 | \) | $ | \(331,647 | \) |
        | Net income \(loss\) attributable to IonQ, Inc. | $ | 753,667 | | $ | \(201,998 | \) | $ | \(510,378 | \) | $ | \(331,647 | \) |
        | Net income \(loss\) per share attributable to IonQ, Inc. common stockholders | | | | | | | | | | | | |
        | Basic | $ | 2.13 | | $ | \(0.93 | \) | $ | \(1.82 | \) | $ | \(1.56 | \) |
        | Diluted | $ | 1.93 | | $ | \(0.93 | \) | $ | \(1.82 | \) | $ | \(1.56 | \) |
        | Weighted average shares used in computing net income \(loss\) per share attributable to IonQ, Inc. common stockholders | | | | | | | | | | | | |
        | Basic | | 345,739,278 | | | 217,947,427 | | | 280,345,046 | | | 213,029,365 | |
        | Diluted | | 368,982,917 | | | 217,947,427 | | | 280,345,046 | | | 213,029,365 | |
        """;

    /// <summary>Rocket Companies, 26 February 2026: a highlights table, with no basic figure or share count.</summary>
    public const string Rocket = """
        |  | Q4-25 | Q4-24 | FY 25 | FY 24 |
        | --- | --- | --- | --- | --- |
        |  | \(Unaudited\) |  | \(Unaudited\) |  |
        | GAAP net income \(loss\) | $    68 | $    649 | $    \(234\) | $    636 |
        | Adjusted net income | $    316 | $    85 | $    628 | $    456 |
        | GAAP diluted earnings \(loss\) per share | $    0.02 | $    0.23 | $    \(0.05\) | $    0.21 |
        | Adjusted diluted earnings per share | $    0.11 | $    0.04 | $    0.28 | $    0.23 |
        """;

    /// <summary>NP, for the year 2025: the quarter's per-share rows of a reconciliation to adjusted figures.</summary>
    public const string AdjustedReconciliation = """
        | | Three Months Ended December 31, | | | | |
        | --- | --- | --- | --- | --- | --- |
        | \($ in thousands\) | 2025 | | 2024 | | Change % |
        | Adjusted diluted and basic earnings per share | | | | | |
        | Net income | $ | 4,343 | $ | 11,612 | \(62.6%\) |
        | Adjusted net income | $ | 15,335 | $ | 12,286 | 24.8% |
        | Weighted average Common Stock outstanding - Basic | 138,069,793 | | 93,350,000 | | |
        | Adjusted Weighted average Common Stock outstanding - Basic | 138,524,684 | | 135,200,000 | | |
        | Basic earnings \(loss\) per share | $ | 0.03 | $ | 0.06 | |
        | Adjusted basic earnings per share | $ | 0.11 | $ | 0.09 | 22.2% |
        """;

    /// <summary>Xponential Fitness, 29 February 2024: revenue by kind, then the total.</summary>
    public const string XponentialRevenue = """
        | | Three Months Ended | | | | | | | | | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | December 31, | | | | | | Years Ended December 31, | | | | | |
        | | 2023 | | | 2022 | | | 2023 | | | 2022 | | |
        | Revenue, net: | | | | | | | | | | | | |
        | Franchise revenue | $ | 39,091 | | $ | 32,158 | | $ | 143,615 | | $ | 115,286 | |
        | Equipment revenue | | 16,368 | | | 11,531 | | | 56,454 | | | 43,461 | |
        | Merchandise revenue | | 10,125 | | | 7,973 | | | 34,146 | | | 27,073 | |
        | Franchise marketing fund revenue | | 7,516 | | | 5,840 | | | 27,292 | | | 20,384 | |
        | Other service revenue | | 17,095 | | | 13,767 | | | 57,153 | | | 38,750 | |
        | Total revenue, net | | 90,195 | | | 71,269 | | | 318,660 | | | 244,954 | |
        | Costs of product revenue | | 17,012 | | | 12,269 | | | 57,979 | | | 47,220 | |
        | Net income \(loss\) | | \(9,075 | \) | | \(367 | \) | | \(1,713 | \) | | 2,875 | |
        """;

    /// <summary>Peoples Bancorp, 26 January 2021: a bank that prints no total of its revenue.</summary>
    public const string PeoplesRevenue = """
        | | Three Months Ended | | | | | | Year Ended | | | |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | | December 31, | | September 30, | | December 31, | | December 31, | | | |
        | | 2020 | | 2020 | | 2019 | | 2020 | | 2019 | |
        | Total interest income | $ | 37,923 | $ | 39,013 | $ | 42,289 | $ | 157,104 | $ | 170,095 |
        | Total interest expense | 3,615 | | 3,894 | | 7,168 | | 18,181 | | 29,257 | |
        | Net interest income | 34,308 | | 35,119 | | 35,121 | | 138,923 | | 140,838 | |
        | Net interest income after provision for credit losses | 41,585 | | 30,391 | | 33,985 | | 112,669 | | 138,334 | |
        | Other non-interest income | 1,352 | | 534 | | 452 | | 2,745 | | 2,565 | |
        | Total non-interest income | 16,501 | | 16,770 | | 17,163 | | 63,672 | | 64,274 | |
        | Total non-interest expense | 33,250 | | 34,315 | | 33,521 | | 133,695 | | 137,250 | |
        | Net income | $ | 20,573 | $ | 10,210 | $ | 14,860 | $ | 34,767 | $ | 53,695 |
        """;
}
