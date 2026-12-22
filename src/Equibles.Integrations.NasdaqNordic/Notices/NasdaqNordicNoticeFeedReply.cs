namespace Equibles.Integrations.NasdaqNordic.Notices;

// One read of a feed: its newest items, and how many of them named no notice this can open.
public sealed record NasdaqNordicNoticeFeedReply(
    IReadOnlyList<NasdaqNordicNoticeItem> Items,
    int Unreadable
);
