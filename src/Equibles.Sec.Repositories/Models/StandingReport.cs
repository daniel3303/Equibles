namespace Equibles.Sec.Repositories.Models;

/// <summary>The main document for a marked copy and the filing day used for passage comparison.</summary>
public readonly record struct StandingReport(Guid DocumentId, DateTime FilingDay);
