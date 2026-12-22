using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// A stored notice with the event its text states, read by the reader this release ships.
public sealed record NordicStoredNotice(
    NasdaqNordicNoticeAddress Address,
    DateTime PublishedAt,
    NasdaqNordicNoticeEvent Event
);
