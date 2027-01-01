using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

// Legal issuer identity is independent of its securities and exchange listings.
[Index(nameof(LegalEntityIdentifier), IsUnique = true)]
public class EquityIssuer
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(500)]
    public string Name { get; set; }

    // Official source names aid discovery only; they never resolve issuer identity.
    [Required]
    public List<string> NameAliases { get; set; } = [];

    [MaxLength(2000)]
    public string Description { get; set; }

    [MaxLength(16)]
    public string Cik { get; set; }

    [MaxLength(20)]
    public string LegalEntityIdentifier { get; set; }

    public List<string> SecondaryCiks
    {
        get => field ?? [];
        set;
    } = [];

    [MaxLength(256)]
    public string Website { get; set; }

    public DateTime? WebsiteCheckedAt { get; set; }

    /// <summary>
    /// Website discovery rules version that last judged <see cref="Website"/>; an older value
    /// queues the stored website for its sources to re-check under their current rules.
    /// </summary>
    public int WebsiteDiscoveryVersion { get; set; }

    /// <summary>
    /// When a re-check's replacement website first failed the reachability probe; the stock
    /// is re-checked once more a day later, since a probe that could not run reads as a dead site.
    /// </summary>
    public DateTime? WebsiteRecheckProbeFailedAt { get; set; }

    /// <summary>
    /// When the stored website was last probed for liveness. Kept apart from
    /// <see cref="WebsiteCheckedAt"/>, which IR discovery reads as a new website to act on.
    /// </summary>
    public DateTime? WebsiteLivenessCheckedAt { get; set; }
    public int? FiscalYearEndMonth { get; set; }
    public int? FiscalYearEndDay { get; set; }

    /// <summary>
    /// When an already recorded <see cref="FiscalYearEndMonth"/> last changed, and the month it
    /// replaced as lanes read it (an early-January year end was read as December, so storing it
    /// as December is no change); both null while the first value stands. A year end filled in from
    /// the annual reports after statements were stored without one is stamped too, with no month
    /// before it until a source states one: the same month then stands as the one before, and the
    /// stamp stays. Lanes that stored labels under the replaced month read them to redo those labels.
    /// </summary>
    public DateTime? FiscalYearEndMonthChangedAt { get; set; }

    public int? FiscalYearEndMonthBeforeChange { get; set; }

    /// <summary>
    /// Whether the year end was filled in from the company's annual reports and no other source has
    /// stated one since.
    /// </summary>
    [NotMapped]
    public bool FiscalYearEndFromReports =>
        FiscalYearEndMonthChangedAt != null && FiscalYearEndMonthBeforeChange == null;

    /// <summary>
    /// Whether the company's fiscal years are placed by its own annual reports, no source having
    /// recorded a year end: one filled in from them, or calendars that changed over its history, which
    /// leave the year end blank. With no fixed end, only a strict filing label of zero qualifies.
    /// A recovered fixed end keeps its calendar even if newer reports disagree with its zero offset.
    /// </summary>
    [NotMapped]
    public bool FiscalYearsFromReports =>
        FiscalYearEndFromReports || FiscalYearEndMonth == null && FilingFiscalYearLabelOffset == 0;

    /// <summary>
    /// How the company names its fiscal year against the calendar year that year ends in: 0 when
    /// it names the year for the calendar year it ends in (a year ended January 2026 is fiscal
    /// 2026), -1 when it names it for the year it starts in (the same year is fiscal 2025), null
    /// while nothing settles it. Stored fiscal years always carry the year the
    /// period ends in; this only changes the label a reader sees (<see cref="Helpers.FiscalYearLabel"/>).
    /// </summary>
    public int? FiscalYearLabelOffset { get; set; }

    /// <summary>
    /// Who settled <see cref="FiscalYearLabelOffset"/>, a null one included. Null until the annual
    /// reports say anything, and on a row written before the source was recorded; both read as
    /// <see cref="FiscalYearNamingSource.AnnualReports"/>.
    /// </summary>
    public FiscalYearNamingSource? FiscalYearLabelOffsetSource { get; set; }

    /// <summary>
    /// What the newest annual reports alone say <see cref="FiscalYearLabelOffset"/> is, whoever
    /// settled the value readers use; null while those reports do not settle it.
    /// </summary>
    public int? FilingFiscalYearLabelOffset { get; set; }

    /// <summary>
    /// What most of the last seven annual reports say <see cref="FiscalYearLabelOffset"/> is, when
    /// a few carry a mistyped fiscal year. It only corroborates another source and never settles
    /// the naming alone.
    /// </summary>
    public int? FilingMajorityFiscalYearLabelOffset { get; set; }

    [MaxLength(8)]
    public string Sic { get; set; }

    [MaxLength(32)]
    public string EntityType { get; set; }

    // EDGAR state-or-country codes from the submissions header (decode with EdgarStateCodes);
    // null when SEC records none. Neither proves a home country alone: a US-incorporated
    // company can keep its principal offices abroad.
    [MaxLength(8)]
    public string StateOfIncorporation { get; set; }

    [MaxLength(8)]
    public string BusinessStateOrCountry { get; set; }

    // The file number EDGAR indexes the newest periodic report under, which can differ from
    // the number the report's cover states.
    [MaxLength(32)]
    public string PeriodicReportFileNumber { get; set; }

    /// <summary>
    /// True while the issuer's newest periodic report is one another company files for both of them, so the count
    /// and the figures that report states untagged are that company's. Null until a report's cover shows it.
    /// </summary>
    public bool? FilesAsCoRegistrant { get; set; }

    // Newest Form N-54A (election to be regulated as a business development company) and
    // N-54C (withdrawal of that election) seen in the filing index. Never cleared when an
    // old election leaves EDGAR's recent-filings list.
    public DateOnly? BdcElectionFiledOn { get; set; }
    public DateOnly? BdcWithdrawalFiledOn { get; set; }

    // When the whole filing history, archived pages included, was first read for those forms;
    // null while only the recent list has been read.
    public DateOnly? BdcHistoryReadOn { get; set; }

    // When EDGAR's submissions header was last checked for the fields above, including a check
    // that found the filer missing or its reply unreadable; null until first checked.
    public DateOnly? SecRegistrantProfileReadOn { get; set; }

    public Guid? IndustryId { get; set; }
    public virtual Industry Industry { get; set; }
    public virtual List<EquitySecurity> Securities { get; set; } = [];
    public virtual EquityIssuerPresentation Presentation { get; set; }

    [MaxLength(2000)]
    public string IdentitySourceUrl { get; set; }
}
