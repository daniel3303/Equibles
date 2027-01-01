using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Integrations.Gleif.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// Decides whether a directory row is the market's own listing of a share rather than a secondary quotation of one
// whose home is elsewhere, so every issuer gets one primary listing. A secondary quotation is admitted when the
// company itself requested the line on the market (IsRequestedLine): beside a line of the same share the store holds on
// another market, or, for a share no catalog market homes (IsUnhomedRequestedLine), while the store holds the company on
// no other market. One the company never requested is admitted only on a market that lists its code in SecondLineCodes,
// as a second line of the exact ISIN held on another market (IsHeldSecondLine), and never presents the company.
// The importer checks the store, since this class never reads it.
public static class EquityMarketDirectoryGate
{
    // FIRDS must record the ISIN as a live share on one of the market's venues. A directory that states the primary
    // market decides unless FIRDS places the share's home in another country; one that states none defers to FIRDS.
    // The share's other live FIRDS lines, when given, let the issuer's own request outrank a relevant venue it never sought.
    public static bool IsHomeShare(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        IReadOnlyCollection<FirdsInstrumentRecord> lines = null
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(row);
        if (
            firds == null
            || firds.Isin != row.Isin
            || !market.IsFirdsVenue(firds.Mic)
            || !market.Contains(row.MarketIdentifierCode)
        )
            return false;
        var requestedHere = IsHomedByIssuerRequest(market, firds, lines);
        if (row.StatedPrimaryMarketIdentifierCode == null)
            return market.IsHomeVenue(firds.RelevantTradingVenue) || requestedHere;
        // The authority escape admits a share FIRDS files on a regional venue of the same country, which is only
        // unambiguous while the catalog holds one market per country (pinned by EquityMarketCatalogTests).
        return market.IsHomeVenue(row.StatedPrimaryMarketIdentifierCode)
            && (
                market.IsHomeVenue(firds.RelevantTradingVenue)
                || firds.RelevantCompetentAuthority == market.CountryCode
                || requestedHere
            );
    }

    // A share line the company itself requested on this market, wherever the share's home is: STMicroelectronics in Paris
    // beside Milan, say. Only the market's own register speaks for the request, and a null flag is no request, so a line
    // admitted without the issuer's consent (open-market inclusion) never passes here; only IsHeldSecondLine may admit it.
    public static bool IsRequestedLine(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        IReadOnlyCollection<FirdsInstrumentRecord> lines
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(row);
        return lines != null
            && firds?.Isin is { Length: >= 2 } isin
            && isin == row.Isin
            && market.IsFirdsVenue(firds.Mic)
            && market.Contains(row.MarketIdentifierCode)
            && lines.Any(line =>
                line.Isin == isin
                && line.Authority == market.FirdsAuthority
                && market.IsFirdsVenue(line.Mic)
                && line.IssuerRequested == true
            );
    }

    // A requested line of a share whose issuing country the register can home and that no other catalog market homes: a
    // Swiss company's line on Xetra, say. A share the directory states another catalog market's venue as primary market of
    // never passes, unless that market allows requested lines elsewhere. The caller admits it only while the store holds
    // the company on no other market that refuses it.
    public static bool IsUnhomedRequestedLine(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        IReadOnlyCollection<FirdsInstrumentRecord> lines
    )
    {
        if (
            !IsRequestedLine(market, row, firds, lines)
            || EquityMarketCatalog.IssuingCountriesHomedOutsideFirds.Contains(
                row.Isin[..2],
                StringComparer.Ordinal
            )
        )
            return false;
        var isin = row.Isin;
        var others = EquityMarketCatalog.All.Where(other => other.Code != market.Code).ToList();
        // A staged home directory cannot take a requested line's existing route while its own is hidden.
        var homedByRegister = others.Any(other =>
            !other.AwaitsPrices
            && other.FirdsAuthority != null
            && IsHomedByRelevantVenue(other, isin, lines)
        );
        var statedPrimaryElsewhere =
            row.StatedPrimaryMarketIdentifierCode is { } primary
            && others.Any(other =>
                !other.AllowsRequestedLinesElsewhere && other.IsHomeVenue(primary)
            );
        return !homedByRegister && !statedPrimaryElsewhere;
    }

    // A line of a held share the company never requested here, such as the German open market's quote of a US share: the
    // market lists the row's code in SecondLineCodes, the register holds the ISIN as a live share on the market, and
    // exactly one security holds that ISIN on another market (EquityIssuerRepository.GetSecondLineAnchors). The register's
    // issuer and the company must name the same LEI where both state one, and a line the register files as a share never
    // joins a receipt or a fund (EquitySecondLineAnchorKinds).
    public static bool IsHeldSecondLine(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        IReadOnlyCollection<EquitySecondLineAnchor> anchors
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(row);
        return market.SecondLineCodes.Contains(row.MarketIdentifierCode, StringComparer.Ordinal)
            && market.Contains(row.MarketIdentifierCode)
            && !market.IsExtendedSession(row.MarketIdentifierCode)
            && InternationalSecurityIdentifiers.IsValidIsin(row.Isin)
            && firds != null
            && firds.Isin == row.Isin
            && firds.Authority == market.FirdsAuthority
            && market.IsFirdsVenue(firds.Mic)
            && FirdsIssuerDisagreement.IsOrdinaryOrPreferenceShare(firds.Cfi)
            // FIRDS may give the share's denomination even when the segment quotes another currency.
            && (
                !market.IsFirdsVenue(row.MarketIdentifierCode)
                || firds.Mic == row.MarketIdentifierCode
                    && EquityQuotationUnits.TryResolve(row.ReportedCurrency, out _, out _)
            )
            && anchors is { Count: 1 }
            && anchors.Single() is var anchor
            && anchor.Isin == row.Isin
            && (
                !InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
                || anchor.LegalEntityIdentifier == null
                || anchor.LegalEntityIdentifier == firds.Lei
            )
            && EquitySecondLineAnchorKinds.All.Contains(anchor.SecurityType);
    }

    // An exchange-traded product trades as one security on many venues, each line in its own currency, and an investor
    // holds one line, so every venue line FIRDS records as a live product on the market is admitted; there is no home.
    // A line FIRDS records as live debt is admitted only where the exchange itself lists it as a commodity or note.
    public static bool IsExchangeTradedProductLine(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(row);
        return firds != null
            && firds.Isin == row.Isin
            && market.IsFirdsVenue(firds.Mic)
            && market.Contains(row.MarketIdentifierCode)
            && ProductKind(row, firds.Cfi) != null;
    }

    // The security kind of a product line, from the CFI FIRDS states; a debt CFI (D) is a note only beside the exchange's
    // own statement that the line is an exchange-traded commodity or note. Null for anything else.
    public static EquitySecurityKind? ProductKind(EquityMarketDirectoryRow row, string cfi) =>
        cfi is not { Length: 6 } ? null
        : cfi.StartsWith("CE", StringComparison.Ordinal) ? EquitySecurityKind.ExchangeTradedFund
        : cfi.StartsWith("EY", StringComparison.Ordinal) ? EquitySecurityKind.ExchangeTradedNote
        : cfi[0] == 'D' && row?.ListedAsCommodityOrNote == true
            ? EquitySecurityKind.ExchangeTradedNote
        : null;

    // GLEIF maps an ISIN to whoever registered it with the numbering agency: for a receipt a registrar keeps, that is
    // the registrar, while the venue's register names the company. The entity is taken for a registrar only on the
    // register's own word: GLEIF's whole ISIN list for it is known, every ISIN of the list the register holds is a
    // receipt its relevant venue files under another issuer, those issuers are at least two, this line's own is among
    // them, and the company it names issues no other receipt, which a depositary named in its place would.
    public static bool IsReceiptKeptByARegistrar(
        FirdsInstrumentRecord firds,
        GleifIssuerIdentity registered,
        IReadOnlyCollection<FirdsInstrumentRecord> registeredLines,
        IReadOnlyCollection<string> issuerReceipts
    ) =>
        firds != null
        && registered?.LegalEntityIdentifier != null
        && registeredLines != null
        && issuerReceipts != null
        && ShareKind(firds.Cfi) == EquitySecurityKind.DepositaryReceipt
        && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
        && registered.LegalEntityIdentifier != firds.Lei
        && registered.RelatedIsinCount == registered.RelatedIsins.Count
        && registeredLines.Any(line => line.Isin == firds.Isin && line.Lei == firds.Lei)
        && registeredLines.All(line =>
            line.Authority == firds.Authority
            && registered.RelatedIsins.Contains(line.Isin)
            && line.Mic == line.RelevantTradingVenue
            && ShareKind(line.Cfi) == EquitySecurityKind.DepositaryReceipt
            && line.Lei != null
            && line.Lei != registered.LegalEntityIdentifier
        )
        && registeredLines.GroupBy(line => line.Isin).All(lines => lines.Count() == 1)
        && registeredLines.Select(line => line.Lei).Distinct(StringComparer.Ordinal).Count() >= 2
        && issuerReceipts.Contains(firds.Isin)
        && issuerReceipts.All(isin => isin == firds.Isin);

    // The security kind FIRDS states for a line admitted as a share: a depositary receipt (CFI ED) is recorded as one,
    // since a receipt is never an ordinary share; null leaves any other class as the directory finds it.
    public static EquitySecurityKind? ShareKind(string cfi) =>
        cfi is { Length: 6 } && cfi.StartsWith("ED", StringComparison.Ordinal)
            ? EquitySecurityKind.DepositaryReceipt
            : null;

    // FIRDS can name as relevant venue one the issuer never sought, such as a venue that traded a new or transferred
    // ISIN first. A line sought on this market is then the home, provided every line the issuer sought is on this
    // market and no other catalog market homes the share by its own lines; a null flag counts as sought, so it never
    // grants this. FirdsInstrumentRecordRepository.CountHomeShares counts by the same conditions.
    public static bool IsHomedByIssuerRequest(
        EquityMarket market,
        FirdsInstrumentRecord firds,
        IReadOnlyCollection<FirdsInstrumentRecord> lines
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        if (
            lines == null
            || firds?.Isin is not { Length: >= 2 } isin
            || market.IsHomeVenue(firds.RelevantTradingVenue)
            || EquityMarketCatalog.IssuingCountriesHomedOutsideFirds.Contains(
                isin[..2],
                StringComparer.Ordinal
            )
        )
            return false;
        var register = lines
            .Where(line => line.Isin == isin && line.Authority == firds.Authority)
            .ToList();
        if (!register.Any(line => market.IsFirdsVenue(line.Mic) && line.IssuerRequested == true))
            return false;
        var relevant = register.Where(line => line.Mic == firds.RelevantTradingVenue).ToList();
        if (relevant.Count == 0 || relevant.Any(line => line.IssuerRequested != false))
            return false;
        if (
            register.Any(line =>
                line.IssuerRequested != false
                && !market.IsFirdsVenue(line.Mic)
                && !market.IsHomeVenue(line.Mic)
            )
        )
            return false;
        return !EquityMarketCatalog.All.Any(other =>
            other.Code != market.Code
            && !other.AwaitsPrices
            && other.FirdsAuthority != null
            && IsHomedByRelevantVenue(other, isin, lines)
        );
    }

    // The ordinary home CountHomeShares counts: a line of the market's register names one of its home venues as
    // relevant and, where the market requires it, the issuer sought (or did not deny) a home admission.
    private static bool IsHomedByRelevantVenue(
        EquityMarket market,
        string isin,
        IReadOnlyCollection<FirdsInstrumentRecord> lines
    )
    {
        var register = lines
            .Where(line => line.Isin == isin && line.Authority == market.FirdsAuthority)
            .ToList();
        return register.Any(line => market.IsHomeVenue(line.RelevantTradingVenue))
            && (
                !market.HomeRequiresIssuerRequest
                || register.Any(line =>
                    market.IsHomeVenue(line.Mic) && line.IssuerRequested != false
                )
            );
    }
}
