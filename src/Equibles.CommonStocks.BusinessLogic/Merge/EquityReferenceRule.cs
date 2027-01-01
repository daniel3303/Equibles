namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>What a merge does with a retired row whose unique key the survivor already holds.</summary>
public enum EquityReferenceCollision
{
    Refuse,
    KeepSurvivor,
}

/// <summary>A column that holds another table's key, with or without a foreign key.</summary>
public sealed record EquityColumnReference(string Table, string Column);

/// <summary>
/// How one table's rows follow a merge. A table without a rule moves its rows and refuses any
/// unique-key collision with the survivor's rows.
/// </summary>
public sealed record EquityReferenceRule(string Table)
{
    public EquityReferenceCollision OnCollision { get; init; } = EquityReferenceCollision.Refuse;

    // A dropped duplicate's restrict-bound children move to the survivor's row only when allowed.
    public bool RekeyDependents { get; init; }

    // Under KeepSurvivor, a SQL condition on the table's own columns: when the retired row meets it and the survivor's
    // row does not, the survivor's row is the one dropped (its dependents follow the retired row, which then moves).
    public string PreferRetiredWhere { get; init; }

    // Columns that hold this table's key without a foreign key; they follow a dropped duplicate.
    public IReadOnlyList<EquityColumnReference> SoftReferences { get; init; } = [];

    // Rows that must never follow a merge, such as issuer-scoped prices observed on another venue.
    public bool RefuseAnyRow { get; init; }

    // Rows are figures of filed reports, so the issuer merge judges them as one set with FinancialFact: the same
    // withdrawals, governed range and one-source check, and the fiscal calendar of the figures that move. The table must
    // have EquityIssuerId (uuid, not generated), AccessionNumber and Form (text) and PeriodEnd (date). The manager sets
    // RefuseAnyRow on such a rule from whether the figures may follow. A rule for a listing key has no use for it.
    public bool ReportFigures { get; init; }

    // Rows derived from tables that follow the merge: the retired issuer's are dropped, never moved, and their builder
    // derives the survivor's again.
    public bool DropRetired { get; init; }

    // Proof tied to the previous owner cannot follow the row when its key changes.
    public IReadOnlyList<string> MoveResets { get; init; } = [];

    // Rows guarded by insert-time identity triggers are lifted out and re-inserted after the securities move.
    public bool Reinsert { get; init; }

    // Columns a re-inserted row leaves at their default, as an owner change through an update would reset them. Never the
    // column that holds the key a merge moves: rows to re-insert without it, or with it generated, refuse the merge.
    public IReadOnlyList<string> ReinsertResets { get; init; } = [];

    // Columns the survivor's own rows return to their default when two listings fold, because they were judged on
    // its series as it was before the retired listing's days joined it.
    public IReadOnlyList<string> SurvivorResets { get; init; } = [];

    // Rows with this column null are scoped to the issuer itself and never follow a merge.
    public string RefuseRowsWithout { get; init; }

    // A dropped duplicate is reported as a remap so dependents elsewhere can follow it; an
    // observation row (a price, a volume) has none, and thousands of them would only swell the audit.
    public bool RecordRemaps { get; init; } = true;
}

/// <summary>Supplies merge rules for tables a module owns.</summary>
public interface IEquityReferenceRules
{
    IEnumerable<EquityReferenceRule> Rules { get; }

    /// <summary>Rules for the module's tables that hold a listing key, applied when two listings of one ticker fold.</summary>
    IEnumerable<EquityReferenceRule> ListingRules => [];
}

public sealed class EquityReferencePolicy
{
    private readonly Dictionary<string, EquityReferenceRule> _rules;

    public EquityReferencePolicy(IEnumerable<EquityReferenceRule> rules)
    {
        _rules = new Dictionary<string, EquityReferenceRule>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            // Dropped before any other check, report figures would leave a merge unjudged and uncounted.
            if (rule.ReportFigures && rule.DropRetired)
                throw new InvalidOperationException(
                    $"The merge rule for table {rule.Table} declares report figures and drops them."
                );
            if (!_rules.TryAdd(rule.Table, rule))
                throw new InvalidOperationException($"Two merge rules name table {rule.Table}.");
        }
    }

    public EquityReferenceRule Rule(string table) => _rules.GetValueOrDefault(table);

    public IReadOnlyCollection<EquityReferenceRule> Rules => _rules.Values;
}
