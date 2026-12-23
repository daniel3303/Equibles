using System.Globalization;

namespace Equibles.Integrations.Sec.Models;

public class CompanyMetadata
{
    public string Cik { get; set; }

    /// <summary>SEC's registrant name for the CIK (submissions "name").</summary>
    public string Name { get; set; }

    public string EntityType { get; set; }

    /// <summary>
    /// SEC's 4-digit Standard Industrial Classification code, or null/blank for
    /// filers SEC never classified. Distinguishes pooled investment vehicles
    /// (commodity pools 6221, investment offices 6722/6726, asset-backed 6189)
    /// from operating companies.
    /// </summary>
    public string Sic { get; set; }

    /// <summary>The CIK EDGAR's reply names, which a caller can compare with the one it asked for.</summary>
    public string FilerCik { get; set; }

    public string SicDescription { get; set; }

    /// <summary>SEC's filer status, e.g. "Large accelerated filer"; blank for filers without one.</summary>
    public string Category { get; set; }

    /// <summary>EDGAR's state-or-country code for the place of incorporation, e.g. "DE" or "A0"; blank when SEC records none.</summary>
    public string StateOfIncorporation { get; set; }

    /// <summary>EDGAR's state-or-country code for the business address, e.g. "CA" or "L2"; null when SEC records none.</summary>
    public string BusinessStateOrCountry { get; set; }

    /// <summary>Filing date of the newest annual report (10-K, 10-KT, 20-F or 40-F) among the recent filings; null when none is listed.</summary>
    public DateOnly? LatestAnnualReportFiledOn { get; set; }

    /// <summary>The distinct period ends the annual reports among the recent filings close, newest first.</summary>
    public List<DateOnly> AnnualReportPeriodEnds { get; set; } = [];

    /// <summary>The period ends among them that an annual transition report (10-KT) closes, newest first.</summary>
    public List<DateOnly> TransitionAnnualReportPeriodEnds { get; set; } = [];

    /// <summary>The distinct period ends the quarterly reports among the recent filings close, newest first.</summary>
    public List<DateOnly> QuarterlyReportPeriodEnds { get; set; } = [];

    /// <summary>The period ends among them that a quarterly transition report (10-QT) closes, newest first.</summary>
    public List<DateOnly> TransitionQuarterlyReportPeriodEnds { get; set; } = [];

    /// <summary>The file number EDGAR indexes the newest 10-K or 10-Q under, from the recent filings; null when none is listed.</summary>
    public string PeriodicReportFileNumber { get; set; }

    /// <summary>Filing date of the newest N-54A (election to be regulated as a business development company) among the recent filings.</summary>
    public DateOnly? BdcElectionFiledOn { get; set; }

    /// <summary>Filing date of the newest N-54C (withdrawal of that election) among the recent filings.</summary>
    public DateOnly? BdcWithdrawalFiledOn { get; set; }

    /// <summary>The newest successor-issuer report (Form 8-K12B, 8-K12G3 or 8-K15D5) among the recent filings; null when none is listed.</summary>
    public SuccessorRegistration SuccessorRegistration { get; set; }

    /// <summary>True when EDGAR pages older filings out of the recent list, so the recent list is not the whole history.</summary>
    public bool HasArchivedFilings { get; set; }

    public List<string> Exchanges { get; set; } = [];

    /// <summary>
    /// SEC's raw current fiscal year-end as a 4-character "MMDD" string
    /// (e.g. "0928" for Apple). Null/blank when the filer never reported one.
    /// </summary>
    public string FiscalYearEnd { get; set; }

    public string Website { get; set; }

    /// <summary>
    /// Month (1-12) parsed from <see cref="FiscalYearEnd"/>, or null when the
    /// value is missing or not a valid calendar MMDD date.
    /// </summary>
    public int? FiscalYearEndMonth => ParseFiscalYearEnd().Month;

    /// <summary>
    /// Day of month parsed from <see cref="FiscalYearEnd"/>, or null when the
    /// value is missing or not a valid calendar MMDD date.
    /// </summary>
    public int? FiscalYearEndDay => ParseFiscalYearEnd().Day;

    // Memoised against the trimmed source so the common
    // "read Month then read Day" access pattern parses once, and a re-set of
    // FiscalYearEnd re-parses (this is a deserialisation DTO).
    private string _parsedSource;
    private (int? Month, int? Day) _parsed;

    /// <summary>
    /// Parses the SEC "MMDD" fiscal year-end string. Returns (null, null) for
    /// anything that is not exactly four digits forming a real calendar date
    /// (1-12 month and a day that exists in that month, Feb 29 allowed) — SEC
    /// occasionally emits blanks or malformed values, and a silently wrong
    /// month would corrupt every downstream fiscal-quarter calculation while a
    /// bogus day (e.g. "0931") would persist a date that does not exist.
    /// </summary>
    private (int? Month, int? Day) ParseFiscalYearEnd()
    {
        var value = FiscalYearEnd?.Trim();
        if (_parsedSource == value)
        {
            return _parsed;
        }

        _parsedSource = value;
        _parsed = Compute(value);
        return _parsed;

        static (int? Month, int? Day) Compute(string value)
        {
            if (
                value is not { Length: 4 }
                || !int.TryParse(
                    value.AsSpan(0, 2),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var month
                )
                || !int.TryParse(
                    value.AsSpan(2, 2),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var day
                )
                || month is < 1 or > 12
                // Leap year (2000) so a legitimate Feb-29 fiscal year-end is
                // accepted; Feb-30, Sep-31, Apr-31, etc. are rejected.
                || day < 1
                || day > DateTime.DaysInMonth(2000, month)
            )
            {
                return (null, null);
            }

            return (month, day);
        }
    }

    public bool IsOperatingCompany =>
        string.Equals(EntityType, "operating", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when SEC's submissions document lists at least one real stock exchange.
    /// Subsidiaries that file with the SEC but aren't separately listed have an empty
    /// or OTC-only exchanges list, which is the strongest signal that they don't own
    /// the public ticker they share with their parent.
    /// </summary>
    public bool IsListed =>
        Exchanges.Any(e =>
            !string.IsNullOrWhiteSpace(e)
            && !string.Equals(e, "OTC", StringComparison.OrdinalIgnoreCase)
        );
}
