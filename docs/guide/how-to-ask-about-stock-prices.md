# Ask your AI assistant about a stock's price history

Equibles imports daily OHLCV (Open, High, Low, Close, Volume) price history from your [Equibles account](../../README.md#prices-from-your-equibles-account) and exposes it through the MCP server, so you can ask your AI assistant for a stock's recent prices over a window you choose, or the latest close across a whole watchlist at once. The web portal charts the same prices on a stock profile — see [Explore a company's data on the web portal](tutorial-explore-stock.md) — while the assistant returns the values as a table.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Connect your [Equibles account](../../README.md#prices-from-your-equibles-account) and let the worker run, so the stock's daily prices have been imported.

## Ask about prices

Name a stock and the period you want, or list several tickers for a quick check:

- "What's AAPL's price history for the last three months?"
- "Show me Tesla's daily closes so far this year."
- "How did NVDA's stock move between 2024-01-01 and 2024-03-31?"
- "Give me MSFT's monthly prices since 2020."
- "What are the latest prices for AAPL, MSFT, and GOOG?"

For a single stock over a date range the assistant picks `GetStockPrices`; for the most recent close across one or more tickers it picks `GetLatestClosingPrices`. Mention a start and end date or a number of days and the assistant passes them through — otherwise it returns about the last year of daily bars, newest first.

## What you should see

- **`GetStockPrices`** — a table of daily bars with one row per trading day: Date, Open, High, Low, Close, and Volume. When it differs from Close, the table also includes `Adj Close`: the closing price adjusted for splits and cash dividends. Captured split and cash-dividend changes trigger a full-history refresh of the exact listed series, but stored rows do not certify which split basis the provider returned; do not infer a consistent total-return window from reconciliation status alone. Use the bars for charting, trend questions, or as the basis for the [technical indicators](how-to-ask-about-technical-indicators.md) Equibles computes on top of the same history.
  Ask for weekly or monthly prices to fit a long history in one answer. When a split divides a week or month and the stored history is not confirmed restated for it, that bar covers only the sessions since the split, is marked partial, and a `Sessions Covered` column names the split and the days. A deployment that verifies stored prices can divide a bar at a confirmed price discrepancy in the same way, and names it as one. Ask for the earlier part too (`includeAllSegments`) and it comes as a bar of its own; never add the volumes of the two or compare their prices.
- **`GetLatestClosingPrices`** — the most recent closing price, volume, and trailing closing range for each ticker you named, with the date of the latest session that closed at the 52-week high and at the low, ideal for a one-line portfolio or watchlist check. If the requested year crosses a recorded split, the starred range begins at the latest split so it never compares raw closes whose split basis is unknown.

If the reply says there's no price data, the stock's prices probably haven't been imported yet — confirm the worker has run, then try a large, liquid ticker such as AAPL.
