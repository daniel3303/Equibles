# Ask your AI assistant about funds in the directory

Equibles builds a directory of registered investment companies (mutual funds and ETFs) from the SEC Form N-PORT-P reports it ingests, and exposes it through the MCP server. You can ask your AI assistant to find a fund by name — even one of the big multi-series trusts that has no ticker of its own — and then pull that fund's profile and largest holdings. This directory is available to AI assistants only; the web portal shows fund disclosures per stock (on a company's profile), not a searchable fund directory.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Let the worker run for a while after first startup so the fund directory has been built from imported N-PORT-P reports. It needs no API key — the data comes from SEC EDGAR.

## Find a fund

Ask your assistant to search by fund name, registrant, or ticker:

- "Find the iShares Russell 2000 ETF."
- "Search the fund directory for Vanguard."
- "What fund has the ticker VOO?"

The assistant calls `SearchFunds`, which first requires every query word anywhere across the fund name, registrant, or ticker; punctuation and word order need not mirror the SEC row. If that strict search has no rows, it broadens to any query word. Verified share-class aliases such as VOO and VFIAX resolve their SEC series. The table is largest by net assets first and shows the **profile id**, ticker when present, fund type, net assets, stored rows, the fund's full reported investment-row count when available, and latest report date. Some multi-series trust reports retain only tracked-stock positions; compare the stored and reported counts before treating them as a complete portfolio.

No result is a coverage result, not evidence that the fund does not exist. Form NPORT-P covers registered management investment companies and ETFs organized as unit investment trusts; money market funds and small business investment companies do not file it. Operating companies and vehicles outside that filing regime are also out of scope. Fixed-income-only series can be absent because reports from multi-series trusts enter this tracked directory after at least one holding matches a tracked stock.

The profile id is the key to the next step — note it for the fund you care about. The big fund families (iShares, Vanguard, Fidelity) run many series under one registrant and often have no single ticker, so searching by name or registrant is the way to reach them.

## View a fund's profile and holdings

Ask for one fund's details using its profile id, SEC series id, stored ticker, or a verified share-class alias from the search:

- "Show me the profile for ishares-russell-2000-etf-s000002277."
- "What are VOO's largest holdings?"
- "How much does the Fidelity Contrafund hold, and in what?"
- "What did the iShares Russell 2000 ETF hold in March 2024?"

The assistant calls the `GetFundProfile` tool and replies with the fund's registrant and series, its latest reporting period, net and total assets, its full reported holding count when available, its stored holding count, and a table of its largest stored holdings — issuer name, CUSIP, position size, U.S.-dollar value, share of net assets, and asset category, largest first.

Coverage is full when the stored and reported counts match, partial when fewer positions are stored, and unknown when the reported count is unavailable or the counts are inconsistent. The profile uses the report selected by the fund directory, and pages its holdings in the database; assets and counts refer to that same report.

Ask for a month to read an earlier report. Funds report by their own fiscal quarters, so a month without a report is answered with the report dates stored.

A fund that lends its securities reinvests the cash borrowers post, and reports that vehicle as a holding. Such a row is labelled "securities-lending collateral" in its category, and one line under the table states how many there are, their value and their share of net assets. Reports stored before this was read carry no label until the fund's newest report is re-read.

When a listed position states a debt section, the table adds one column with its maturity date, coupon kind and annualized rate in percent as filed, and Y, N or unknown for default, for arrears (interest in arrears, or coupon payments the issuer has legally deferred) and for interest paid in kind. These are the report's statements about that position on the report date. "Unknown" is never "no", and a coupon kind of "None" is not a zero rate. Reports imported before these terms were read say so in a line under the table. When only some of the listed positions were read, the column appears even if none states a debt section, so each row says "no debt section" or "not read". "Terms unavailable" means the report has a debt section with no usable term.

## What you should see

A Markdown table in the assistant's reply for each step. If nothing comes back, the most likely reasons are that the worker hasn't built the directory yet, or the search term is too specific — try a broader term (for example a fund family like "iShares" or "Vanguard") to confirm the directory is populated, then drill in with the profile id it returns.
