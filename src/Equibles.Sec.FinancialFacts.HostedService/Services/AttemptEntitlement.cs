namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Whether a replay owes one document new attempts at reading its facts, beyond those it has spent.
/// <see cref="AttemptEntitlementReader"/> answers it, and a caller that did not ask has to say so with
/// <see cref="Unknown"/>.
/// </summary>
public enum AttemptEntitlement
{
    /// <summary>
    /// The stored rows that decide it could not be read, or not all of them. A document with spent attempts is neither
    /// read nor stamped then: the stamp of that read would hide for good what a replay owes it.
    /// </summary>
    Unknown,

    /// <summary>No replay newer than the document's last attempt gives it new ones. It keeps those it has left.</summary>
    NotDue,

    /// <summary>A replay newer than the document's last attempt reaches it, and it has not had the attempts of that one.</summary>
    Due,
}
