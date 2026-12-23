using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// What one notice says of one share on one board: that it arrives there, leaves, or trades on under another ISIN or symbol.
// A move is two claims.
public sealed record NordicNoticeClaim(
    NordicStoredNotice Notice,
    NasdaqNordicCategory Board,
    NordicNoticeStep Step,
    // The local midnight the statement takes effect at, in UTC.
    DateTime EffectiveAt
)
{
    public NasdaqNordicNoticeEvent Event => Notice.Event;
    public string Isin => Notice.Event.Isin;

    // Why a later notice of the share keeps this one from being applied; null while none does.
    public string Held { get; init; }

    // Whether it says anything of the share under this ISIN; a change of ISIN speaks of both.
    public bool Concerns(string isin) => Isin == isin || Notice.Event.FormerIsin == isin;

    public bool Concerns(NordicNoticeClaim other) =>
        Board == other.Board
        && (Concerns(other.Isin) || other.Event.FormerIsin is { } former && Concerns(former));
}
