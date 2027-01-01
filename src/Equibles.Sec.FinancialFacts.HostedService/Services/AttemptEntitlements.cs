namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The answers of one lookup, with the European reports whose stored rows it compared and the leads it found for them
/// by then, which a list the sweep made earlier can differ from.
/// </summary>
internal sealed record AttemptEntitlements(
    IReadOnlyDictionary<Guid, AttemptEntitlement> Answers,
    IReadOnlyCollection<Guid> ComparedReports,
    IReadOnlyCollection<Guid> ScaleLeads,
    IReadOnlyCollection<Guid> CurrencyLeads
)
{
    public AttemptEntitlement Of(Guid documentId) =>
        Answers.GetValueOrDefault(documentId, AttemptEntitlement.Unknown);
}
