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
        var reported = facts
            .OfType<RevenueFactEvidence>()
            .Select(fact =>
            {
                var valid = TryRead(fact, out var accession, out var document);
                return (IsValid: valid, fact.FiledDate, accession, document);
            });
        foreach (var (_, date, accession, document) in reported.Where(filing => filing.IsValid))
        {
            if (accession is { } a)
                Add(a, document, date);
            if (document is { } d)
                Add(d, accession, date);
        }

        // A reported identifier pair can connect accession-only and document-only evidence.
        // Every identifier in the connected component must agree before it can prove a match.
        var keys = new Dictionary<Identifier, Identifier?>();
        foreach (var id in filings.Keys.Where(id => !keys.ContainsKey(id)))
        {
            keys.Add(id, null);
            var component = new List<Identifier> { id };
            var conflict = false;
            var date = filings[id].Date;
            for (var i = 0; i < component.Count; i++)
            {
                var filing = filings[component[i]];
                conflict |= filing.ConflictingDate || filing.Date != date;
                foreach (var linked in filing.Links.Where(link => !keys.ContainsKey(link)))
                {
                    keys.Add(linked, null);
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

        if (fact.AccessionNumber is not null && accession is null)
            return false;
        if (fact.DocumentId is not null && document is null)
            return false;

        return accession.HasValue || document.HasValue;
    }

    internal static bool IsToken(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}
