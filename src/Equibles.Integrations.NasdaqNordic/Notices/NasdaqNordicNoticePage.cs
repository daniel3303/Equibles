namespace Equibles.Integrations.NasdaqNordic.Notices;

// A notice page as text: one line per paragraph, line break or table row, and a tab between a row's cells.
public sealed class NasdaqNordicNoticePage
{
    public string DisclosureId { get; init; }

    // "publisher - category", as the page heads the notice.
    public string Source { get; init; }
    public string Headline { get; init; }
    public DateTime? PublishedAt { get; init; }
    public string Text { get; init; }
}
