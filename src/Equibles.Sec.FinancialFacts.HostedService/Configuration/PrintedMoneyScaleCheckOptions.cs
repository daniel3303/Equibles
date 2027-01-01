namespace Equibles.Sec.FinancialFacts.HostedService.Configuration;

/// <summary>
/// Controls the pass that compares the units European reports print with the scale of their money tags. It reads stored
/// reports only and changes no figure.
/// </summary>
public class PrintedMoneyScaleCheckOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Also observe printed per-share figures in reports the money check has read.</summary>
    public bool PerShareEnabled { get; set; }

    /// <summary>The reports judged in one batch, one at a time.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>The time from the start of one batch to the next while reports are still to be judged.</summary>
    public int DrainIntervalSeconds { get; set; } = 60;

    /// <summary>The time one report may take. One over it is recorded as timed out and not tried again.</summary>
    public int MaxSecondsPerReport { get; set; } = 60;
}
