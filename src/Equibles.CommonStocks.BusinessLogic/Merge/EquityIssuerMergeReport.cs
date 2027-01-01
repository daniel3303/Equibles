namespace Equibles.CommonStocks.BusinessLogic.Merge;

public sealed class EquityIssuerMergeRequest
{
    public Guid RetiredIssuerId { get; init; }
    public Guid SurvivingIssuerId { get; init; }
    public string EvidenceKind { get; init; }
    public IReadOnlyList<Guid> EvidenceSourceRecordIds { get; init; } = [];
    public string MergedBy { get; init; }

    // Accession prefixes of retired facts that are withdrawn because the survivor's source governs them.
    public IReadOnlyList<string> WithdrawnFactPrefixes { get; init; } = [];

    // Stored report forms of retired facts withdrawn for the same reason, for a source whose accessions carry no
    // prefix of their own.
    public IReadOnlyList<string> WithdrawnFactForms { get; init; } = [];

    // The survivor's own figures govern only the periods ending by this date: the withdrawals above then remove
    // only those periods, and the retired issuer's later figures follow the merge beside the survivor's.
    public DateOnly? SurvivorFiguresGovernThrough { get; init; }

    // False runs every step and rolls back, so a preview reports exactly what a merge would do.
    public bool Execute { get; init; }

    // True folds a successor registrant's shell into the predecessor issuer that kept the company's
    // history: the survivor adopts the retired issuer's CIK and name, keeps its own CIK as a secondary
    // CIK, and each retired listing that repeats a survivor listing's ticker folds into that listing.
    public bool SuccessorFold { get; init; }
}

/// <summary>Rows of one table that followed (or would follow) a merge.</summary>
public sealed class EquityReferenceChange
{
    public string Table { get; init; }
    public string Column { get; init; }
    public long Moved { get; set; }

    // Retired rows dropped because the survivor holds the same unique key.
    public long DroppedDuplicates { get; set; }

    // Retired rows dropped because their builder derives the survivor's again.
    public long Dropped { get; set; }
}

/// <summary>Retired rows of one report figure table withdrawn because the survivor's source governs them.</summary>
public sealed record EquityFigureWithdrawal(string Table, int Rows);

/// <summary>A dropped duplicate row and the survivor row that replaced it.</summary>
public sealed record EquityKeyRemap(string Table, Guid RetiredKey, Guid SurvivorKey);

public sealed class EquityIssuerMergeReport
{
    public Guid RetiredIssuerId { get; init; }
    public Guid SurvivingIssuerId { get; init; }
    public bool Executed { get; set; }

    // Counts every report figure table (EquityReferenceRule.ReportFigures); Withdrawals splits it by table.
    public int WithdrawnFacts { get; set; }
    public List<EquityFigureWithdrawal> Withdrawals { get; init; } = [];
    public List<string> Refusals { get; init; } = [];

    // A listing fold guard refused the merge for now: its reasons are among the refusals, and the same merge may go
    // through once they clear.
    public bool Held { get; set; }
    public List<EquityReferenceChange> Changes { get; init; } = [];
    public List<EquityKeyRemap> Remaps { get; init; } = [];

    public bool IsClean => Refusals.Count == 0;

    internal EquityReferenceChange Change(string table, string column)
    {
        var change = Changes.FirstOrDefault(row => row.Table == table && row.Column == column);
        if (change != null)
            return change;
        change = new EquityReferenceChange { Table = table, Column = column };
        Changes.Add(change);
        return change;
    }
}
