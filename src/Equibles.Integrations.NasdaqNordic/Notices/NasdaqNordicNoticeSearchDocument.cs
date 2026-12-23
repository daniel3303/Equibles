namespace Equibles.Integrations.NasdaqNordic.Notices;

// The search's reply as the publisher writes it, reduced to what is read.
internal sealed class NasdaqNordicNoticeSearchDocument
{
    public ItemList Results { get; set; }
    public int? Count { get; set; }

    internal sealed class ItemList
    {
        public List<Entry> Item { get; set; }
    }

    internal sealed class Entry
    {
        public long? DisclosureId { get; set; }
        public string Headline { get; set; }
        public string Language { get; set; }
        public List<string> Languages { get; set; }
        public string CnsCategory { get; set; }
        public string Company { get; set; }
        public string Market { get; set; }
        public string Published { get; set; }
    }
}
