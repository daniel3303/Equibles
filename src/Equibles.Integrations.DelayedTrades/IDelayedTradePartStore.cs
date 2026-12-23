namespace Equibles.Integrations.DelayedTrades;

// Where a session read part by part finds the parts it already holds and keeps the ones it had to fetch, so a
// read that fails half way, or runs again, fetches each part from the venue once.
public interface IDelayedTradePartStore
{
    // The bytes held for the part, or null when none are.
    byte[] Held(DelayedTradePart part);

    void Keep(DelayedTradePart part, byte[] content);
}
