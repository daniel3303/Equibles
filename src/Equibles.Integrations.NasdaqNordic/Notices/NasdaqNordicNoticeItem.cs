namespace Equibles.Integrations.NasdaqNordic.Notices;

// One line of a notice feed: what the exchange published and where; the listing facts are only on the page.
public sealed class NasdaqNordicNoticeItem
{
    // The two categories that carry share listings; every other one is bonds, derivatives, funds or clearing.
    private static readonly string[] EquityCategories =
    [
        "Equity Market information",
        "First North Growth Market - Equities",
    ];

    public NasdaqNordicNoticeAddress Address { get; init; }
    public string Title { get; init; }
    public string Market { get; init; }
    public string Publisher { get; init; }
    public string Category { get; init; }
    public DateTime PublishedAt { get; init; }

    public bool IsEquityNotice =>
        IsEquityCategory(Category)
        && NasdaqNordicMarket.All.Any(market =>
            market.NoticeOrigin == Market || market.NoticeOrigin == Publisher
        );

    public static bool IsEquityCategory(string category) =>
        EquityCategories.Contains(category, StringComparer.Ordinal);
}
