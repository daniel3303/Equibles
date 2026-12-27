namespace Equibles.Integrations.Sec.Models;

/// <summary>One document of a filing. A filing whose documents match more than once has several.</summary>
/// <param name="Id">SEC's own key of the document.</param>
/// <param name="Ciks">Every CIK in SEC's order, without leading zeros; the subject company comes first.</param>
public sealed record SecFullTextSearchHit(
    string Id,
    string AccessionNumber,
    DateOnly FilingDate,
    string Form,
    IReadOnlyList<string> Ciks
);
