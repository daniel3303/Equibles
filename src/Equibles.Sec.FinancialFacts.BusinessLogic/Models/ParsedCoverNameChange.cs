namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// A registrant name change stated on an inline-XBRL filing cover for one CIK: the displayed
/// registrant name (<c>dei:EntityRegistrantName</c>, following <c>-sec-ix-hidden</c> when hidden)
/// and the tagged former legal name (<c>dei:EntityInformationFormerLegalOrRegisteredName</c>),
/// emitted only when both are unambiguous and differ by normalized comparison key.
/// </summary>
public record ParsedCoverNameChange(
    string Cik,
    string RegistrantName,
    string FormerName,
    DateOnly? EventDate
);
