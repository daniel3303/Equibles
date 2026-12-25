# Ask your AI assistant for technical indicators

Equibles computes technical indicators on demand from a stock's daily price history and exposes them through the MCP server, so you can ask your AI assistant for any of 66 indicators as numbers: moving averages (simple, exponential, weighted, Hull, volume-weighted, double and triple exponential, triangular, Kaufman adaptive, Tillson T3, Wilder smoothed, McGinley dynamic), linear regression, MACD, the percentage and absolute price oscillators, ADX, Aroon, the Vortex indicator, the Ichimoku Cloud, Parabolic SAR, Supertrend, Chandelier exits, traditional, Fibonacci and Camarilla pivot points, RSI, Connors RSI, the Stochastic Oscillator and Stochastic RSI, Williams %R, CCI, the Chande momentum oscillator, momentum, rate of change, TRIX, Know Sure Thing, the Coppock curve, the detrended price oscillator, the Awesome and Ultimate oscillators, Bull Bear Power, balance of power, the true strength index, the Fisher transform, Bollinger Bands, Keltner and Donchian channels, moving-average envelopes, Average True Range and its percent of the close, true range, standard deviation, historical volatility, the choppiness index, the mass index, On-Balance Volume, the accumulation/distribution line, price volume trend, the Chaikin oscillator, Money Flow Index, Chaikin Money Flow, relative volume, the force index, ease of movement and the volume oscillator. The web portal draws indicators on the stock's price chart (see [Explore a company's data on the web portal](tutorial-explore-stock.md)), while the assistant returns the computed values for a window you choose.

## Before you start

- Connect an AI assistant to the MCP server first, see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Connect your [Equibles account](../../README.md#prices-from-your-equibles-account) and let the worker run, so the stock's daily prices have been imported; the indicators are computed from that price history.

## Ask for indicators

Name a stock and the indicators you want, several at once if you like:

- "What are AAPL's RSI and 50 and 200-day moving averages?"
- "Is Tesla overbought on RSI and the stochastic oscillator?"
- "What's NVDA's 14-day Average True Range?"
- "Show me Microsoft's MACD and On-Balance Volume over the last three months."

The assistant calls `GetTechnicalIndicators` once with every indicator you named, for example `rsi, sma(50), sma(200)`. Mention a lookback (for example "14-day") and it becomes the indicator's parameter; `ListTechnicalIndicators` gives the assistant every indicator with its parameters.

## What you should see

One table over the recent trading days, newest first, with a column for each indicator line:

- **SMA and EMA**: the average close over the period; the EMA weights recent days more.
- **MACD**: the fast EMA minus the slow EMA, its signal line and the histogram between them.
- **RSI**: Wilder's 0 to 100 momentum gauge; above 70 reads overbought, below 30 oversold.
- **Stochastic Oscillator**: %K, where the close sits in its high-low range over the lookback, and %D, its smoothed signal line. Both run 0 to 100.
- **Bollinger Bands**: a middle band (the SMA of the close) with upper and lower bands a number of standard deviations away, plus %B and bandwidth. Wide bands mean high volatility.
- **Average True Range**: Wilder's average daily range, allowing for gaps, in the stock's price units.
- **On-Balance Volume**: a running total that adds a day's volume on up closes and subtracts it on down closes, starting at 0 on the first day of the window.
- **Accumulation/distribution line**: a running total of each day's volume weighted by where the close sits in its range, also counted from the first day of the window.
- **Pivot points**: support (S) and resistance (R) levels in force on each day, from the high, low and close of the session before it, or of the last few sessions with a parameter, such as `pivots(5)`.

A dash means the indicator has too little earlier history for that day, or that its look-back reaches across a stock split, where stored prices or volumes on the two sides may sit on different bases.

If the reply says there's no data, the stock's prices probably haven't been imported yet: confirm the worker has run, then try a large, liquid ticker such as AAPL.
