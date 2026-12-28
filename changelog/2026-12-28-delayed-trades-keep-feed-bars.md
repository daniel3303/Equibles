### Fixed

- Keep the closing price of a daily bar when a venue's delayed trades are settled (`DelayedTradeBarWriter`). Their last trade replaced the close of every bar the daily price feed had stored for the session, so one series mixed closing prices with last trades. A feed bar that traded now stays as it is. The delayed trades still add a session the feed left out, fill a row without volume or with prices no session can have, and re-derive the bars they wrote themselves. A session whose bars are all kept is marked as settled.
