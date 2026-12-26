namespace Equibles.Sec.Repositories.Models;

/// <summary>One stored copy of a report, with what decides whether and how it is compared.</summary>
public record ReportCopy
{
    public Guid DocumentId { get; set; }

    public ReportKey Key { get; init; }

    public Guid ContentId { get; set; }

    public int LineCount { get; set; }

    public long TextSize { get; set; }

    public int ContentVersion { get; set; }

    public DateOnly ReportingDate { get; set; }

    /// <summary>The page as filed can be shown.</summary>
    public bool HasOriginal { get; set; }

    /// <summary>Its text can be written again from what is stored.</summary>
    public bool CanBeRebuilt { get; set; }
}
