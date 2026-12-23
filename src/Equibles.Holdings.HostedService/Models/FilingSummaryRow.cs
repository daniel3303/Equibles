using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.HostedService.Models;

/// <summary>One group of an accession's stored holdings rows, summed for its filing rollup.</summary>
public record FilingSummaryRow(
    string AccessionNumber,
    Guid InstitutionalHolderId,
    DateOnly FilingDate,
    DateOnly ReportDate,
    bool IsAmendment,
    FilingType FilingType,
    int PositionCount,
    long TotalValue
);
