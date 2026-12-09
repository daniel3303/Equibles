using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One SEC Regulation Crowdfunding notice from the Form C family: an offering statement (C) or its
/// amendment (C/A), a progress update (C-U), an annual report (C-AR), a termination of reporting
/// (C-TR) or a withdrawal (C-W). Almost every filer is a private company with a CIK and no listing,
/// so <see cref="EquityIssuerId"/> is set only when <see cref="FilerCik"/> is an issuer we hold.
/// An offering is the SEC file number its notices share; amendments restate the offering, so
/// readers serve the one notice flagged <see cref="IsLatestNotice"/> and never sum a chain.
/// Amounts missing from the notice stay null; zero means the issuer reported zero.
/// </summary>
[Index(nameof(AccessionNumber), IsUnique = true)]
[Index(nameof(FileNumber), nameof(FilingDate))]
[Index(nameof(FilerCik), nameof(FilingDate))]
[Index(nameof(EquityIssuerId), nameof(FilingDate))]
[Index(nameof(FilingDate))]
[Index(nameof(IsLatestNotice), nameof(FilingDate))]
public class CrowdfundingOffering
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>The notice's EDGAR form: C, C/A, C-U, C-U/A, C-AR, C-AR/A, C-TR or C-W.</summary>
    [MaxLength(32)]
    public DocumentType FormType { get; set; }

    public DateOnly FilingDate { get; set; }

    /// <summary>The filer's CIK, zero-padded to ten digits as EDGAR writes it.</summary>
    [MaxLength(16)]
    public string FilerCik { get; set; }

    /// <summary>
    /// The SEC file number (020-…) the submission header files the notice under, which every notice
    /// of one offering shares; null when the header could not be read.
    /// </summary>
    [MaxLength(32)]
    public string FileNumber { get; set; }

    /// <summary>
    /// Whether this is the newest C or C/A of its offering (<see cref="FileNumber"/>), the one row
    /// market-wide readers serve; never set on updates, reports, terminations or withdrawals.
    /// </summary>
    public bool IsLatestNotice { get; set; }

    /// <summary>
    /// Filing day of the C-W that withdrew the offering, kept on its <see cref="IsLatestNotice"/>
    /// row only, so a withdrawn raise never reads as open; null while the offering stands.
    /// </summary>
    public DateOnly? WithdrawalDate { get; set; }

    public Guid? EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    [MaxLength(512)]
    public string IssuerName { get; set; }

    /// <summary>Legal form as reported, e.g. "Corporation"; an "Other" form keeps the filer's description.</summary>
    [MaxLength(256)]
    public string LegalForm { get; set; }

    /// <summary>State or country of organization as the two-letter EDGAR code, e.g. "DE".</summary>
    [MaxLength(64)]
    public string Jurisdiction { get; set; }

    public DateOnly? DateOrganized { get; set; }

    [MaxLength(128)]
    public string City { get; set; }

    /// <summary>The issuer address's state or country as the two-letter EDGAR code, e.g. "NY".</summary>
    [MaxLength(64)]
    public string StateOrCountry { get; set; }

    [MaxLength(512)]
    public string Website { get; set; }

    /// <summary>The funding portal or broker-dealer the offering is conducted through.</summary>
    [MaxLength(256)]
    public string IntermediaryName { get; set; }

    [MaxLength(16)]
    public string IntermediaryCik { get; set; }

    /// <summary>How the intermediary is paid, as the issuer describes it.</summary>
    [MaxLength(2000)]
    public string IntermediaryCompensation { get; set; }

    /// <summary>Security offered as reported: "Common Stock", "Preferred Stock", "Debt" or "Other".</summary>
    [MaxLength(64)]
    public string SecurityType { get; set; }

    /// <summary>The filer's own description of the security, given when the type is "Other".</summary>
    [MaxLength(512)]
    public string SecurityDescription { get; set; }

    public decimal? SecurityCount { get; set; }

    /// <summary>Price per security in US dollars.</summary>
    public decimal? Price { get; set; }

    /// <summary>Target offering amount in US dollars.</summary>
    public decimal? TargetAmount { get; set; }

    /// <summary>Maximum amount the issuer will accept, in US dollars; set when oversubscriptions are accepted.</summary>
    public decimal? MaximumAmount { get; set; }

    public bool? OversubscriptionAccepted { get; set; }

    /// <summary>How oversubscriptions are allocated, e.g. "Pro-rata basis", "First-come, first-served basis".</summary>
    [MaxLength(128)]
    public string OversubscriptionAllocation { get; set; }

    [MaxLength(1000)]
    public string OversubscriptionDescription { get; set; }

    /// <summary>The date the offering must reach its target by.</summary>
    public DateOnly? Deadline { get; set; }

    public int? EmployeeCount { get; set; }

    /// <summary>Fiscal year end a C-AR annual report covers; null on other notices.</summary>
    public DateOnly? ReportPeriod { get; set; }

    /// <summary>A C-U progress update's text, e.g. the amount raised when the offering closed.</summary>
    [MaxLength(4000)]
    public string ProgressUpdate { get; set; }

    /// <summary>What a C/A or C-AR/A amendment changes, as the issuer describes it.</summary>
    [MaxLength(4000)]
    public string AmendmentDescription { get; set; }

    // The two fiscal years of financials the notice reports, in US dollars: the most recent and the prior.
    public decimal? TotalAssets { get; set; }
    public decimal? TotalAssetsPriorYear { get; set; }
    public decimal? Cash { get; set; }
    public decimal? CashPriorYear { get; set; }
    public decimal? AccountsReceivable { get; set; }
    public decimal? AccountsReceivablePriorYear { get; set; }
    public decimal? ShortTermDebt { get; set; }
    public decimal? ShortTermDebtPriorYear { get; set; }
    public decimal? LongTermDebt { get; set; }
    public decimal? LongTermDebtPriorYear { get; set; }
    public decimal? Revenue { get; set; }
    public decimal? RevenuePriorYear { get; set; }
    public decimal? CostOfGoodsSold { get; set; }
    public decimal? CostOfGoodsSoldPriorYear { get; set; }
    public decimal? TaxesPaid { get; set; }
    public decimal? TaxesPaidPriorYear { get; set; }
    public decimal? NetIncome { get; set; }
    public decimal? NetIncomePriorYear { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    /// <summary>True for a C/A, C-U/A or C-AR/A.</summary>
    [NotMapped]
    public bool IsAmendment => SecForms.Find(FormType)?.AmendmentOf != null;
}
