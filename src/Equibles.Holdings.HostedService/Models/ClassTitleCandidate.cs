using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.HostedService.Models;

/// <summary>A stored 13D/13G filing whose share class title is due to be read.</summary>
public record ClassTitleCandidate(
    string AccessionNumber,
    FilingType FilingType,
    bool IsAmendment,
    DateOnly FilingDate,
    string Cik,
    bool IsTextFiling,
    bool IsFormatUnknown,
    int FailedReads
);
