namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// The single registrant a recipient profile supports as parent: a representative
/// level-qualified hash plus EVERY name that registrant has carried, so exact-match
/// resolution can try the current legal name and its predecessors alike (a renamed
/// registrant is one owner, and any of its names may be the one our stock universe
/// stores).
/// </summary>
public class RecipientParentChoice
{
    public string ParentId { get; set; }

    public List<string> Names { get; set; } = [];

    /// <summary>
    /// True when the choice only exists because history entries naming the recipient itself
    /// were set aside; logged so the recipients this rule newly resolves can be audited.
    /// </summary>
    public bool ResolvedByDroppingSelfEntries { get; set; }

    /// <summary>
    /// True when the registrant is the recipient itself, by its own DUNS or UEI: SAM names no
    /// owner, and the names are the recipient's own under other spellings or earlier names.
    /// </summary>
    public bool IsRecipientItself { get; set; }
}
