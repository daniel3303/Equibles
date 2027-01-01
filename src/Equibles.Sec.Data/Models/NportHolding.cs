using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A single portfolio investment reported on a <see cref="NportFiling"/> — one line of the fund's
/// schedule of investments. Captures the issuer/instrument name and identifiers, the position size
/// and its U.S.-dollar value, the share of the fund's net assets it represents, and the asset and
/// issuer categories NPORT reports as short codes (e.g. asset "EC" equity-common, "DBT" debt,
/// "DE" derivative; issuer "CORP" corporate, "RF" registered fund).
/// </summary>
// Composite (NportFilingId, ValueUsd) backs the fund-profile holdings page: it filters a single
// filing's lines and returns them value-ordered for paging without a separate sort, and its leading
// column still serves every plain NportFilingId lookup. Supersedes the bare NportFilingId index.
[Index(nameof(NportFilingId), nameof(ValueUsd))]
public class NportHolding
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid NportFilingId { get; set; }
    public virtual NportFiling NportFiling { get; set; }

    /// <summary>The issuer or instrument name exactly as reported.</summary>
    [MaxLength(512)]
    public string Name { get; set; }

    /// <summary>The title of the issue, e.g. the security description.</summary>
    [MaxLength(512)]
    public string Title { get; set; }

    /// <summary>The holding's CUSIP when reported (the literal "N/A" is stored as null).</summary>
    [MaxLength(16)]
    public string Cusip { get; set; }

    /// <summary>The holding's ISIN when reported.</summary>
    [MaxLength(32)]
    public string Isin { get; set; }

    /// <summary>The issuer's Legal Entity Identifier when reported.</summary>
    [MaxLength(32)]
    public string Lei { get; set; }

    /// <summary>The position size in the reported units (shares, principal amount or contracts).</summary>
    public decimal Balance { get; set; }

    /// <summary>The unit the balance is expressed in: "NS" shares, "PA" principal amount, "NC" contracts.</summary>
    [MaxLength(16)]
    public string Units { get; set; }

    /// <summary>The currency the holding is denominated in, e.g. "USD".</summary>
    [MaxLength(8)]
    public string Currency { get; set; }

    /// <summary>
    /// The holding's value in U.S. dollars. A derivative's is its fair value, for a swap or future
    /// the unrealized gain or loss, never its exposure.
    /// </summary>
    public decimal ValueUsd { get; set; }

    /// <summary>The holding's share of the fund's net assets, as a percentage (can be negative for shorts).</summary>
    public decimal PercentValue { get; set; }

    /// <summary>The payoff profile, "Long" or "Short".</summary>
    [MaxLength(16)]
    public string PayoffProfile { get; set; }

    /// <summary>The NPORT asset-category code, e.g. "EC" (equity-common), "DBT" (debt), "DE" (derivative).</summary>
    [MaxLength(16)]
    public string AssetCategory { get; set; }

    /// <summary>The NPORT issuer-category code, e.g. "CORP" (corporate), "RF" (registered fund).</summary>
    [MaxLength(16)]
    public string IssuerCategory { get; set; }

    /// <summary>The investment's country code, e.g. "US".</summary>
    [MaxLength(8)]
    public string InvestmentCountry { get; set; }

    /// <summary>
    /// The part of the holding's value the report states is reinvested cash collateral received
    /// for loaned securities (Item C.12.a). Null when the report marks none, and on every schedule
    /// stored before <see cref="NportFiling.CurrentParserVersion"/> 3 read it.
    /// </summary>
    public decimal? LendingCashCollateralValue { get; set; }

    /// <summary>
    /// Whether the report states a debt section for this holding (Item C.9). Null when the row was
    /// stored before the parser looked, so nothing is known; false when it looked and the line has
    /// none; true when the line has one, even if no term in it could be read. The section decides,
    /// never the asset category: loans, notes and repurchase agreements carry it too.
    /// </summary>
    public bool? DebtSectionStated { get; set; }

    /// <summary>The maturity date the report states (Item C.9.a); null when it gives no exact date.</summary>
    public DateOnly? DebtMaturityDate { get; set; }

    /// <summary>
    /// The coupon kind as filed (Item C.9.b): "Fixed", "Floating", "Variable" or "None". "None" is
    /// a stated kind, not a zero rate: reports file it beside a non-zero annualized rate.
    /// </summary>
    [MaxLength(16)]
    public string DebtCouponKind { get; set; }

    /// <summary>The annualized rate in percentage points exactly as filed (Item C.9.b): 5.25 is 5.25%.</summary>
    public decimal? DebtAnnualizedRate { get; set; }

    /// <summary>Whether the report states the holding is in default (Item C.9.c); null is unknown, never no.</summary>
    public bool? DebtInDefault { get; set; }

    /// <summary>
    /// Whether the report states interest payments are in arrears or the issuer has legally
    /// deferred coupon payments (Item C.9.d); null is unknown, never no.
    /// </summary>
    public bool? DebtInterestInArrears { get; set; }

    /// <summary>
    /// Whether the report states any portion of the interest is paid in kind (Item C.9.e); null is
    /// unknown, never no.
    /// </summary>
    public bool? DebtInterestPaidInKind { get; set; }

    /// <summary>
    /// The derivative contract this holding is, in filing order; empty for any other holding and
    /// on a derivative stored before the parser read the contract section.
    /// </summary>
    public virtual List<NportDerivative> Derivatives { get; set; } = [];

    /// <summary>
    /// Whether the report marks most of the holding's value as lending collateral. Such a row is
    /// where the fund parks borrowers' cash, not a position it chose, so readers leave it out of
    /// top holdings, concentration and allocations. NportFilingRepository states the same rule
    /// for queries.
    /// </summary>
    [NotMapped]
    public bool IsLendingCollateral =>
        MostlyLendingCollateral(LendingCashCollateralValue, ValueUsd);

    /// <summary>
    /// The rule itself, for a projection that carries the two values without the entity. A mark
    /// with no positive amount proves nothing, or a short position would always pass.
    /// </summary>
    public static bool MostlyLendingCollateral(decimal? cashCollateralValue, decimal valueUsd) =>
        cashCollateralValue is { } collateral && collateral > 0 && collateral * 2 > valueUsd;
}
