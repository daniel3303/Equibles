# Ask your AI assistant for a company's revenue breakdown

Equibles reads the dimensional XBRL facts a company tags in its own SEC filings, on US GAAP axes or, for IFRS filers (Form 20-F and 40-F), on the IFRS 8 segment, geographical area and product axes, and exposes them through the MCP server, so you can ask your AI assistant how a company's revenue splits by business segment, geography, and product or service — and, when reported, how segment operating income and margins compare. This breakdown is available to AI assistants only; the web portal shows a company's headline financial statements per stock, not these disaggregated tables.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Let the worker run for a while after first startup so the financial-statement scraper has imported the company's XBRL facts. It needs no API key — the data comes from SEC EDGAR.

## Ask for a breakdown

Name a company and ask how its revenue splits:

- "Break down Apple's revenue by segment, geography, and product."
- "How does Microsoft's revenue split across business segments over the last few years?"
- "Show me NVDA's revenue by product and service."

The assistant calls the `GetRevenueBreakdown` tool and replies with one table per revenue axis the company actually reports — by segment, geography, and product or service. When the filer separately tags segment operating income, the answer also includes that table even if no dimensional revenue is present. Where a segment has income and positive revenue for exactly the same period, a derived segment operating-margin table follows. A segment the company renamed is shown under its newest filed name, and income filed under the older name is matched there unless it conflicts. A margin is left blank when its revenue and operating income come from filings of different dates and the older filing's own two amounts give a margin a point or more away, because the two filings disagree; both amounts stay in their tables. By default it covers the last 8 annual fiscal years; ask for fewer or more (up to 12) if you want a different window.

## What you should see

One or more annual Markdown tables in the assistant's reply. Revenue and operating income are the latest restated figures exactly as the company reported them, in its reporting currency (each table names it; nothing is converted), and are never estimated or allocated. Intersegment eliminations and other reconciling items are never shown as a segment. The table shows segment operating margin (`operating income ÷ revenue × 100`) as a percentage rounded to one decimal place. Unmatched cells show `—`.

If a table is missing or the reply says there's no breakdown, the most likely reasons are that the company doesn't disaggregate revenue on that axis in its filings, or the scraper hasn't imported its XBRL facts yet. Companies vary widely in how much they break out: a large, diversified issuer (for example AAPL or MSFT) is the best place to confirm the data is flowing.
