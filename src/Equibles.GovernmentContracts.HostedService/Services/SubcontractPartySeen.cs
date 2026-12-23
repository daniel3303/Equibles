namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>What one fiscal year's reports say about one party: its newest name and country, and every parent they name for it.</summary>
internal sealed class SubcontractPartySeen
{
    public string Name { get; set; }
    public DateOnly NameAsOf { get; set; }
    public string NameReportId { get; set; }
    public string CountryCode { get; set; }
    public SortedSet<string> ParentNames { get; } = new(StringComparer.OrdinalIgnoreCase);
}
