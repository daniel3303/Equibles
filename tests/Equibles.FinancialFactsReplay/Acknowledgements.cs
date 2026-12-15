using Newtonsoft.Json;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// The gate's allow-list (acknowledged.json): each entry names one figure a PR knowingly newly serves
/// as wrong, or knowingly refuses on a served latest period, and why. An entry matches one
/// violation exactly (kind, filer, concept, unit, period and value), so it can never wave through
/// another figure; an entry nothing matches is reported as stale.
/// </summary>
public sealed class Acknowledgement
{
    [JsonProperty("kind")]
    public string Kind { get; set; }

    [JsonProperty("cik")]
    public long Cik { get; set; }

    [JsonProperty("concept")]
    public string Concept { get; set; }

    [JsonProperty("unit")]
    public string Unit { get; set; }

    [JsonProperty("periodStart")]
    public DateOnly? PeriodStart { get; set; }

    [JsonProperty("periodEnd")]
    public DateOnly PeriodEnd { get; set; }

    [JsonProperty("value")]
    public decimal Value { get; set; }

    [JsonProperty("reason")]
    public string Reason { get; set; }

    public static string KindName(ViolationKind kind) =>
        kind switch
        {
            ViolationKind.NewlyServesWrong => "newly-serves-wrong",
            ViolationKind.RefusesServedLatest => "refuses-served-latest",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    public bool Matches(Violation violation) =>
        Kind == KindName(violation.Kind)
        && Cik == violation.Cik
        && Concept == violation.Concept
        && Unit == violation.Unit
        && PeriodStart == violation.PeriodStart
        && PeriodEnd == violation.PeriodEnd
        && FactJudges.ApproximatelyEqual(Value, violation.Value);

    public static List<Acknowledgement> Load(string path)
    {
        if (path == null || !File.Exists(path))
            return [];
        var entries =
            JsonConvert.DeserializeObject<List<Acknowledgement>>(File.ReadAllText(path)) ?? [];
        var unexplained = entries.Where(e => string.IsNullOrWhiteSpace(e.Reason)).ToList();
        if (unexplained.Count > 0)
            throw new InvalidOperationException(
                $"{path}: every acknowledgement needs a reason; {unexplained.Count} have none."
            );
        return entries;
    }
}
