using System.ComponentModel.DataAnnotations;
using Equibles.Data.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

// Stable identity for a security traded on a venue, independent of any public URL.
public class EquityListing : IActivable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public virtual List<EquityListingSourceIdentifier> SourceIdentifiers { get; set; } = [];
    public Guid EquitySecurityId { get; set; }
    public virtual EquitySecurity Security { get; set; }
    public virtual List<EquityListingTickerAlias> TickerAliases { get; set; } = [];

    // Present only when this listing is its issuer's default listing; readers test
    // `Presentation != null` instead of walking Security.Issuer.Presentation.
    public virtual EquityIssuerPresentation Presentation { get; set; }

    [MaxLength(4)]
    public string MarketIdentifierCode { get; set; }

    // The venue's country, independently of the issuer's domicile or quotation currency.
    [MaxLength(2)]
    public string MarketCountryCode { get; set; }

    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    [MaxLength(3)]
    public string TradingCurrency { get; set; }

    // Multiply the source quote by this value to obtain major currency units.
    // Required evidence: do not default an unknown quotation scale to one.
    [Precision(18, 8)]
    public decimal? QuoteUnitMultiplier { get; set; }
    public EquityIdentityState IdentityState { get; set; }

    public bool Active { get; set; } = true;
    public DateOnly? ListedOn { get; set; }
    public DateOnly? DelistedOn { get; set; }

    public bool IsDirectoryListed { get; set; }

    // A quotation the company never requested, admitted only because its exact ISIN is held on another market. It is one
    // more line of that security: never the company's presentation, its home listing or proof that the share trades
    // outside the US. Only the directory import sets it, and clears it once the line qualifies as home or requested.
    public bool IsSecondLine { get; set; }

    // The exact ISIN the line was admitted under as a second line, null on a line never admitted as one. It outlives the
    // marker and the withdrawal: when the security's ISIN changes, the line ends and its row and prices serve no other ISIN.
    [MaxLength(12)]
    public string SecondLineIsin { get; set; }

    private bool _isReferenceListed;

    public bool IsReferenceListed
    {
        get => _isReferenceListed;
        set
        {
            _isReferenceListed = value;
            WasReferenceListed |= value;
        }
    }

    // True once the U.S. reference directory has claimed this listing as an exchange-traded product.
    // IsReferenceListed ends when the product is retired; this stays, so a past corporate action of
    // the product remains its own and is never read as one of the issuer's other securities.
    public bool WasReferenceListed { get; set; }
    public bool PriceHistoryBackfilled { get; set; }
    public DateTime? HistoricalPriceBackfillAttemptedAt { get; set; }
    public DateTime? HistoricalCusipBackfillRequestedAt { get; set; }
    public List<string> HistoricalCusipBackfillCandidates { get; set; } = [];
    public DateOnly? HistoricalCusipBackfillCandidateOn { get; set; }
    public bool HistoricalCusipBackfillAmbiguous { get; set; }
    public DateTime? HistoricalCusipBackfillSweepStartedAt { get; set; }

    [MaxLength(2000)]
    public string IdentitySourceUrl { get; set; }
}
