namespace Equibles.Integrations.NasdaqNordic.Notices;

// One item of a notice search: what the exchange published and where; the listing facts are only on the page.
public sealed class NasdaqNordicNoticeItem
{
    public NasdaqNordicNoticeAddress Address { get; init; }
    public string Title { get; init; }
    public string Market { get; init; }
    public string Publisher { get; init; }
    public string Category { get; init; }
    public DateTime PublishedAt { get; init; }

    // Whether one of the three exchanges filed it as a share notice: a search also answers with the group's statistics
    // and with Iceland's notices.
    public bool IsEquityNotice => NasdaqNordicMarket.NoticeBoard(Publisher, Category) != null;
}
