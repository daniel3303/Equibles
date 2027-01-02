namespace Equibles.Worker.Host;

internal sealed class RuntimeGcPauseDuration : IGcPauseDuration
{
    public TimeSpan GetTotalPauseDuration() => GC.GetTotalPauseDuration();
}
