using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic;

/// <summary>
/// One block of a submission header with the role it states: the registrant's CIK without
/// padding, the block's position in the header, and its name and file number where stated.
/// </summary>
public sealed record SecSubmissionPartyEvidence(
    SecSubmissionPartyRole Role,
    string Cik,
    int BlockOrdinal,
    string ConformedName,
    string FileNumber
);
