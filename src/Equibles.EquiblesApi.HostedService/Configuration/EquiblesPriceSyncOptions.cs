namespace Equibles.EquiblesApi.HostedService.Configuration;

public class EquiblesPriceSyncOptions
{
    public const string SectionName = "EquiblesPriceSync";

    public int SleepIntervalHours { get; set; } = 6;
}
