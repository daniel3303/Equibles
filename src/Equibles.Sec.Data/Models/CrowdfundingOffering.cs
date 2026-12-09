using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One Regulation Crowdfunding notice (Form C and its follow-ups), keyed by accession number. Every
/// notice of one offering carries the offering's SEC file number (020-…), so amendments, progress
/// updates, annual reports, a termination of reporting and a withdrawal all join their offering
/// through <see cref="FileNumber"/>. Amendments and progress updates restate the offering, so a
/// reader counts an offering once through the notice flagged <see cref="IsLatestNotice"/>.
/// </summary>
[Index(nameof(AccessionNumber), IsUnique = true)]
[Index(nameof(FileNumber), nameof(FilingDate))]
[Index(nameof(FilerCik), nameof(FilingDate))]
[Index(nameof(EquityIssuerId), nameof(FilingDate))]
[Index(nameof(IsLatestNotice), nameof(FilingDate))]
public class CrowdfundingOffering
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>The EDGAR form: C, C/A, C-U, C-AR, C-AR/A, C-TR or C-W.</summary>
    [MaxLength(32)]
    public DocumentType FormType { get; set; }

    public DateOnly FilingDate { get; set; }

    /// <summary>The offering's SEC file number (e.g. "020-37538"), shared by every notice of it.</summary>
    [MaxLength(20)]
    public string FileNumber { get; set; }

    /// <summary>The issuer's CIK without leading zeros.</summary>
    [MaxLength(16)]
    public string FilerCik { get; set; }

    /// <summary>Set only when the filer is an issuer the platform already holds.</summary>
    public Guid? EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>
    /// True on the newest notice that states the offering's terms (C, C/A or C-U) of its file
    /// number; false on every older one and on annual reports, terminations and withdrawals.
    /// </summary>
    public bool IsLatestNotice { get; set; }

    /// <summary>
    /// The filing date of the issuer's withdrawal (Form C-W), set on the latest notice of a
    /// withdrawn offering so a list of latest notices shows it; null while the offering stands.
    /// </summary>
    public DateOnly? WithdrawnOn { get; set; }

    [MaxLength(512)]
    public string IssuerName { get; set; }

    /// <summary>Legal form as filed, e.g. "Corporation" or "Limited Liability Company".</summary>
    [MaxLength(256)]
    public string LegalForm { get; set; }

    /// <summary>State or country of organization as filed, e.g. "DE".</summary>
    [MaxLength(64)]
    public string Jurisdiction { get; set; }

    public DateOnly? DateOrganized { get; set; }

    [MaxLength(128)]
    public string City { get; set; }

    /// <summary>State or country of the issuer's address as filed, e.g. "FL".</summary>
    [MaxLength(64)]
    public string StateOrCountry { get; set; }

    [MaxLength(512)]
    public string Website { get; set; }

    /// <summary>The funding portal or broker-dealer running the offering.</summary>
    [MaxLength(512)]
    public string IntermediaryName { get; set; }

    /// <summary>The intermediary's CIK without leading zeros.</summary>
    [MaxLength(16)]
    public string IntermediaryCik { get; set; }

    /// <summary>Security category as filed, e.g. "Common Stock", "Debt" or "Other".</summary>
    [MaxLength(128)]
    public string SecurityType { get; set; }

    /// <summary>The filer's own description when the category is "Other", e.g. "SAFE".</summary>
    [MaxLength(512)]
    public string SecurityDescription { get; set; }

    public decimal? SecuritiesOffered { get; set; }

    /// <summary>Price per security in US dollars.</summary>
    public decimal? Price { get; set; }

    /// <summary>The target offering amount in US dollars.</summary>
    public decimal? TargetAmount { get; set; }

    /// <summary>The most the issuer will accept in US dollars when oversubscribed.</summary>
    public decimal? MaximumAmount { get; set; }

    public bool? OversubscriptionAccepted { get; set; }

    /// <summary>How oversubscriptions are allocated, as filed.</summary>
    [MaxLength(512)]
    public string OversubscriptionAllocation { get; set; }

    public DateOnly? Deadline { get; set; }

    public int? EmployeeCount { get; set; }

    /// <summary>The progress statement of a C-U notice.</summary>
    [MaxLength(4000)]
    public string ProgressUpdate { get; set; }

    /// <summary>The fiscal year end an annual report (C-AR) covers.</summary>
    public DateOnly? ReportPeriodEnd { get; set; }

    [Required]
    public CrowdfundingFinancials MostRecentFiscalYear { get; set; } = new();

    [Required]
    public CrowdfundingFinancials PriorFiscalYear { get; set; } = new();

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
