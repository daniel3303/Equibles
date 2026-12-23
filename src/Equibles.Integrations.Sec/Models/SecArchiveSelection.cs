namespace Equibles.Integrations.Sec.Models;

/// <summary>The exact CIKs, forms and inclusive filing dates for an archive run.</summary>
public sealed record SecArchiveSelection(
    IReadOnlyCollection<string> Ciks,
    IReadOnlyCollection<string> Forms,
    DateOnly FiledFrom,
    DateOnly FiledThrough
);
