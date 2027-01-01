using Equibles.DelayedTrades.BusinessLogic.Import;

namespace Equibles.UnitTests.DelayedTrades;

// A sink that derives its own store from a session's prints, as the contract lets one: a session it holds is skipped
// when the pass derived nothing new, and stored again when it was derived again.
internal class MinuteStoreSink : IDelayedTradeSessionSink
{
    // Runs before anything is stored, so a test can fail or interrupt the delivery.
    public Func<DelayedTradeSettledSession, Task> BeforeStore { get; set; } =
        _ => Task.CompletedTask;

    public List<(
        DateOnly Session,
        DelayedTradeSettleOutcome Outcome,
        bool IsWhole
    )> Offers { get; } = [];

    // The quantity stored of each session, per listing ticker.
    public Dictionary<DateOnly, Dictionary<string, decimal>> Stored { get; } = [];

    public async Task Accept(
        DelayedTradeSettledSession session,
        CancellationToken cancellationToken
    )
    {
        Offers.Add((session.SessionDate, session.Outcome, session.IsWhole));
        await BeforeStore(session);
        if (
            session.Outcome == DelayedTradeSettleOutcome.AlreadyImported
            && Stored.ContainsKey(session.SessionDate)
        )
            return;
        Stored[session.SessionDate] = (await session.ReadPrints(cancellationToken))
            .GroupBy(print => print.Listing.Ticker)
            .ToDictionary(line => line.Key, line => line.Sum(print => print.Print.Quantity));
    }

    public void Fail() =>
        BeforeStore = _ => throw new InvalidOperationException("the sink's own store is down");

    public void Recover() => BeforeStore = _ => Task.CompletedTask;
}
