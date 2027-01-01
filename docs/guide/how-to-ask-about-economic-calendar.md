# Ask your AI assistant about the economic release calendar

Equibles tracks when US and Canadian macro data is published — CPI, the Employment Situation, GDP, the rate decisions of the Federal Reserve and the Bank of Canada, and the other indicators it follows — and exposes that calendar through the MCP server, so you can ask your AI assistant what's coming up and what already printed. This calendar is available to AI assistants only; the web portal's Economy page shows each series' history, not the schedule.

## Before you start

- Connect an AI assistant to the MCP server first — see [Connect an AI assistant](tutorial-connect-ai-assistant.md).
- The US calendar combines FRED's release calendar with the schedules the agencies publish themselves (the Bureau of Economic Analysis, the Census Bureau, the Federal Reserve Board, the Federal Open Market Committee and the budget office's yearly schedule). The FRED worker reads them all, so you need a FRED API key set and the worker run at least once; the Canadian calendar needs no key — see [Add a FRED API key](how-to-set-up-fred-api-key.md).

## Ask what's on the calendar

Ask about a time window, or about a specific release:

- "What economic data is being released this week?"
- "When is the next CPI report?"
- "Show me the macro release calendar for the next 30 days."
- "When does the Fed decide on rates next year?"

The assistant calls the `GetEconomicCalendar` tool and replies with one row per release date, in chronological order. Each row shows the date, the release name (for example, "Employment Situation"), the series that release updates, a status and the actual and previous values of its headline series.

If you don't give dates, the assistant defaults to the next 30 days. Mention a range ("between 2026-01-01 and 2026-03-31") to widen or shift the window — the calendar covers both upcoming scheduled dates and recent past ones. If the window starts before the first stored date of a High or Medium importance release, or goes past its last one, the answer names that release and the date.

The Federal Reserve's rate decisions appear as "FOMC Press Release" on the last day of each scheduled meeting. The Federal Reserve confirms each meeting only at the one before it, so the later ones are tentative. Meetings it schedules for something else, such as its strategy review, are left out.

## Read the numbers

Each row states a status and what is known about the release's headline series, such as the all-items index for the Consumer Price Index:

- **Upcoming**: the date is ahead. The previous value is the newest one stored.
- **Released**: the release's most recent date, and a value has arrived since. The row shows the actual value and the one before it, each with its period.
- **Pending**: the release's most recent date, but no stored value is known to be the one it published: it is not in yet, or the release only revised the period already shown.
- **Past**: a later release of the same kind has followed. The row can still show forward figures recorded before its release date.

Values are the latest ones stored, revisions included, not the figure first printed. A rate decision reads as pending until the day after it, when the new rate takes effect. A newly tracked series shows its previous value on upcoming rows at once, and an actual one from its next release, or at once where the schedule states the period each release covers. A release that updates no tracked series shows its status without values.

The **Forward figures** column shows figures that were on record before the announcement date, where available. Each shows its kind, measure, units and publication date. For example, a month-over-month nowcast for an index series appears as a percentage and is marked as a different measure.

Ask for every series of a release ("show all the series in this week's jobs report") and the assistant lists their forward figures and the available actual, previous and change values. For the history of a series, ask for the data itself ("show me CPI over the last two years"), or open it on the web portal's Economy page (see [Browse economic indicators](how-to-browse-economic-data.md)).

## What you should see

A Markdown table in the assistant's reply, one row per release date. If it comes back empty, either the window has no scheduled releases or the FRED scraper hasn't imported release dates yet — confirm your FRED API key is set and give the worker time to finish its first sync.
