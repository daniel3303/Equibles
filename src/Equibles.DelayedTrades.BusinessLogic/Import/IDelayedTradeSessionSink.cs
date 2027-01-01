namespace Equibles.DelayedTrades.BusinessLogic.Import;

/// <summary>
/// Optional consumer of a settled session's own prints, for a deployment that derives more from
/// them than the daily bar. Nothing is registered by default. Every registered sink is offered a
/// session each time a settle pass finds it settled, whether that pass wrote it, re-derived it or
/// found it already marked, so a sink decides for itself whether it already holds the session.
/// Only the very file the daily bars were derived from is offered: a later or less complete one the
/// venue serves meanwhile is offered once a pass derives it.
/// One that throws never fails the settle, which names it in
/// <see cref="DelayedTradeSettleResult.SinkFailures"/>, and the settle is not repeated for it. The
/// settled file is kept on disk until every sink accepted it, so one that threw, or that the process
/// stopped under, is offered the same prints again after a restart and every hour, whatever the venue
/// serves by then, for as long as closing sessions are retained
/// (<see cref="Configuration.DelayedTradeScraperOptions.ClosingSessionRetentionDays"/>). A sink can
/// therefore be offered a session it stored just before a stop, and must store it idempotently. A
/// session read from parts is not kept this way: it comes again only with a later settle pass.
/// </summary>
public interface IDelayedTradeSessionSink
{
    Task Accept(DelayedTradeSettledSession session, CancellationToken cancellationToken);
}
