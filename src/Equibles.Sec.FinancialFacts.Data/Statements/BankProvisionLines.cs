namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>The us-gaap lines a bank's income statement states around its loan loss provision.</summary>
public static class BankProvisionLines
{
    /// <summary>Net interest income after the provision, which the filing states as one line.</summary>
    public const string AfterProvisionTag = BankSumEvidence.AfterProvision;

    /// <summary>
    /// <see cref="AfterProvisionTag"/>, then the tags of the provision itself. One filing can state several of
    /// those at different amounts.
    /// </summary>
    public static IReadOnlyList<string> Tags { get; } =
    [
        AfterProvisionTag,
        .. BankSumEvidence.Provision,
    ];
}
