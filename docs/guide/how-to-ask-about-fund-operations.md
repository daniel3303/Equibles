# Ask your AI assistant about a fund's operations (SEC Form N-CEN)

Equibles ingests the SEC Form N-CEN annual reports that registered funds file and exposes them through the MCP server, so you can ask your AI assistant who runs and services a mutual fund, ETF, or closed-end fund — its investment advisers, custodians, transfer agents, auditors, and more. This is the operational side of a fund; to ask what a fund *owns* instead, see [ask about funds in the directory](how-to-ask-about-fund-directory.md). To browse the same data on the web portal, see [view a fund's operations](how-to-view-fund-operations.md).

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- Let the worker run after startup so fund N-CEN reports have been imported.

## Ask about a fund's operations

Name a fund by its ticker or use an exact profile id, SEC series id, or verified alias from `SearchFunds`:

- "Who is the custodian and auditor for SPY?"
- "What service providers does VOO use?"
- "Show me the operational filings for the Mexico Fund (MXF)."
- "How has the Mexico Fund's discount to NAV changed from year to year?"

The assistant calls the `GetFundNcenReports` tool with that identifier and returns up to 10 annual reports by default (ask for more or fewer), newest first.

## What you should see

For each N-CEN report, you see the fund's classification (for example N-1A open-end or N-2 closed-end), Investment Company Act file number, reporting period, and first/last-filing flags. The answer separates the newest filing's named service providers from an exact filed-name timeline across the returned reports, so a changed or omitted adviser, custodian, transfer agent, administrator, auditor, or underwriter remains visible.

For a closed-end fund, you can also see fiscal year-end net asset value (NAV) and market price per common share. The premium or discount uses both positive amounts from the same report. For example, a NAV of $10.05 and a market price of $9.59 imply a 4.58% discount. An amendment has its own figures.

An SEC series ID matches only that series. For a ticker, the tool checks that the requested listing represents the fund's common shares. A standalone fund can also be identified by its exact profile ID. “Not stated” means the matched report lacks a usable amount. “Not available” means the quarterly data is missing or the fund or share class could not be matched uniquely. You can still read the registrant's operations and service providers.

If the identifier resolves but the reply has no report, read the coverage note in the answer. N-CEN is filed at registrant level and this dataset currently ingests it through tracked issuer feeds, so a series inside an untracked multi-series trust can resolve while its registrant-level report remains unavailable. Operating companies are outside the N-CEN filing regime. Try a tracked listed fund such as MXF to confirm the data is flowing.
