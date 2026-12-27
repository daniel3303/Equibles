using System.Text.Json;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Ordered concepts from one report's profit or loss presentation. This is evidence of membership
/// only. Neither values nor a statement reconstructed from a subset of a filing are stored here.
/// </summary>
public sealed record EsefIncomePresentation(
    int Version,
    IReadOnlyList<EsefIncomePresentation.Row> Rows
)
{
    public sealed record Row(Guid ConceptId, string Label);

    public const int CurrentVersion = 1;
    public const int MaxRows = 512;

    public static EsefIncomePresentation Read(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 1_000_000)
            return null;

        try
        {
            var result = JsonSerializer.Deserialize<EsefIncomePresentation>(json);
            if (
                result is not { Version: CurrentVersion, Rows.Count: > 0 and <= MaxRows }
                || result.Rows.Any(row =>
                    row == null || row.ConceptId == Guid.Empty || row.Label is { Length: > 512 }
                )
                || result.Rows.DistinctBy(row => row.ConceptId).Count() != result.Rows.Count
            )
                return null;
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
