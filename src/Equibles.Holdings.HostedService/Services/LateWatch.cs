using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>Captured with the filing's mapping, including an alias that has no series yet.</summary>
internal sealed record LateWatch(
    Guid IssuerId,
    Guid? SecurityId,
    Guid? ListingId,
    string Cusip,
    string MainCusip,
    DateOnly? Last,
    decimal? ReceiptRatio,
    bool Documented,
    LateCusipSeries Series
)
{
    internal bool Complete =>
        Documented
        && Last != null
        && MainCusip != null
        && Series is { ChainStatus: LateCusipChainStatus.Complete, QuarterBefore: not null }
        && Series.LastSettledOn == Last
        && Series.ChainCusips.Count > 0
        && Series.ChainCusips.Count == Series.ChainStartsOn.Count
        && Series.ChainCusips[^1] == MainCusip;

    internal string Live(DateOnly quarter) =>
        !Complete
            ? null
            : ChainedCusip.AliveAt(
                ChainedCusip.Read(Series.ChainCusips, Series.ChainStartsOn),
                quarter
            );

    internal IEnumerable<string> Numbers() =>
        (Series?.ChainCusips ?? []).Append(MainCusip).Append(Cusip).OfType<string>();

    internal bool Late(DateOnly date) => Last == null || date > Last;

    internal bool Ready(DateOnly date) =>
        Complete
        && date.AddDays(HolderContinuity.DaysToReport) <= DateOnly.FromDateTime(DateTime.UtcNow)
        && (Series.StopsBefore == null || date < Series.StopsBefore);

    internal bool Same(LateWatch other) =>
        other != null
        && (this with { Series = null }) == (other with { Series = null })
        && Series?.Id == other.Series?.Id
        && Series?.DecisionVersion == other.Series?.DecisionVersion;

    internal static async Task<Dictionary<string, LateWatch>> Load(
        EquiblesFinancialDbContext db,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken token
    )
    {
        var documented = new CusipHandoverVerdictRepository(db).GetDocumentedHandovers();
        var aliases = db.Set<EquityIssuerCusipAlias>().AsNoTracking();
        if (issuerIds != null)
            aliases = aliases.Where(alias => issuerIds.Contains(alias.EquityIssuerId));
        var rows = await (
            from alias in aliases
            where alias.ProofKind != null && alias.ProofKind != CusipHandoverProof.SameNumber
            join watch in db.Set<LateCusipSeries>().Where(row => row.IsActive && row.IsConverted)
                on new { alias.EquityIssuerId, Cusip = alias.Cusip.ToUpper() } equals new
                {
                    watch.EquityIssuerId,
                    watch.Cusip,
                }
                into matches
            from series in matches.DefaultIfEmpty()
            select new
            {
                alias.EquityIssuerId,
                alias.Cusip,
                alias.LastSettledOn,
                alias.EquitySecurityId,
                // Keep each navigation on MainLine so query expansion can distribute it over
                // the two possible listings before the provider translates the projection.
                SecurityId = (Guid?)UsEquityDirectory.MainLine(alias.Issuer).EquitySecurityId,
                ListingId = (Guid?)UsEquityDirectory.MainLine(alias.Issuer).Id,
                Main = UsEquityDirectory.MainLine(alias.Issuer).Security.Cusip,
                Kind = (EquitySecurityKind?)
                    UsEquityDirectory.MainLine(alias.Issuer).Security.SecurityType,
                Registration = (ListedSecurityType?)
                    UsEquityDirectory.MainLine(alias.Issuer).Security.RegistrationType,
                UsEquityDirectory.MainLine(alias.Issuer).Security.RegistrationTitle,
                Documented = documented.Any(proof =>
                    proof.EquityIssuerId == alias.EquityIssuerId && proof.Cusip == alias.Cusip
                ),
                Series = series,
            }
        )
            .AsNoTracking()
            .ToListAsync(token);
        return rows.Where(row =>
                (row.EquitySecurityId == null || row.EquitySecurityId == row.SecurityId)
                && !string.Equals(row.Main, row.Cusip, StringComparison.OrdinalIgnoreCase)
                && row.Kind
                    is null
                        or EquitySecurityKind.Unknown
                        or EquitySecurityKind.OrdinaryShare
                        or EquitySecurityKind.DepositaryReceipt
                && row.Registration
                    is null
                        or ListedSecurityType.Unknown
                        or ListedSecurityType.CommonShares
            )
            .ToDictionary(
                row => row.Cusip,
                row => new LateWatch(
                    row.EquityIssuerId,
                    row.SecurityId,
                    row.ListingId,
                    row.Cusip.ToUpperInvariant(),
                    row.Main?.ToUpperInvariant(),
                    row.LastSettledOn ?? row.Series?.LastSettledOn,
                    HolderRatio.SharesPerReceipt(row.RegistrationTitle),
                    row.Documented,
                    row.Series
                ),
                StringComparer.OrdinalIgnoreCase
            );
    }

    internal static bool Outright(InstitutionalHolding row) =>
        row
            is {
                FilingType: FilingType.Form13F,
                ShareType: ShareType.Shares,
                OptionType: null,
                ListedTicker: null
            };
}
