namespace Equibles.Integrations.NasdaqNordic.Notices;

// One page of a notice search, newest first, and how many of its items named no notice this can open.
public sealed record NasdaqNordicNoticeSearchReply(
    IReadOnlyList<NasdaqNordicNoticeItem> Items,
    int Unreadable
);
