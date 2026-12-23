using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// One event of a stored notice, as the reader this release ships reads its text: a notice of several share classes is
// stored once and is one of these for each class.
public sealed record NordicStoredNotice(
    NasdaqNordicNoticeAddress Address,
    // The publisher's own number of the notice, the same whichever address and language it was read by.
    string DisclosureId,
    DateTime PublishedAt,
    NasdaqNordicNoticeEvent Event
);
