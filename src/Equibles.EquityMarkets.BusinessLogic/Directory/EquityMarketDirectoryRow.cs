using System.Text.Json.Serialization;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// A venue's own directory or notice has first claim to the ticker. A register-led source may state one
// after two independent statements agree for the same home share.
public sealed class EquityMarketDirectoryRow
{
    public string Isin { get; set; }
    public string MarketIdentifierCode { get; set; }
    public string Symbol { get; set; }
    public string Name { get; set; }
    public string ReportedCurrency { get; set; }

    // The primary market the directory itself states for the row; null when the source publishes none.
    public string StatedPrimaryMarketIdentifierCode { get; set; }
    public Uri SourceUrl { get; set; }

    // The exchange's own list names the line on its exchange-traded commodity or note sheet, which makes it a note even
    // where the register files it as debt. Left out of evidence while false, so other rows' stored evidence is unchanged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ListedAsCommodityOrNote { get; set; }

    // Set together, on every row of a capture or none, by a source that lists one security several times on a venue
    // (one line per quoted currency): each line is then its own listing, bound to the source's stable identifiers, and
    // ReportedCurrency must resolve. Null keeps the one-line-per-ISIN-and-venue identity.
    public string SourceSecurityIdentifier { get; set; }
    public string SourceListingIdentifier { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresExactIssuerMatch { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TakeSuspendedRegisterTicker { get; set; }
}
