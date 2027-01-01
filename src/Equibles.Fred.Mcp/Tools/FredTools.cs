using System.ComponentModel;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Mcp.Captures;
using Equibles.Fred.Mcp.Helpers;
using Equibles.Fred.Repositories;
using Equibles.Fred.Repositories.Releases;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Fred.Mcp.Tools;

[McpServerToolType]
public class FredTools
{
    private readonly FredSeriesRepository _seriesRepository;
    private readonly FredObservationRepository _observationRepository;
    private readonly FredReleaseDateRepository _releaseDateRepository;
    private readonly McpToolRunner _runner;

    public FredTools(
        FredSeriesRepository seriesRepository,
        FredObservationRepository observationRepository,
        FredReleaseDateRepository releaseDateRepository,
        ErrorManager errorManager,
        ILogger<FredTools> logger
    )
    {
        _seriesRepository = seriesRepository;
        _observationRepository = observationRepository;
        _releaseDateRepository = releaseDateRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetEconomicIndicator",
        Title = "Economic Indicator History",
        ReadOnly = true
    )]
    [Description(
        "Read a stored economic series by ID or standard name. US examples include FEDFUNDS, DFF (daily effective federal funds rate, EFFR), DFEDTARU and DFEDTARL (FOMC target range), SOFR, IORB, CPIAUCSL, UNRATE, GDP and T10Y2Y. Canada includes BOC-V39079, CORRA and STATCAN-V41690973. ECB series include daily euro reference rates (currency units per euro), policy rates, €STR, euro-area AAA spot rates and monthly national 10-year convergence yields. Peru's BCRP publishes daily gold and silver quotations in US dollars per troy ounce. Use SearchEconomicIndicators to find the stored ID for a yield or other series."
    )]
    public Task<string> GetEconomicIndicator(
        [Description(
            "Stored series ID or name such as FEDFUNDS, BOC-V39079, ECB-EXR.D.PLN.EUR.SP00.A, core CPI, ECB refi rate or €STR"
        )]
            string seriesId,
        [Description("First day, YYYY-MM-DD (default 1 year before the end date)")]
            string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Observations to return (default 100, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 100,
        [Description(
            "level (default): values as published. yoy: adds each observation's change from a year earlier, in percent, or in percentage points for a series already in percent (inflation from CPIAUCSL, say)"
        )]
            string transform = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                var series = await _seriesRepository.GetBySeriesId(seriesId).FirstOrDefaultAsync();

                if (series == null)
                {
                    AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, seriesId);
                    return $"No match for '{seriesId}' in the tracked economic-indicator set. Use SearchEconomicIndicators to list or search that curated set.";
                }

                var view = string.IsNullOrWhiteSpace(transform)
                    ? "level"
                    : transform.Trim().ToLowerInvariant();
                if (view is not ("level" or "yoy"))
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, seriesId);
                    return McpOutput.InvalidArgument("transform", transform, "'level' or 'yoy'");
                }
                var yearOverYear = view == "yoy";
                if (yearOverYear && YearOverYear.AlreadyAChange(series.Units))
                    return $"{series.SeriesId} is already stated as a change ({series.Units}); read its levels, or pick the underlying level series with SearchEconomicIndicators.";

                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var end = today;
                if (!string.IsNullOrWhiteSpace(endDate))
                {
                    if (!McpOutput.TryParseDate(endDate, out var parsedEnd))
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, seriesId);
                        return McpOutput.InvalidArgument("endDate", endDate, "yyyy-MM-dd");
                    }
                    end = DateOnly.FromDateTime(parsedEnd);
                }

                // Default the start RELATIVE to the (possibly historical) end date, so
                // "endDate=2020-12-31" alone means the year up to then — not an empty
                // range against a start defaulted off today.
                var start = end.AddYears(-1);
                if (!string.IsNullOrWhiteSpace(startDate))
                {
                    if (!McpOutput.TryParseDate(startDate, out var parsedStart))
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, seriesId);
                        return McpOutput.InvalidArgument("startDate", startDate, "yyyy-MM-dd");
                    }
                    start = DateOnly.FromDateTime(parsedStart);
                }

                if (start > end)
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, seriesId);
                    return $"startDate ({start:yyyy-MM-dd}) is after endDate ({end:yyyy-MM-dd}). Swap or correct the dates.";
                }

                maxResults = McpLimit.Clamp(maxResults);

                // Stored history can start after FRED's (a series not yet filled back, or one capped
                // by FredScraper:HistoryStart); a range that reaches further back must say it was
                // cut, or a short table reads as the complete answer.
                var earliestStored = await _observationRepository
                    .GetEarliestDate(series)
                    .FirstOrDefaultAsync();
                var coverageNote =
                    earliestStored != default && start < earliestStored
                        ? Environment.NewLine
                            + $"_Stored coverage for {series.SeriesId} begins {earliestStored:yyyy-MM-dd}"
                            + (
                                series.ObservationStart is { } seriesStart
                                && seriesStart < earliestStored
                                    ? $" (the series itself starts {seriesStart:yyyy-MM-dd})"
                                    : ""
                            )
                            + "; the requested range starts earlier and was cut to the stored data._"
                            + Environment.NewLine
                        : "";

                var rangeQuery = _observationRepository.GetBySeries(series, start, end);
                var total = await rangeQuery.CountAsync();
                var observations = await rangeQuery
                    .OrderByDescending(o => o.Date)
                    .Take(maxResults)
                    .ToListAsync();
                if (observations.Count == 0)
                    AnswerOutcome.Mark(AnswerOutcome.NoData, series.SeriesId);

                // The year-earlier bases sit outside the range, so they never count toward it or its cut.
                var inPoints = YearOverYear.InPoints(series.Units);
                var bases = new Dictionary<DateOnly, FredObservation>();
                if (yearOverYear && observations.Count > 0)
                {
                    var from = YearOverYear.EarliestBaseDate(observations.Min(o => o.Date));
                    var to = YearOverYear.LatestBaseDate(observations.Max(o => o.Date));
                    bases = (
                        await _observationRepository
                            .GetBySeries(series, from, to)
                            .Where(o => o.Value != null)
                            .ToListAsync()
                    )
                        .GroupBy(o => o.Date)
                        .ToDictionary(g => g.Key, g => g.First());
                }
                FredObservation BaseOf(FredObservation observation) =>
                    YearOverYear.Base(observation.Date, series.Frequency, bases);
                decimal? ChangeOf(FredObservation observation) =>
                    YearOverYear.Change(observation.Value, BaseOf(observation)?.Value, inPoints);
                var changeUnit = inPoints ? "percentage points" : "percent";

                // Format with InvariantCulture so the MCP markdown does not fork the
                // decimal separator by host locale (e.g. de-DE would render 5,25).
                static string Printed(decimal? value) =>
                    value.HasValue
                        ? McpFormat.Invariant(value.Value, McpFormat.PlainDecimal)
                        : "N/A";
                var table = MarkdownTable.Render(
                    observations.OrderBy(o => o.Date).ToList(),
                    $"No observations found for {series.SeriesId} ({series.Title}) in the specified date range.",
                    $"{series.Title} ({series.SeriesId})",
                    $"Units: {series.Units} | Frequency: {series.Frequency} | Seasonal Adj: {series.SeasonalAdjustment}"
                        + SourceNote(series)
                        + (yearOverYear ? $" | Change from a year earlier, in {changeUnit}" : ""),
                    yearOverYear ? "| Date | Value | Year earlier | Change |" : "| Date | Value |",
                    yearOverYear ? "|------|-------|--------------|--------|" : "|------|-------|",
                    obs =>
                        yearOverYear
                            ? $"| {obs.Date:yyyy-MM-dd} | {Printed(obs.Value)} | {Printed(BaseOf(obs)?.Value)} | {Printed(ChangeOf(obs))} |"
                            : $"| {obs.Date:yyyy-MM-dd} | {Printed(obs.Value)} |"
                );

                var withoutBase = yearOverYear
                    ? observations.Count(o => o.Value.HasValue && BaseOf(o) == null)
                    : 0;
                var baseNote =
                    withoutBase > 0
                        ? $"{withoutBase} of these observations {(withoutBase == 1 ? "has" : "have")} no stored observation a year earlier, so their change reads N/A."
                        : "";
                if (baseNote.Length > 0)
                    table += Environment.NewLine + $"_{baseNote}_" + Environment.NewLine;

                // A series such as potential GDP is published years ahead; nothing can be measured
                // after today, so a row dated later is the publisher's projection.
                var projected = observations.Count(o => o.Date > today);
                var projectionNote =
                    projected > 0
                        ? $"{projected} of these rows are dated after {today:yyyy-MM-dd}: the publisher's projections, not observations."
                        : "";
                if (projectionNote.Length > 0)
                    table += Environment.NewLine + $"_{projectionNote}_" + Environment.NewLine;

                var discontinuedNote = DiscontinuedNote(series);
                if (discontinuedNote.Length > 0)
                    table += Environment.NewLine + $"_{discontinuedNote}_" + Environment.NewLine;

                // The kept rows are the NEWEST maxResults of the range (rendered
                // ascending), so the shared "first N" truncation note would mislabel
                // them — spell the newest-kept semantics out instead. Without a note a
                // long range over a daily series silently loses its start and reads as
                // if the older data does not exist.
                if (observations.Count < total)
                {
                    table +=
                        Environment.NewLine
                        + $"_Showing the newest {observations.Count} of {total} observations in the range - raise maxResults (max {McpLimit.MaxResults}) or narrow the date range for earlier data._"
                        + Environment.NewLine;
                }

                // The card states the same cut and coverage, without the answer's advice on arguments.
                if (observations.Count > 0)
                {
                    var notes = new List<string>();
                    if (observations.Count < total)
                        notes.Add(
                            $"Showing the newest {observations.Count} of {total} observations in the range."
                        );
                    if (coverageNote.Length > 0)
                        notes.Add(coverageNote.Trim().Trim('_'));
                    if (baseNote.Length > 0)
                        notes.Add(baseNote);
                    if (projectionNote.Length > 0)
                        notes.Add(projectionNote);
                    if (discontinuedNote.Length > 0)
                        notes.Add(discontinuedNote);
                    var kept = observations.OrderBy(o => o.Date).ToList();
                    McpResultCapture.Record(
                        new EconomicIndicatorCapture(
                            series,
                            kept,
                            start,
                            end,
                            total,
                            notes,
                            yearOverYear ? kept.Select(ChangeOf).ToList() : null,
                            inPoints
                        )
                    );
                }

                return table + coverageNote;
            },
            "GetEconomicIndicator",
            $"seriesId: {seriesId}, transform: {transform}"
        );
    }

    [McpServerTool(
        Name = "GetLatestEconomicIndicators",
        Title = "Latest Economic Indicators",
        ReadOnly = true
    )]
    [Description(
        "Get the latest and previous observations, their dates and the change for one stored country or area. US is the default. Coverage depends on imports. EZ covers the euro area, while individual countries such as DE have their own yields. Categories include interest rates, inflation, employment, GDP, exchange rates and Commodities (including PE gold and silver). Check the dates for freshness. Discontinued series are omitted."
    )]
    public Task<string> GetLatestEconomicIndicators(
        [Description(
            "InterestRates, YieldSpreads, CorporateBondSpreads, Inflation, Employment, GdpAndOutput, MoneySupply, Sentiment, Housing, ExchangeRates, Market, GovernmentFinance or Commodities. Omit for all"
        )]
            string category = null,
        [Description(
            "One stored country or area code. Examples include US (default), CA, EZ (euro area), DE (Germany) and PE (Peru)."
        )]
            string country = "US"
    )
    {
        return _runner.Execute(
            async () =>
            {
                IQueryable<FredSeries> seriesQuery;
                var countryCode = string.IsNullOrWhiteSpace(country)
                    ? "US"
                    : country.Trim().ToUpperInvariant();
                var countries = await _seriesRepository
                    .GetAll()
                    .Select(s => s.CountryCode)
                    .Distinct()
                    .ToListAsync();
                if (countryCode != "US" && !countries.Contains(countryCode))
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, country);
                    return McpOutput.InvalidArgument(
                        "country",
                        country,
                        string.Join(", ", countries.Order(StringComparer.Ordinal))
                    );
                }

                if (!string.IsNullOrWhiteSpace(category))
                {
                    // Reject anything that does not name a category instead of silently
                    // returning the unfiltered snapshot: a near-miss guess ("Rates",
                    // "GDP") must surface, not read as if the filter applied. The
                    // int guard exists because Enum.TryParse accepts numeric strings
                    // ("5") and would select a category by ordinal.
                    if (
                        int.TryParse(category, out _)
                        || !Enum.TryParse<FredSeriesCategory>(
                            category,
                            true,
                            out var parsedCategory
                        )
                        || !Enum.IsDefined(parsedCategory)
                    )
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, category);
                        return McpOutput.InvalidArgument(
                            "category",
                            category,
                            string.Join(", ", Enum.GetNames<FredSeriesCategory>())
                        );
                    }

                    seriesQuery = _seriesRepository.GetByCategory(parsedCategory);
                }
                else
                {
                    seriesQuery = _seriesRepository.GetAll();
                }

                var inCountry = await seriesQuery
                    .Where(s => s.CountryCode == countryCode)
                    .OrderBy(s => s.Category)
                    .ThenBy(s => s.SeriesId)
                    .ToListAsync();
                // A series its publisher stopped updating would read as a current value.
                var allSeries = inCountry.Where(s => !s.Discontinued).ToList();
                var leftOut = inCountry.Count - allSeries.Count;

                if (allSeries.Count == 0)
                {
                    AnswerOutcome.Mark(
                        AnswerOutcome.NoData,
                        string.IsNullOrWhiteSpace(category) ? countryCode : category
                    );
                    return leftOut > 0
                        ? $"No series in this scope is still updated: {leftOut} series their publisher no longer updates are left out; GetEconomicIndicator reads their history."
                        : "No economic indicator series found in the database.";
                }

                var latestObservations = await _observationRepository
                    .GetLatestPerSeries()
                    .ToDictionaryAsync(o => o.FredSeriesId);

                var previousObservations = await _observationRepository
                    .GetPreviousPerSeries()
                    .ToDictionaryAsync(o => o.FredSeriesId);

                var result = MarkdownTable.Start(
                    countryCode == "US"
                        ? "Latest Economic Indicators:"
                        : $"Latest Economic Indicators ({countryCode}):",
                    "| Series | Title | Latest Date | Value | Previous | Previous Date | Change | Units | Frequency |",
                    "|--------|-------|-------------|-------|----------|---------------|--------|-------|-----------|"
                );

                var currentCategory = (FredSeriesCategory?)null;

                foreach (var series in allSeries)
                {
                    if (currentCategory != series.Category)
                    {
                        currentCategory = series.Category;
                        result.AppendLine($"| **{series.Category}** | | | | | | | | |");
                    }

                    latestObservations.TryGetValue(series.Id, out var latestObs);
                    previousObservations.TryGetValue(series.Id, out var previousObs);

                    var dateStr = McpFormat.OrDash(latestObs?.Date, "yyyy-MM-dd");
                    var valueStr = McpFormat.OrDash(latestObs?.Value, McpFormat.PlainDecimal);
                    var previousStr = McpFormat.OrDash(previousObs?.Value, McpFormat.PlainDecimal);

                    var previousDateStr = McpFormat.OrDash(previousObs?.Date, "yyyy-MM-dd");

                    decimal? change =
                        latestObs?.Value != null && previousObs?.Value != null
                            ? latestObs.Value.Value - previousObs.Value.Value
                            : null;
                    var changeStr = SignedChange(change);

                    result.AppendLine(
                        $"| {series.SeriesId} | {series.Title} | {dateStr} | {valueStr} | {previousStr} | {previousDateStr} | {changeStr} | {series.Units} | {FrequencyName(series.Frequency)} |"
                    );
                }

                if (leftOut > 0)
                    result
                        .AppendLine()
                        .AppendLine(
                            $"_{leftOut} series their publisher no longer updates are left out; GetEconomicIndicator reads their history._"
                        );

                return result.ToString();
            },
            "GetLatestEconomicIndicators",
            $"category: {category}"
        );
    }

    [McpServerTool(
        Name = "SearchEconomicIndicators",
        Title = "Search Economic Indicators",
        ReadOnly = true
    )]
    [Description(
        "Find stored US, Canadian, ECB and other economic series across countries, including BCRP gold and silver. Exact IDs take priority. Standard names include fed funds rate, core CPI, jobless claims, payrolls, yield curve (T10Y2Y), ECB deposit rate and €STR. Search ECB policy rates, euro area AAA spot rates or Germany 10Y yield, then pass a returned ID to GetEconomicIndicator. Bund finds Germany's monthly 10-year convergence yield. Missing named series and unsupported qualifiers give no match. Other searches match all words in the ID, title or category, then any word if necessary. Results show country, seasonal adjustment, latest observation and UTC sync time."
    )]
    public Task<string> SearchEconomicIndicators(
        [Description(
            "Series ID, name, category or keywords. Try ECB key rates, euro area AAA 2Y spot rate, Germany 10Y yield or Commodities. Empty lists all stored series."
        )]
            string query,
        [Description("Series to return (default 20, max 500)")] int maxResults = 20
    )
    {
        return _runner.Execute(
            async () =>
            {
                maxResults = McpLimit.Clamp(maxResults);

                var matches = _seriesRepository.Search(query);
                var total = await matches.CountAsync();
                // Keep US series first when a cross-country search reaches the cap.
                var series = await matches
                    .OrderBy(s => s.CountryCode != "US")
                    .ThenBy(s => s.Category)
                    .ThenBy(s => s.SeriesId)
                    .Take(maxResults)
                    .ToListAsync();

                if (series.Count == 0)
                {
                    AnswerOutcome.Mark(AnswerOutcome.OutsideCoverage, query);
                    if (!string.IsNullOrWhiteSpace(query))
                        AnswerOutcome.MarkQuery(query);
                }

                var title = string.IsNullOrWhiteSpace(query)
                    ? "All tracked economic indicator series:"
                    : $"Economic indicators matching '{query}':";

                var table = MarkdownTable.Render(
                    series,
                    $"No match for '{query}' in the curated set of stored indicators. Try a series ID, a category or an empty query to list available series.",
                    title,
                    // Seasonal adjustment decides whether two series are even comparable. The
                    // ObservationEnd dates the newest data point; LastUpdated is the separate
                    // Equibles import clock. Both REST fields are rendered with distinct labels
                    // so a caller never mistakes ingestion freshness for publication recency.
                    "| Series ID | Title | Category | Frequency | Units | Seasonal Adj | Latest Observation | Last Synced (UTC) | Country |",
                    "|-----------|-------|----------|-----------|-------|--------------|--------------------|-------------------|---------|",
                    s =>
                        $"| {MarkdownTable.EscapeCell(s.SeriesId, "-")} | {MarkdownTable.EscapeCell(s.Title, "-")} | {MarkdownTable.EscapeCell(s.Category.ToString(), "-")} | {MarkdownTable.EscapeCell(s.Frequency, "-")} | {MarkdownTable.EscapeCell(s.Units, "-")} "
                        + $"| {MarkdownTable.EscapeCell(s.SeasonalAdjustment, "-")} "
                        + $"| {(s.ObservationEnd == null ? "-" : McpFormat.Invariant(s.ObservationEnd.Value, "yyyy-MM-dd"))}{(s.Discontinued ? " (no longer updated)" : "")} "
                        + $"| {McpFormat.OrDash(s.LastUpdated?.ToUniversalTime(), "O")} | {MarkdownTable.EscapeCell(s.CountryCode, "-")} |"
                );

                var truncation = McpOutput.TruncationNote(series.Count, total);
                if (truncation.Length > 0)
                {
                    table += Environment.NewLine + truncation + Environment.NewLine;
                }

                return table;
            },
            "SearchEconomicIndicators",
            $"query: {query}"
        );
    }

    [McpServerTool(
        Name = "GetEconomicCalendar",
        Title = "Economic Release Calendar",
        ReadOnly = true
    )]
    [Description(
        "Get the economic release calendar: publication dates of US and Canadian macro releases (next 30 days by default), each with its market, the series it updates, an importance tier (High = CPI, PPI, jobs, GDP, PCE, retail sales, rate decisions; Medium = other scheduled prints; Low = daily levels) and its headline series' actual and previous values with periods. Where available, it also shows forward figures with their kind, measure and publication date. Status: Upcoming, Released, Pending (its print is unavailable) or Past (a later release followed; GetEconomicIndicator reads its history). Actual and previous values include revisions. The FOMC Press Release is dated on the meeting's last day; meetings after the next are tentative. Over maxResults, lower tiers are left out first, and the answer says how many. It names any High or Medium release whose stored dates start or end inside the window."
    )]
    public Task<string> GetEconomicCalendar(
        [Description("First day, YYYY-MM-DD (default today, UTC)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default 30 days after the start)")]
            string endDate = null,
        [Description("Lowest importance to include: low (default), medium or high")]
            string minImportance = null,
        [Description(
            "Release dates to return, in date order (default 100, max 500); over the cap, lower importance is left out first"
        )]
            int maxResults = 100,
        [Description("US or CA; omit for every market")] string country = null,
        [Description(
            "Show forward figures for every series. Also list every series with actual, previous and change at the latest and next dates (default false)"
        )]
            bool allSeries = false
    )
    {
        return _runner.Execute(
            async () =>
            {
                // The int guard exists because Enum.TryParse accepts numeric strings:
                // minImportance="5" would parse to an undefined tier that filters out
                // everything and reads as a factual "no releases" answer.
                var minTier = FredReleaseImportance.Low;
                if (
                    !string.IsNullOrWhiteSpace(minImportance)
                    && (
                        int.TryParse(minImportance, out _)
                        || !Enum.TryParse(minImportance, true, out minTier)
                        || !Enum.IsDefined(minTier)
                    )
                )
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, minImportance);
                    return McpOutput.InvalidArgument(
                        "minImportance",
                        minImportance,
                        "low, medium, high"
                    );
                }

                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var start = today;
                if (!string.IsNullOrWhiteSpace(startDate))
                {
                    if (!McpOutput.TryParseDate(startDate, out var parsedStart))
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, startDate);
                        return McpOutput.InvalidArgument("startDate", startDate, "yyyy-MM-dd");
                    }
                    start = DateOnly.FromDateTime(parsedStart);
                }

                var end = start.AddDays(30);
                if (!string.IsNullOrWhiteSpace(endDate))
                {
                    if (!McpOutput.TryParseDate(endDate, out var parsedEnd))
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, endDate);
                        return McpOutput.InvalidArgument("endDate", endDate, "yyyy-MM-dd");
                    }
                    end = DateOnly.FromDateTime(parsedEnd);
                }

                if (start > end)
                {
                    AnswerOutcome.Mark(
                        AnswerOutcome.InvalidInput,
                        $"{start:yyyy-MM-dd} to {end:yyyy-MM-dd}"
                    );
                    return $"startDate ({start:yyyy-MM-dd}) is after endDate ({end:yyyy-MM-dd}). Swap or correct the dates.";
                }

                maxResults = McpLimit.Clamp(maxResults);

                var scheduled = _releaseDateRepository.GetAll();
                var inRange = _releaseDateRepository
                    .GetInRange(start, end)
                    .Where(d => d.FredRelease.Importance >= minTier);
                if (!string.IsNullOrWhiteSpace(country))
                {
                    // Like minImportance: "Canada" must surface, not read as a factual "no releases".
                    var countryCode = country.Trim().ToUpperInvariant();
                    var countries = await _releaseDateRepository
                        .GetAll()
                        .Select(d => d.FredRelease.CountryCode)
                        .Distinct()
                        .ToListAsync();
                    if (countryCode != "US" && !countries.Contains(countryCode))
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, country);
                        return McpOutput.InvalidArgument(
                            "country",
                            country,
                            string.Join(", ", countries.Order(StringComparer.Ordinal))
                        );
                    }
                    inRange = inRange.Where(d => d.FredRelease.CountryCode == countryCode);
                    scheduled = scheduled.Where(d => d.FredRelease.CountryCode == countryCode);
                }

                var total = await inRange.CountAsync();

                // Daily Low rows (rates, market levels) outnumber the scheduled prints many
                // times over, so a chronological cut would fill the cap with them and drop CPI,
                // jobs and GDP. A window over the cap leaves the lower tiers out first.
                // A tier is dropped only while a higher one still has rows; a window holding
                // nothing above it is cut chronologically instead.
                var shownTier = minTier;
                var matching = total;
                while (matching > maxResults && shownTier < FredReleaseImportance.High)
                {
                    var tier = shownTier + 1;
                    var above = await inRange.CountAsync(d => d.FredRelease.Importance >= tier);
                    if (above == 0)
                        break;
                    shownTier = tier;
                    matching = above;
                }
                var leftOut = total - matching;
                if (leftOut > 0)
                {
                    var tier = shownTier;
                    inRange = inRange.Where(d => d.FredRelease.Importance >= tier);
                    total = matching;
                }

                var entries = await inRange
                    .OrderBy(d => d.Date)
                    .ThenByDescending(d => d.FredRelease.Importance)
                    .ThenBy(d => d.FredRelease.Name)
                    .Take(maxResults)
                    .Select(d => new
                    {
                        d.FredReleaseId,
                        d.Date,
                        d.FredRelease.CountryCode,
                        ReleaseName = d.FredRelease.Name,
                        d.ReferencePeriod,
                        d.FredRelease.Importance,
                        Series = d
                            .FredRelease.Series.OrderBy(s => s.SeriesId)
                            .Select(s => s.SeriesId)
                            .ToList(),
                    })
                    .ToListAsync();

                var values = await ReleaseValuesLoader.Load(
                    _seriesRepository,
                    _observationRepository,
                    _releaseDateRepository,
                    entries.Select(e => (e.FredReleaseId, e.Date))
                );

                // Per release: one that is scheduled a year ahead would otherwise hide that
                // another of its market, such as CPI, has no date stored for the window's end, and one
                // stored years back would hide that another's history begins inside or after the window.
                var notedTier =
                    minTier > FredReleaseImportance.Medium ? minTier : FredReleaseImportance.Medium;
                var partlyStored = await scheduled
                    .Where(d => d.FredRelease.Importance >= notedTier)
                    .GroupBy(d => new
                    {
                        d.FredReleaseId,
                        d.FredRelease.CountryCode,
                        d.FredRelease.Name,
                    })
                    .Select(g => new
                    {
                        g.Key.CountryCode,
                        g.Key.Name,
                        FirstDate = g.Min(d => d.Date),
                        LastDate = g.Max(d => d.Date),
                    })
                    .Where(schedule => schedule.FirstDate > start || schedule.LastDate < end)
                    .ToListAsync();
                var started = partlyStored.Where(s => s.FirstDate > start).ToList();
                var ended = partlyStored.Where(s => s.LastDate < end).ToList();
                var historyNote =
                    started.Count == 0
                        ? ""
                        : "Stored history begins: "
                            + string.Join(
                                "; ",
                                started
                                    .OrderBy(s => s.CountryCode, StringComparer.Ordinal)
                                    .ThenByDescending(s => s.FirstDate)
                                    .ThenBy(s => s.Name, StringComparer.Ordinal)
                                    .Select(s =>
                                        $"{s.CountryCode} {s.Name} {s.FirstDate:yyyy-MM-dd}"
                                    )
                            )
                            + ". Earlier dates of these releases are not stored, so a missing one does not mean nothing was released.";
                var horizonNote =
                    ended.Count == 0
                        ? ""
                        : "Stored schedule runs to: "
                            + string.Join(
                                "; ",
                                ended
                                    .OrderBy(s => s.CountryCode, StringComparer.Ordinal)
                                    .ThenBy(s => s.LastDate)
                                    .ThenBy(s => s.Name, StringComparer.Ordinal)
                                    .Select(s =>
                                        $"{s.CountryCode} {s.Name} {s.LastDate:yyyy-MM-dd}"
                                    )
                            )
                            + ". Later dates of these releases are not stored, so a missing one does not mean nothing is due.";

                var outsideStored = historyNote.Length > 0 || horizonNote.Length > 0;
                if (entries.Count == 0)
                {
                    var subject = string.IsNullOrWhiteSpace(country) ? "calendar" : country;
                    if (outsideStored)
                        AnswerOutcome.Mark(AnswerOutcome.OutsideCoverage, subject);
                    // A weekend or holiday gap is normally empty; a full week is not.
                    else if (end.DayNumber - start.DayNumber >= 6)
                        AnswerOutcome.Mark(AnswerOutcome.NoData, subject);
                }

                // A truncated calendar must not present the requested range as fully
                // covered — otherwise the tail of the window silently reads as
                // "nothing scheduled". Name the last date actually shown in the header
                // and add the standard footer.
                var truncated = entries.Count < total;
                var title = truncated
                    ? $"Economic release calendar ({start:yyyy-MM-dd} to {end:yyyy-MM-dd} requested; truncated at {entries.Count} rows, shown only through {entries[^1].Date:yyyy-MM-dd}):"
                    : $"Economic release calendar ({start:yyyy-MM-dd} to {end:yyyy-MM-dd}):";

                var table = MarkdownTable.Render(
                    entries,
                    outsideStored
                        ? $"No economic releases are stored between {start:yyyy-MM-dd} and {end:yyyy-MM-dd}."
                        : $"No economic releases between {start:yyyy-MM-dd} and {end:yyyy-MM-dd}.",
                    title,
                    "| Date | Market | Release | Period | Importance | Series Updated | Status | Headline | Actual | Previous | Forward figures |",
                    "|------|--------|---------|--------|------------|----------------|--------|----------|--------|----------|-----------------|",
                    e =>
                    {
                        var row = values[(e.FredReleaseId, e.Date)];
                        var headline = row.Headline;
                        var headlineId = headline?.SeriesId ?? ReleaseHeadlineSeries.Of(e.Series);
                        var figures = row.ForwardFigures.Where(f =>
                            allSeries || f.SeriesId == headlineId
                        );
                        return $"| {e.Date:yyyy-MM-dd} | {e.CountryCode} | {e.ReleaseName} | {e.ReferencePeriod} | {e.Importance} | {string.Join(", ", e.Series)} "
                            + $"| {row.Status} | {SeriesWithUnits(headline)} "
                            + $"| {ValueWithPeriod(headline?.Actual, headline?.ActualDate)} | {ValueWithPeriod(headline?.Previous, headline?.PreviousDate)} "
                            + $"| {MarkdownTable.EscapeCell(string.Join("; ", figures.Select(f => FormatForwardFigure(f, allSeries))), "-")} |";
                    }
                );

                if (allSeries)
                {
                    // Every upcoming date of a release states the same values, so only its next one is listed: a
                    // daily release would otherwise repeat all its series for each day.
                    var readings = entries
                        .Select(e =>
                            (
                                e.FredReleaseId,
                                e.Date,
                                e.ReleaseName,
                                Row: values[(e.FredReleaseId, e.Date)]
                            )
                        )
                        .Where(e => e.Row.Readings.Count > 0)
                        .DistinctBy(e =>
                            (e.FredReleaseId, e.Row.Status == ReleaseValueStatus.Upcoming)
                        )
                        .SelectMany(e =>
                            e.Row.Readings.Select(reading =>
                                (e.Date, e.ReleaseName, Reading: reading)
                            )
                        )
                        .ToList();
                    table +=
                        Environment.NewLine
                        + MarkdownTable.Render(
                            readings,
                            "No release in this window is upcoming or the latest of its kind, so no series values are listed.",
                            "Values of every series:",
                            "| Date | Release | Series | Title | Actual | Previous | Change | Units |",
                            "|------|---------|--------|-------|--------|----------|--------|-------|",
                            r =>
                                $"| {r.Date:yyyy-MM-dd} | {r.ReleaseName} | {r.Reading.SeriesId} | {MarkdownTable.EscapeCell(r.Reading.Title, "-")} "
                                + $"| {ValueWithPeriod(r.Reading.Actual, r.Reading.ActualDate)} | {ValueWithPeriod(r.Reading.Previous, r.Reading.PreviousDate)} "
                                + $"| {SignedChange(r.Reading.Change)} | {MarkdownTable.EscapeCell(r.Reading.Units, "-")} |"
                        );
                }

                if (truncated)
                {
                    table +=
                        Environment.NewLine
                        + McpOutput.TruncationNote(entries.Count, total)
                        + Environment.NewLine;
                }
                if (leftOut > 0)
                {
                    table +=
                        Environment.NewLine
                        + $"{leftOut} release date(s) below {shownTier} importance are left out to fit maxResults ({maxResults}). Narrow the date range or raise maxResults (max 500) to see them."
                        + Environment.NewLine;
                }

                if (historyNote.Length > 0)
                    table += Environment.NewLine + historyNote + Environment.NewLine;
                if (horizonNote.Length > 0)
                    table += Environment.NewLine + horizonNote + Environment.NewLine;

                return table;
            },
            "GetEconomicCalendar",
            $"startDate: {startDate}, endDate: {endDate}, minImportance: {minImportance}, country: {country}, allSeries: {allSeries}"
        );
    }

    private static string FormatForwardFigure(ReleaseForwardFigure figure, bool allSeries)
    {
        var series = allSeries ? $"{figure.SeriesId} " : "";
        var stage = figure.ReleaseStage == null ? "" : $" · {figure.ReleaseStage}";
        var difference = figure.MatchesSeriesMeasureAndUnits
            ? ""
            : "; different measure or units from the series";
        return $"{series}{figure.Kind.NameForHumans()}{stage} {McpFormat.Invariant(figure.Value, McpFormat.PlainDecimal)}"
            + $" {figure.Units} ({figure.Measure.NameForHumans()}{difference}, published {McpFormat.Invariant(figure.PublishedOn, "yyyy-MM-dd")})";
    }

    private static string SeriesWithUnits(ReleaseReading reading) =>
        reading == null ? "-"
        : string.IsNullOrWhiteSpace(reading.Units) ? reading.SeriesId
        : $"{reading.SeriesId} ({MarkdownTable.EscapeCell(reading.Units, "-")})";

    // The period beside each value, so a print is never read as another month's.
    private static string ValueWithPeriod(decimal? value, DateOnly? period) =>
        value == null
            ? "-"
            : $"{McpFormat.Invariant(value.Value, McpFormat.PlainDecimal)} ({period:yyyy-MM-dd})";

    private static string SignedChange(decimal? change) =>
        change > 0
            ? "+" + McpFormat.Invariant(change.Value, McpFormat.PlainDecimal)
            : McpFormat.OrDash(change, McpFormat.PlainDecimal);

    // Previous and Change span one observation, so the row states how far apart observations are:
    // a daily rate and a quarterly output figure otherwise read as the same kind of move.
    public static string FrequencyName(string code) =>
        code?.Trim().ToUpperInvariant() switch
        {
            "D" => "Daily",
            "W" => "Weekly",
            "BW" => "Biweekly",
            "M" => "Monthly",
            "Q" => "Quarterly",
            "SA" => "Semiannual",
            "A" => "Annual",
            null or "" => "—",
            _ => code.Trim(),
        };

    // A series from another country or publisher says so beside its units; a US FRED series reads as before.
    private static string SourceNote(FredSeries series) =>
        series.CountryCode == "US" && series.Source == IndicatorSource.Fred
            ? ""
            : $" | Country: {series.CountryCode} | Source: {SourceName(series.Source)}";

    public static string SourceName(IndicatorSource source) => source.NameForHumans();

    // A rate the publisher stopped setting still reads its history, but never as a current value.
    private static string DiscontinuedNote(FredSeries series) =>
        series.Discontinued
            ? $"{SourceName(series.Source)} no longer updates {series.SeriesId}"
                + (
                    series.ObservationEnd is { } end
                        ? $"; its last observation is {McpFormat.Invariant(end, "yyyy-MM-dd")}."
                        : "."
                )
            : "";
}
