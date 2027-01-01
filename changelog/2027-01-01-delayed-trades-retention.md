### Fixed

- Keep an exchange's closing trades file on disk before its readings are saved, and settle the session from that file alone when the database writes failed, after a restart too (`DelayedTradeSessionFileStore`). The file was kept last, so one failed write could lose a whole session.
- Ask for the closing file again when a market that traded that day answers with no file, an empty one or an older session's. Such an answer ended the day's polls as if it were a holiday. A day without a trade still ends at once, and a day that ends without a whole closing file is reported.
- Refresh the closing file once after the intraday window, so trades published late reach a session settled from it. An older copy of the file never replaces the one kept.
- Offer a settled session again to a session sink that failed, or that a restart interrupted (`IDelayedTradeSessionSink`). The settled file is now kept on disk until every sink accepted it and is offered every hour, without a request to the exchange or a change to the daily prices, for as long as closing files are retained (`DelayedTradeScraper:ClosingSessionRetentionDays`). A session no sink could take in that time is reported.
