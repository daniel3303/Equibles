using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// What one notice says of one share on one board: that it arrives there, or that it leaves. A move is two claims.
public sealed record NordicNoticeClaim(
    NordicStoredNotice Notice,
    NasdaqNordicCategory Board,
    bool Arrives,
    // The local midnight the statement takes effect at, in UTC.
    DateTime EffectiveAt
)
{
    public NasdaqNordicNoticeEvent Event => Notice.Event;
    public string Isin => Notice.Event.Isin;

    // Why a later notice of the share keeps this one from being applied; null while none does.
    public string Held { get; init; }
}
