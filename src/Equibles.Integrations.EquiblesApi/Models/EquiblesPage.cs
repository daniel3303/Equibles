namespace Equibles.Integrations.EquiblesApi.Models;

// The REST list envelope: { data: [...], meta: { hasMore } }.
internal class EquiblesPage<T>
{
    public List<T> Data { get; set; } = [];
    public EquiblesPageMeta Meta { get; set; }
    public EquiblesListingNotice ListingNotice { get; set; }
}

internal class EquiblesPageMeta
{
    public bool HasMore { get; set; }
}
