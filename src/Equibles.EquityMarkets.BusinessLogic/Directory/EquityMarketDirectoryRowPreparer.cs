using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// What every stated row goes through before it may become a listing, whichever source states it: the gate against the
// register, then the issuer's identity at GLEIF.
[Service]
public class EquityMarketDirectoryRowPreparer(
    GleifIdentityClient gleifClient,
    IServiceScopeFactory scopeFactory
)
{
    // The admission of a share row by the register line the caller read for it, or null where the gate refuses it.
    public static async Task<EquityMarketDirectoryAdmission> AdmitShare(
        IServiceProvider services,
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        if (EquityMarketDirectoryGate.IsHomeShare(market, row, firds))
            return new EquityMarketDirectoryAdmission(firds);
        if (firds == null)
            return null;
        // The share's other lines matter only once the relevant venue alone refuses it.
        var lines = await services
            .GetRequiredService<FirdsInstrumentRecordRepository>()
            .GetLiveShareLines(row.Isin, now, cancellationToken);
        if (EquityMarketDirectoryGate.IsHomeShare(market, row, firds, lines))
            return new EquityMarketDirectoryAdmission(firds, lines);
        // The store is read only for a refused row the register admits as the company's own request.
        var requested =
            EquityMarketDirectoryGate.IsRequestedLine(market, row, firds, lines)
            && (
                await EquityMarketDirectoryImporter.IsShareHeldOnAnotherMarket(
                    services,
                    market,
                    row.Isin,
                    cancellationToken
                )
                || EquityMarketDirectoryGate.IsUnhomedRequestedLine(market, row, firds, lines)
                    && !await EquityMarketDirectoryImporter.IsHeldOnAnotherMarket(
                        services,
                        market,
                        row.Isin,
                        firds.Lei,
                        cancellationToken
                    )
            );
        if (requested)
            return new EquityMarketDirectoryAdmission(firds, lines, Requested: true);
        if (!market.SecondLineCodes.Contains(row.MarketIdentifierCode, StringComparer.Ordinal))
            return null;
        // GetLiveShare can return a sibling segment. Where FIRDS uses the directory MIC, only that
        // segment can prove the second line. Xetra instead files XETR under separate segment codes.
        if (market.IsFirdsVenue(row.MarketIdentifierCode))
        {
            var matches = lines
                .Where(line =>
                    line.Authority == market.FirdsAuthority
                    && line.Mic == row.MarketIdentifierCode
                    && line.Isin == row.Isin
                )
                .Take(2)
                .ToList();
            if (matches is not [var exact] || exact.Lei != firds.Lei)
                return null;
            firds = exact;
        }
        var anchors = await EquityMarketDirectoryImporter.SecondLineAnchors(
            services,
            market,
            row.Isin,
            cancellationToken
        );
        return EquityMarketDirectoryGate.IsHeldSecondLine(market, row, firds, anchors)
            ? new EquityMarketDirectoryAdmission(firds, lines, SecondLineOf: anchors.Single())
            : null;
    }

    // The admitted row as the identity writer takes it. Throws where the sources disagree on the security or its issuer.
    public Task<EquityDirectoryListingInput> Prepare(
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        EquityMarketDirectoryProduct product,
        EquityMarketDirectoryAdmission admission,
        bool products,
        DateTime now,
        CancellationToken cancellationToken
    ) =>
        Prepare(
            market,
            sourceKey,
            row,
            product,
            admission,
            products,
            FirdsIssuerDisagreement.Enabled,
            now,
            cancellationToken
        );

    internal async Task<EquityDirectoryListingInput> Prepare(
        EquityMarket market,
        string sourceKey,
        EquityMarketDirectoryRow row,
        EquityMarketDirectoryProduct product,
        EquityMarketDirectoryAdmission admission,
        bool products,
        bool resolveIssuerDisagreements,
        DateTime now,
        CancellationToken cancellationToken,
        Guid? snapshotId = null
    )
    {
        var firds = admission.Firds;
        var issuer = await gleifClient.GetIssuerForIsin(row.Isin, cancellationToken);
        var registerLed = sourceKey == EquityMarketCatalog.RegisterDirectorySource;
        if (
            registerLed
            && row.RequiresExactIssuerMatch
            && issuer.LegalEntityIdentifier != firds.Lei
        )
            throw new InvalidDataException(
                "A disputed register issuer needs an exact GLEIF statement for this ISIN."
            );
        DisputedIssuerEvidence disputed = null;
        // A second line joins its share only under the issuer its own register names, so no other register decides for it.
        if (
            admission.SecondLineOf == null
            && !registerLed
            && issuer.LegalEntityIdentifier == null
            && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
        )
        {
            using var scope = scopeFactory.CreateScope();
            disputed = await EquityMarketDirectoryImporter.DisputedIssuer(
                scope.ServiceProvider,
                firds,
                now,
                cancellationToken
            );
        }
        var issuerLei = disputed?.IssuerLine.Lei ?? firds.Lei;
        var firdsIssuer =
            issuer.LegalEntityIdentifier == null
            && InternationalSecurityIdentifiers.IsValidLei(issuerLei)
                ? await gleifClient.GetIssuerForLei(issuerLei, cancellationToken)
                : null;
        // A UCITS sub-fund: GLEIF maps its ISIN to the umbrella company while FIRDS names the fund itself.
        string umbrella = null;
        GleifIssuerIdentity subFund = null;
        if (
            products
            && firdsIssuer == null
            && issuer.LegalEntityIdentifier != null
            && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
            && issuer.LegalEntityIdentifier != firds.Lei
        )
        {
            umbrella = await gleifClient.GetUmbrellaFundLei(firds.Lei, cancellationToken);
            if (umbrella == issuer.LegalEntityIdentifier)
                subFund = await gleifClient.GetIssuerForLei(firds.Lei, cancellationToken);
        }
        // A receipt a registrar keeps: GLEIF maps its ISIN to the registrar while FIRDS names the company.
        GleifIssuerIdentity receiptIssuer = null;
        ReceiptRegistrarEvidence registrar = null;
        if (
            !products
            && firdsIssuer == null
            && issuer.LegalEntityIdentifier != null
            && issuer.LegalEntityIdentifier != firds.Lei
            && InternationalSecurityIdentifiers.IsValidLei(firds.Lei)
            && EquityMarketDirectoryGate.ShareKind(firds.Cfi)
                == EquitySecurityKind.DepositaryReceipt
        )
        {
            using var scope = scopeFactory.CreateScope();
            var records =
                scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
            var evidence = new ReceiptRegistrarEvidence(
                await records.GetRelevantVenueLines(
                    firds.Authority,
                    issuer.RelatedIsins,
                    now,
                    cancellationToken
                ),
                await records.GetReceiptIsins(firds.Lei, now, cancellationToken)
            );
            if (
                EquityMarketDirectoryGate.IsReceiptKeptByARegistrar(
                    firds,
                    issuer,
                    evidence.RegisteredLines,
                    evidence.IssuerReceipts
                )
            )
            {
                registrar = evidence;
                receiptIssuer = await gleifClient.GetIssuerForLei(firds.Lei, cancellationToken);
            }
        }
        var resolution =
            !products
            && !admission.Requested
            && admission.SecondLineOf == null
            && resolveIssuerDisagreements
            && FirdsIssuerDisagreement.Applies(firds, issuer)
                ? await ResolveDisagreement(market, firds, issuer, now, cancellationToken)
                : null;
        var input = EquityMarketDirectoryImporter.ReadInput(
            market,
            sourceKey,
            row,
            product,
            firds,
            issuer,
            firdsIssuer,
            admission.Lines,
            products,
            subFund,
            umbrella,
            receiptIssuer,
            registrar,
            admission.Requested,
            disputed,
            admission.SecondLineOf,
            resolution,
            out var inactiveIssuer
        );
        input.DirectorySnapshotId = snapshotId;
        if (inactiveIssuer)
        {
            // The refused row can still disprove an earlier admission. Only the writer can read and revoke that claim.
            if (
                input.ConfirmedIssuerByBothSources
                && FirdsIssuerDisagreement.IsOrdinaryOrPreferenceShare(firds.Cfi)
            )
                await new EquityDirectoryIdentityImporter(
                    scopeFactory
                ).WithdrawDisprovedProvisionalIssuer(input, cancellationToken);
            throw new InvalidDataException(EquityMarketDirectoryImporter.InactiveIssuerMessage);
        }
        return input;
    }

    private async Task<FirdsIssuerResolution> ResolveDisagreement(
        EquityMarket market,
        FirdsInstrumentRecord line,
        GleifIssuerIdentity agency,
        DateTime now,
        CancellationToken token
    )
    {
        var register = await gleifClient.GetIssuerForLei(line.Lei, token);
        if (FirdsIssuerDisagreement.BothExcluded(line, register, agency))
            return null;
        var decision = FirdsIssuerDisagreement.Resolve(line, register, agency);
        using var scope = scopeFactory.CreateScope();
        var records = scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
        var group = line.Cfi[..2];
        var relevant = records
            .GetLive(now)
            .Where(row =>
                row.Mic == row.RelevantTradingVenue
                && row.FirstTradeDate.HasValue
                && row.FirstTradeDate <= now
            );
        if (decision == null && agency.RelatedIsinCount == agency.RelatedIsins.Count)
        {
            var homeVenues = market.HomeVenueCodes;
            var authority = line.Authority;
            var siblings = await relevant
                .Where(row =>
                    row.Authority == authority
                    && homeVenues.Contains(row.Mic)
                    && row.Isin != line.Isin
                    && row.Cfi.StartsWith(group)
                    && (row.Lei == line.Lei || row.Lei == agency.LegalEntityIdentifier)
                    && !relevant.Any(other =>
                        other.Isin == row.Isin
                        && other.Authority == authority
                        && homeVenues.Contains(other.Mic)
                        && other.Lei != row.Lei
                    )
                )
                .Select(row => new { row.Isin, row.Lei })
                .Distinct()
                .ToListAsync(token);
            if (siblings.Any(row => row.Lei == line.Lei))
            {
                register = await gleifClient.ReadIsinsForIssuer(register, token);
                if (register.RelatedIsinCount != register.RelatedIsins.Count)
                    return null;
            }
            var agreed = siblings
                .Where(row =>
                    (row.Lei == line.Lei ? register : agency).RelatedIsins.Contains(row.Isin)
                )
                .GroupBy(row => row.Lei)
                .ToDictionary(
                    rows => rows.Key,
                    rows => rows.Min(row => row.Isin),
                    StringComparer.Ordinal
                );
            decision = FirdsIssuerDisagreement.Resolve(line, register, agency, agreed);
        }
        if (decision == null)
            return null;

        var winner = decision.Winner.LegalEntityIdentifier;
        var opponent = winner == line.Lei ? agency.LegalEntityIdentifier : line.Lei;
        var lookups = scope
            .ServiceProvider.GetRequiredService<IsinLegalEntityLookupRepository>()
            .GetAll()
            .Where(row =>
                row.CheckedAt != null
                && row.LastError == null
                && row.LegalEntityIdentifier != null
                && row.RelatedIsins.Contains(row.Isin)
            );
        var opponents = await (
            from row in relevant
            join lookup in lookups on row.Isin equals lookup.Isin
            where
                row.Lei != null
                && row.Lei != lookup.LegalEntityIdentifier
                && (row.Lei == winner || lookup.LegalEntityIdentifier == winner)
            select row.Lei == winner ? lookup.LegalEntityIdentifier : row.Lei
        )
            .Distinct()
            .Take(FirdsIssuerDisagreement.RepeatedDisagreementThreshold)
            .ToListAsync(token);
        var repeated =
            opponents.Append(opponent).Distinct(StringComparer.Ordinal).Count()
            >= FirdsIssuerDisagreement.RepeatedDisagreementThreshold;
        if (
            !repeated
            && decision.OtherIsin == null
            && !FirdsIssuerReference.IsVenueOperator(winner)
        )
            return decision;

        // The extra register must corroborate the original share on an issuer-requested line of its
        // own relevant venue. A sibling is weak evidence, and a reporter cannot corroborate itself.
        var corroboration = await relevant
            .Where(row =>
                row.Isin == line.Isin
                && row.Authority != line.Authority
                && row.IssuerRequested == true
                && row.Cfi.StartsWith(group)
                && row.Lei != null
            )
            .OrderBy(row => row.Authority)
            .ThenBy(row => row.Mic)
            .ToListAsync(token);
        if (corroboration.Count == 0 || corroboration.Any(row => row.Lei != winner))
            return null;
        return decision with { Corroboration = corroboration[0], RepeatedDisagreement = repeated };
    }
}
