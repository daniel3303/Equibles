#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

internal static class RevenueFilingIdentity
{
    internal readonly record struct Identifier(string Issuer, bool IsAccession, string Value);

    private sealed class Filing(DateOnly date)
    {
        public DateOnly Date { get; } = date;

        public bool ConflictingDate { get; set; }

        public HashSet<Identifier> Links { get; } = [];
    }

    internal static Dictionary<Identifier, Identifier?> Build(
        IEnumerable<RevenueFactEvidence?> facts
    )
    {
        var filings = new Dictionary<Identifier, Filing>();
        foreach (var fact in facts)
        {
            if (fact is null || !TryRead(fact, out var accession, out var document))
                continue;

            if (accession is { } a)
                Add(a, document, fact.FiledDate);
            if (document is { } d)
                Add(d, accession, fact.FiledDate);
        }

        // A reported identifier pair can connect accession-only and document-only evidence.
        // Every identifier in the connected component must agree before it can prove a match.
        var keys = new Dictionary<Identifier, Identifier?>();
        foreach (var id in filings.Keys)
        {
            if (!keys.TryAdd(id, null))
                continue;

            var component = new List<Identifier> { id };
            var conflict = false;
            var date = filings[id].Date;
            for (var i = 0; i < component.Count; i++)
            {
                var filing = filings[component[i]];
                conflict |= filing.ConflictingDate || filing.Date != date;
                foreach (var linked in filing.Links)
                {
                    if (keys.TryAdd(linked, null))
                        component.Add(linked);
                }
            }

            // A consistent component has at most one identifier of each kind.
            if (conflict || component.Count > 2)
                continue;

            var key = component.FirstOrDefault(x => x.IsAccession, id);
            foreach (var member in component)
                keys[member] = key;
        }

        return keys;

        void Add(Identifier id, Identifier? link, DateOnly date)
        {
            if (!filings.TryGetValue(id, out var filing))
                filings.Add(id, filing = new Filing(date));

            filing.ConflictingDate |= filing.Date != date;
            if (link is { } other)
                filing.Links.Add(other);
        }
    }

    internal static bool TryRead(
        RevenueFactEvidence fact,
        out Identifier? accession,
        out Identifier? document
    )
    {
        accession = null;
        document = null;
        if (!IsToken(fact.IssuerId) || fact.FiledDate == default)
            return false;

        if (IsToken(fact.AccessionNumber))
            accession = new(fact.IssuerId!, true, fact.AccessionNumber!);
        if (IsToken(fact.DocumentId))
            document = new(fact.IssuerId!, false, fact.DocumentId!);

        return (accession.HasValue || document.HasValue)
            && (fact.AccessionNumber is null || accession.HasValue)
            && (fact.DocumentId is null || document.HasValue);
    }

    internal static bool IsToken(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}
