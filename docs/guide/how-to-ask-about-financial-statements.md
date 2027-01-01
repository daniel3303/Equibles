# Ask your AI assistant about a company's financial statements

Equibles parses the structured XBRL facts in a company's SEC filings and exposes them through the MCP server, so you can ask your AI assistant for a full financial statement, follow a single metric over time, or compare one figure across competitors — all keyed by ticker.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Let the worker run for a while after first startup so the financial-statement scraper has imported the XBRL facts. It needs no API key — the data comes from SEC EDGAR.

## Ask for a full statement

Name a company, a statement, and a period:

- "Show me Apple's income statement for fiscal 2024."
- "What did Microsoft's balance sheet look like last fiscal year?"
- "Pull NVDA's cash-flow statement for its latest annual period."

The assistant calls the `GetFinancialStatement` tool and replies with the standard line items — revenue, net income, total assets, operating cash flow, and the rest — for the fiscal year and period you asked for, using the latest restated values. Every line is anchored to one statement period end. Quarterly flow rows always span one quarter: when a filer reports only cumulative facts in a currency, the tool derives the quarter by exact subtraction from the compatible preceding cumulative fact and marks its basis; an unprovable YTD-only line is omitted. Most filers report no fourth quarter of their own, so when you ask for Q4 explicitly, an income or cash-flow line the filer did not report for the quarter is the fiscal year less its first nine months, marked "Derived quarter". A reported fourth quarter always comes first. If the first two quarters disagree with a repeatedly reported first half by more than rounding, the standalone revenue statement can use the filed nine-month total when the same report confirms it with a separate third quarter. A history still has to add up using the quarters it shows. Per-share figures and share counts appear only where the filer reported the quarter, and a Q4 balance sheet shows the reported year-end balances. Without an explicit Q4 the tool never lands on a derived fourth quarter.

## Follow one metric over time

To track a single concept across periods rather than a whole statement:

- "How has Apple's revenue changed over the last several years?"
- "Show me Tesla's diluted EPS history."

The assistant uses `GetFinancialFact`, which returns a time series with the exact start/end span: one row per fiscal period for flows such as revenue, and one row per as-of date for balances and share counts. For additive income and cash-flow lines a missing fourth quarter shows as (derived) when one tag of the line states the year and all three preceding quarters exactly as shown, even when the rows shown carry different tags. If later filings correct the quarters and confirm the original nine-month total against an unchanged year, the calculated fourth quarter dates from that confirmation. Form-filtered and originally reported reads show filed figures only. An originally reported read gives the earliest filing on record for each period, with that filing's own form, date and accession. Its Source Report column says whether that filing is the report on that period, an amendment of it or a later report that repeats the period, and reads "earliest available" where the filing's own period does not settle it: structured data can begin after a period's first report, so an earlier report may state another figure. Common concepts include revenue, net income, diluted EPS, total assets, and operating cash flow. If the alias ends more than roughly 18 months before the company's other structured facts, the result warns that the filer may have switched XBRL tags; an absent recent row is not treated as proof that the measure stopped. A figure marked as not confirmed is one a filing states but the server does not hold as a fact, for the reason the note under the table gives. Both tools show it only where they have nothing else for the period. Read it with its note and leave it out of calculations: the tools do, and it never appears in a peer comparison.

## Compare companies side by side

To put the same figure next to several peers:

- "Compare net income across AAPL, MSFT, and GOOGL for the latest fiscal year."

The assistant calls `CompareFinancialFact`, returning one row per ticker for the period — any company with no data for that period is listed separately so the comparison stays honest.

## What you should see

A Markdown table (or several) with figures taken directly from the company's XBRL filings, labelled by fiscal year, fiscal period, period start, and period end. Values are the latest restated numbers unless you ask for them as originally reported, which gives the earliest filing on record and says which report it is. A canonical periodic report (10-K, 10-Q, 20-F, or 40-F, including amendments) outranks a later proxy that repeats the same period's figure in rounded form.

If a statement or metric is missing, the most likely reasons are that the scraper hasn't imported that company's XBRL facts yet, or the company doesn't tag that concept. For a breakdown of revenue by segment, geography, or product — which lives in dimensional facts rather than the standard statements — see [Ask your AI assistant for a company's revenue breakdown](how-to-ask-about-revenue-breakdown.md).

To read the same statements in the browser, see [View a company's financial statements (SEC XBRL)](how-to-view-financial-statements.md).
