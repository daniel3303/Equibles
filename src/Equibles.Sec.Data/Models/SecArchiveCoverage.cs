namespace Equibles.Sec.Data.Models;

/// <summary>Accession counts of one archive selection. The three after the first add up to it.</summary>
public sealed record SecArchiveCoverage(
    int Selected,
    int Verified,
    int AssociationOnly,
    int Unresolved,
    int AwaitingChunks
);
