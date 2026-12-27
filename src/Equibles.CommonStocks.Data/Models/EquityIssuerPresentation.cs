using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.CommonStocks.Data.Models;

// The default listing for issuer-only requests; explicit listing requests keep their identity.
public class EquityIssuerPresentation
{
    [Key]
    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }
    public Guid EquityListingId { get; set; }

    // Two navigations reach EquityListing, so a context that discovers this type without the CommonStocks module (any
    // module whose entity points at an issuer) needs the pairing stated here. This is the line readers are shown: a read of
    // the line a US CUSIP, symbol or position label belongs to takes UsEquityDirectory.MainLine.
    [ForeignKey(nameof(EquityListingId))]
    [InverseProperty(nameof(EquityListing.Presentation))]
    public virtual EquityListing Listing { get; set; }

    // The line a busier line of its market took the presentation from: its page names the presented line as
    // canonical, so the company's old address hands its standing to the new one. A US line here, under a presentation
    // outside the US, is the silent line the home listing stands in for (UsEquityDirectory.StoodInFor).
    public Guid? PreviousEquityListingId { get; set; }

    [ForeignKey(nameof(PreviousEquityListingId))]
    public virtual EquityListing PreviousListing { get; set; }

    // The day trading last decided between the company's US line and its home listing, either way. A US line's sessions up
    // to it never return the company, whichever US line they belong to and whenever they were stored; null while only the
    // SEC directory has chosen the US line.
    public DateOnly? SilentUsMovedOn { get; set; }
}
