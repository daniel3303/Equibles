using System.ComponentModel.DataAnnotations;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>
/// A prime contractor or subcontractor of the subaward reports, by its SAM unique entity id:
/// what the reports and its USAspending recipient profile say about it, and the listed company
/// that identity resolved to. Kept apart from the yearly pairs so a change to the matching
/// rules re-decides the parties without downloading the reports again.
/// </summary>
public class GovernmentSubcontractParty
{
    [Key]
    [MaxLength(12)]
    public string Uei { get; set; }

    /// <summary>The name the newest report gives it.</summary>
    [Required]
    [MaxLength(512)]
    public string Name { get; set; }

    /// <summary>The action date of the report that name was read from.</summary>
    public DateOnly NameAsOf { get; set; }

    /// <summary>Its country as the reports write it ("USA").</summary>
    [MaxLength(8)]
    public string CountryCode { get; set; }

    /// <summary>
    /// Every parent name the reports of its newest fiscal year give it, newline-delimited. The
    /// reports copy SAM's hierarchy as it stood when each was filed, so a name here is evidence
    /// of an owner, never proof of one.
    /// </summary>
    [MaxLength(1024)]
    public string ReportedParentNames { get; set; }

    /// <summary>The USAspending recipient whose profile was read; null when it has none (an entity that never held a prime award).</summary>
    [MaxLength(64)]
    public string RecipientId { get; set; }

    /// <summary>
    /// The names that profile gives the party itself, newline-delimited: its own name, which can
    /// differ from the reports' spelling, and the names it carries where SAM lists it as its own parent.
    /// </summary>
    [MaxLength(1024)]
    public string ProfileNames { get; set; }

    /// <summary>
    /// Every name of the one other registrant the profile's parent history supports as owner,
    /// newline-delimited; null when the history names none, more than one, or only the party itself.
    /// </summary>
    [MaxLength(1024)]
    public string ParentNames { get; set; }

    /// <summary>
    /// When the profile was last read, "no recipient" included; null until the first reading.
    /// The party names no listed company before then: without a reading nothing says who owns it.
    /// </summary>
    public DateTime? ProfileReadAt { get; set; }

    /// <summary>When a reading last failed on the server side; cleared by the next reading. A failure keeps the last reading.</summary>
    public DateTime? ProfileFailedAt { get; set; }

    // A decision the import re-makes against the current directory every cycle, so no foreign key: a merged or
    // removed issuer drops out of the lookup and the next cycle corrects the row.
    public Guid? EquityIssuerId { get; set; }

    public GovernmentSubcontractPartyMatch Match { get; set; }

    /// <summary>The version of the matching rules that made the decision above.</summary>
    public int MatchingVersion { get; set; }
}
