namespace Equibles.Integrations.Sec.Models;

/// <summary>One query of SEC's full-text search.</summary>
/// <param name="Phrase">The exact text to find.</param>
/// <param name="RootForms">
/// Form types without "/A". A root form returns its originals and its amendments; a list that also
/// names an "/A" form makes SEC return amendments alone.
/// </param>
/// <param name="From">First filing day.</param>
/// <param name="Through">Last filing day.</param>
public sealed record SecFullTextSearchQuery(
    string Phrase,
    IReadOnlyList<string> RootForms,
    DateOnly From,
    DateOnly Through
);
