namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>Observations only. Each axis describes the page independently of the others.</summary>
public sealed class PrintedPerShareReading
{
    public const int Version = 1;

    public string Status => Figures == 0 ? "Empty" : "Observed";
    public int Figures { get; internal set; }
    public Dictionary<SignEvidence, int> Signs { get; } = [];
    public Dictionary<UnitEvidence, int> Units { get; } = [];
    public Dictionary<FormatEvidence, int> Formats { get; } = [];
    public Dictionary<ScaleEvidence, int> Scales { get; } = [];
    public IReadOnlyList<PrintedPerShareExample> Examples { get; internal set; } = [];
    public bool Truncated => Figures > Examples.Count;
}

public enum SignEvidence
{
    Unmarked,
    Ambiguous,
    Agrees,
    Disagrees,
}

public enum UnitEvidence
{
    None,
    Main,
    Minor,
    Conflicting,
}

public enum FormatEvidence
{
    Unknown,
    AsDeclared,
    Reinterpreted,
    GroupAfterZero,
    AmbiguousGroup,
    SplitDigits,
}

public enum ScaleEvidence
{
    Inconclusive,
    Candidate,
    PrecisionConsistent,
    Agrees,
    Disagrees,
}

public sealed record PrintedPerShareExample(
    int Occurrence,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Tag,
    string Unit,
    string Printed,
    string Before,
    string After,
    string MainUnit,
    string MinorUnit,
    string Sign,
    int? FiledScale,
    int? Decimals,
    string Format,
    decimal Value,
    SignEvidence SignEvidence,
    UnitEvidence UnitEvidence,
    FormatEvidence FormatEvidence,
    ScaleEvidence ScaleEvidence
);
