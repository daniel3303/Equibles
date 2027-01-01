# Ask your AI assistant which stocks institutions hold most

Equibles ranks every stock and ETF by how widely institutions hold it across their SEC Form 13F filings, and exposes the ranking through the MCP server, so you can ask your AI assistant which of them institutions are crowding into — and whether that crowd is growing or shrinking. Each ETF ranks on its own holders, a company's share classes rank together, and an institution counts once per row. The web portal shows the same ranking at `/holdings/most-held`.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Let the worker run after startup so 13F filings have been imported for at least one quarter (two quarters for the quarter-over-quarter view).

## Ask for the ranking

Ask a market-wide question:

- "Which stocks are held by the most institutions right now?"
- "Show me the stocks with the biggest jump in institutional ownership this quarter."
- "Rank stocks by total institutional dollar value held."
- "Which ETFs do the most institutions hold?"

The assistant calls the `GetMostHeldStocks` tool. By default it ranks by the number of 13F filers reporting each one for the latest available quarter; ask for the quarter-over-quarter change in filer count (a warming / cooling view) or for total reported dollar value instead. Pass a report date (YYYY-MM-DD) to pin a specific quarter, and ask for more or fewer than the default 25 stocks.

## What you should see

A Markdown table of stocks and ETFs for the chosen quarter. Each row shows the number of 13F filers holding the security, the change in filer count versus the prior quarter, the total reported value and its change, and its share of the whole 13F universe — so you can see both how crowded it is and whether institutions are still piling in or backing out. A `-` in the company column is an ETF whose fund name is not on record. Only securities that trade today are listed, also for past quarters.

Right after a quarter ends, its first filings take about an hour to appear in the ranking. Until then you get the quarter before it, with a note that says so.

If the reply is empty or the change columns are blank, only one quarter of 13F data has been imported so far — let the worker keep running, then ask again once a second quarter is on file.
