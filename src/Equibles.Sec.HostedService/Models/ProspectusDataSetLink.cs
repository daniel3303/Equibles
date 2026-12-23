namespace Equibles.Sec.HostedService.Models;

/// <summary>One prospectus data-set archive on SEC's catalogue page, with the days it covers.</summary>
public record ProspectusDataSetLink(
    string FileName,
    string Url,
    DateOnly PeriodStart,
    DateOnly PeriodEnd
);
