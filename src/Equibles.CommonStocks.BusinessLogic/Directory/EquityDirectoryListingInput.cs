using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

// Source readers validate the captured directory/product relationship before constructing this input.
public class EquityDirectoryListingInput
{
    public string Source { get; set; }
    public Guid? DirectorySnapshotId { get; set; }
    public string SourceIssuerIdentifier { get; set; }

    // Supply both when the source identifies instruments without ISINs or publishes separate currency counters.
    public string SourceSecurityIdentifier { get; set; }
    public string SourceListingIdentifier { get; set; }

    // An existing security the source proved is this same share, such as an interlisted line's home-market
    // security; the listing joins it, and any identifier naming another security or issuer refuses the row. A proven
    // security recorded without an ISIN takes Isin when it records no CUSIP either, or when Isin embeds its CUSIP.
    public Guid? ProvenSecurityId { get; set; }

    // An existing issuer the source proved is this company, such as a registrant whose own regulatory filings state
    // the company's national registration number; the listing joins it, and any identifier naming another issuer
    // refuses the row.
    public Guid? ProvenIssuerId { get; set; }

    // When a venue keeps its company key across a reorganization onto a successor issuer, the issuer expected to hold
    // SourceIssuerIdentifier before this write; under the directory lock only that source key moves if the former
    // issuer has no active listing anywhere and every other identifier names ProvenSecurityId's issuer.
    public Guid? ExpectedFormerIssuerId { get; set; }
    public string IssuerName { get; set; }
    public List<string> IssuerNameAliases { get; set; } = [];

    // Names this source supplied as IssuerName before; an issuer still carrying one takes IssuerName.
    public List<string> ReplacedIssuerNames { get; set; } = [];
    public string LegalEntityIdentifier { get; set; }

    // A home share admitted on conflicting legal entities is provisional until the exact authorities agree.
    public bool ProvisionalIssuer { get; set; }
    public bool ConfirmedIssuerByBothSources { get; set; }

    public List<string> RelatedIsins { get; set; } = [];
    public string Isin { get; set; }

    // The source proved Isin now numbers the security SourceSecurityIdentifier is bound to, as when a numbering agency
    // renumbers a share on its company's rename; the bound security takes it in place of the one it recorded.
    public bool IsinSupersedesRecorded { get; set; }

    // Two dated register-directory readings corroborated this ticker for a new share after the old owner was suspended.
    public bool TakeSuspendedRegisterTicker { get; set; }
    public EquitySecurityKind? SecurityType { get; set; }
    public DateOnly? ListedOn { get; set; }

    // A line its market's register records as terminated, read from a source of retired lines rather than a directory:
    // the line is stored withdrawn, delisted on this date (its last session), claims no symbol, joins an unlisted line
    // of its share on the venue the directory withdrew, and never moves a company presented elsewhere.
    public DateOnly? DelistedOn { get; set; }
    public string Ticker { get; set; }
    public string MarketIdentifierCode { get; set; }
    public string MarketCountryCode { get; set; }

    // The venue itself states the share is admitted again: the row takes back the line of the share a directory withdrew
    // there without a date, as a directory snapshot's row does, instead of opening a second line beside it.
    public bool RejoinsWithdrawnLine { get; set; }

    // The venue states the share trades on under Isin in place of this one: the line it had there ends in the same write
    // that stores this row, and its company is presented by the row's line where the ended one presented it. The write is
    // refused unless that leaves the company a verified line, so a renumbered share never loses its place.
    public string ReplacesIsin { get; set; }

    // The first day the venue trades the share under Isin in place of ReplacesIsin, stated only by an exchange's notice
    // of the change. It records the succession that lets the old symbol name the new line; without it the lines are
    // swapped and nothing is recorded.
    public DateOnly? ReplacedOn { get; set; }

    // The source's market homes the share: in the pass that makes the line presentable, and when the market is in the
    // share's issuing country, it takes its company's presentation from a line of the same share in another country
    // (EquityPresentationRule.PresentHomeLine).
    public bool HomeListing { get; set; }

    // A quotation the company never requested, joining the held share ProvenSecurityId names by its exact Isin. The write
    // requires that share to be held on another market still, records only the listing, and changes nothing of the company
    // or the security. Any other row that states the line clears its standing as a second line.
    public bool SecondLine { get; set; }

    // Every extended-session venue code in the catalog; a line on one never keeps the presentation from a regular line of
    // its share, and never takes it from a broken line.
    public List<string> ExtendedSessionMarketIdentifierCodes { get; set; } = [];

    // Every catalog venue code's market currency; a line quoted outside it gives way to its share's line in it.
    public Dictionary<string, string> MarketCurrencies { get; set; } = [];
    public string TradingCurrency { get; set; }
    public decimal? QuoteUnitMultiplier { get; set; }
    public string SourceUrl { get; set; }
    public string PayloadJson { get; set; }
}
