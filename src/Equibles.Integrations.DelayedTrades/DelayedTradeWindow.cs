namespace Equibles.Integrations.DelayedTrades;

// The two sessions a venue serves: the one in progress and the last settled one, each as one file or as many parts.
public enum DelayedTradeWindow
{
    CurrentSession = 0,
    PreviousSession = 1,
}
