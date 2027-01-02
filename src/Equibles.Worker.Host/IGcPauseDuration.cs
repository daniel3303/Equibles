namespace Equibles.Worker.Host;

/// <summary>Total GC pause duration, injectable so tests can simulate a pause storm.</summary>
public interface IGcPauseDuration
{
    TimeSpan GetTotalPauseDuration();
}
