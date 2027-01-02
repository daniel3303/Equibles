namespace Equibles.Sec.FinancialFacts.HostedService.Configuration;

public class FilingPresentationReplayOptions
{
    public const string SectionName = "FilingPresentationReplay";

    /// <summary>Maximum captures to open per cycle. Zero pauses the replay.</summary>
    public int BatchSize { get; set; } = 4;
}
