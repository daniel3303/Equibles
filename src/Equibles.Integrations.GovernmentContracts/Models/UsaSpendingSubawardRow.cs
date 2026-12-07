namespace Equibles.Integrations.GovernmentContracts.Models;

/// <summary>
/// One subaward report of USAspending's contract subawards download: a prime contractor
/// reporting a subcontract it placed under a prime award. Only the fields the import reads.
/// </summary>
public sealed record UsaSpendingSubawardRow(
    string ReportId,
    string PrimeAwardKey,
    string AwardingAgency,
    string PrimeUei,
    string PrimeName,
    string PrimeParentUei,
    string PrimeParentName,
    string PrimeCountryCode,
    string SubcontractorUei,
    string SubcontractorName,
    string SubcontractorParentUei,
    string SubcontractorParentName,
    string SubcontractorCountryCode,
    DateOnly? ActionDate,
    string Description
);
