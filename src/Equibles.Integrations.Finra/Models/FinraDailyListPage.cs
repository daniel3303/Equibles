namespace Equibles.Integrations.Finra.Models;

public sealed record FinraDailyListPage(
    int Offset,
    int Total,
    string SchemaVersion,
    DateTimeOffset? ResponseDate,
    IReadOnlyList<FinraDailyListRecord> Records
);
