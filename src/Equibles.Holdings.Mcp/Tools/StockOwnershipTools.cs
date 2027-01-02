using System.ComponentModel;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Contracts;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Contracts;
using Equibles.Holdings.Mcp.Helpers;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Holdings.Mcp.Tools;

/// <summary>
/// The unified holder list (every SEC disclosure of a stake in one table), the ownership summary
/// built from it, and the per-stock Schedule 13D and 13G record.
/// </summary>
[McpServerToolType]
public class StockOwnershipTools
{
    // Nested rows shown under each default-view holder; view=all lists every one.
    private const int ChildrenShown = 5;

    private const int DefaultMaxResults = 25;

    private static readonly string[] Views = ["default", "all", "ultimate"];
    private static readonly string[] SummaryViews = ["default", "ultimate"];

    private const string HolderTypesParameter =
        "Holder types to keep, as an array: adv, era, ia, bank, ins, bd, fund, plan, nonus, hc, unk (also insiders and holders without a deciding record), e.g. [\"bank\"]. Types come from regulatory records, never names. Omit for all";

    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockOwnershipReader _ownershipReader;
    private readonly StockBeneficialOwnershipReader _beneficialOwnershipReader;
    private readonly IInstitutionLinkBuilder _institutionLinkBuilder;
    private readonly IDisplayNameSource _displayNameSource;
    private readonly McpToolRunner _runner;

    // Optional: a host that resolves a retired US ticker answers it after this tool's own miss, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // Optional: a deployment holding major-holding notifications outside the US reads a MIC:TICKER listing through it.
    private readonly IListingMajorHoldingSource _listingSource;

    public StockOwnershipTools(
        EquityIssuerRepository commonStockRepository,
        StockOwnershipReader ownershipReader,
        StockBeneficialOwnershipReader beneficialOwnershipReader,
        ErrorManager errorManager,
        ILogger<StockOwnershipTools> logger,
        IInstitutionLinkBuilder institutionLinkBuilder = null,
        IListingMajorHoldingSource listingSource = null,
        IRetiredTickerSource retiredTickers = null,
        IDisplayNameSource displayNameSource = null
    )
    {
        _retiredTickers = retiredTickers;
        _listingSource = listingSource;
        _commonStockRepository = commonStockRepository;
        _ownershipReader = ownershipReader;
        _beneficialOwnershipReader = beneficialOwnershipReader;
        _institutionLinkBuilder = institutionLinkBuilder;
        _displayNameSource = displayNameSource;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetAllHolders", Title = "All Holders of a Stock", ReadOnly = true)]
    [Description(
        "Get every disclosed holder of a stock or ETF listing in one table: 13F institutions, Schedule 13D and 13G filers, insiders (Forms 3, 4, 5) and registered funds (N-PORT). By default one row per holder from its freshest filing, with its other filings and the 13D/G, insider and fund disclosures its 13F report contains nested under it, matched by CIK and SEC reporting links, never by name. Shares are on today's split basis, change is against the same holder's previous filing in the same source, and % Out is of shares outstanding. Funds are never summed: their shares sit inside their advisers' 13F reports. view=ultimate shows the link that put each member under its parent. For the totals use GetOwnershipSummary."
    )]
    public Task<string> GetAllHolders(
        [Description("Stock or ETF ticker (NVDA, VOO), or a US listing's ID")] string ticker,
        [Description(
            "all (default), 13f, 13dg (13D and 13G), 13d, 13g, insider, fund or nonus (non-US disclosures, where covered). A single source lists its rows flat, stale ones flagged"
        )]
            string source = "all",
        [Description(
            "default (one row per holder, others nested), all (every row flat, stale included) or ultimate (summed holders grouped by ultimate parent, members listed beneath)"
        )]
            string view = "default",
        [Description(HolderTypesParameter)] string[] holderTypes = null,
        [Description(
            "Holders to return, or parents for view=ultimate (default 25; clamped to 1-500)"
        )]
            int maxResults = DefaultMaxResults,
        [Description("Rows to skip, for paging")] int offset = 0
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetAllHolders",
            $"ticker: {ticker}, source: {source}, view: {view}, holderTypes: {string.Join(",", holderTypes ?? [])}, maxResults: {maxResults}, offset: {offset}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            var sourceToken = StockHolderSourceFilter.Normalize(source);
            if (sourceToken == null)
                return McpOutput.InvalidArgument(
                    "source",
                    source,
                    string.Join(", ", StockHolderSourceFilter.Tokens)
                );
            source = sourceToken;
            view = (view ?? "default").Trim().ToLowerInvariant();
            if (!Views.Contains(view))
                return McpOutput.InvalidArgument("view", view, string.Join(", ", Views));
            var (typeFilter, typeError) = HolderBucketTokens.ParseEntityTypes(holderTypes);
            if (typeError != null)
                return typeError;
            if (view == "ultimate" && (source != "all" || typeFilter != null))
                return "view=ultimate groups every summed holder, so it takes no source or holderTypes filter.";

            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            if (await SharedTickerMiss(ticker, "holder list") is { } shared)
                return shared;
            maxResults = McpLimit.Clamp(maxResults);
            offset = McpLimit.ClampOffset(offset);
            var cachedEnough =
                view == "default"
                && source == "all"
                && typeFilter == null
                && offset + maxResults <= StockOwnershipReader.CachedDefaultRows;
            var read = await _ownershipReader.Read(stock, readTicker, complete: !cachedEnough);
            if (
                read.Summary.Institutional.Holders == 0
                && read.DefaultRowCount == 0
                && read.Rows.Count == 0
            )
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, read.ListedTicker);
                return $"No holder disclosures (13F, 13D, 13G, Forms 3 to 5 or N-PORT) found for {ListingLabel(stock, read.ListedTicker)}.";
            }

            return view == "ultimate"
                    ? await RenderUltimate(read, stock, maxResults, offset)
                : view == "default" && source == "all"
                    ? await RenderDefault(
                        read,
                        stock,
                        typeFilter,
                        maxResults,
                        offset
                    )
                : await RenderFlat(
                    read,
                    stock,
                    source,
                    typeFilter,
                    maxResults,
                    offset
                );
        }
    }

    [McpServerTool(
        Name = "GetOwnershipSummary",
        Title = "Stock Ownership Summary",
        ReadOnly = true
    )]
    [Description(
        "Get who owns a stock, as shares and % of shares outstanding: 13F institutions, insiders (Forms 3, 4, 5, single-class issuers only), 13D/13G blocks no 13F report already holds, and the remaining float, flagged rather than clipped when negative. Registered funds are shown but never summed: their shares sit inside their advisers' 13F reports. Each holder counts once: insiders who file 13Fs, holders a 13F filer reports, and 13D or 13G filers and persons tied to a 13F filer are left out of the other lines, by CIK and SEC reporting links, never by name. A foreign private issuer's count is in ordinary shares, a different unit, so it gets no % or remainder. Also splits the 13F shares by holder type, style and location."
    )]
    public Task<string> GetOwnershipSummary(
        [Description("Stock or ETF ticker (NVDA, VOO), or a US listing's ID")] string ticker,
        [Description("default, or ultimate to add the largest ultimate parents")]
            string view = "default"
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetOwnershipSummary",
            $"ticker: {ticker}, view: {view}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            view = (view ?? "default").Trim().ToLowerInvariant();
            if (!SummaryViews.Contains(view))
                return McpOutput.InvalidArgument("view", view, string.Join(", ", SummaryViews));
            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            if (await SharedTickerMiss(ticker, "ownership summary") is { } shared)
                return shared;
            var read = await _ownershipReader.Read(stock, readTicker, complete: view == "ultimate");
            var label = ListingLabel(stock, read.ListedTicker);
            if (read.Summary.Institutional.Holders == 0 && read.DefaultRowCount == 0)
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, read.ListedTicker);
                return $"No holder disclosures (13F, 13D, 13G, Forms 3 to 5 or N-PORT) found for {label}.";
            }
            var topGroups = view == "ultimate" ? read.UltimateGroups.Take(15).ToList() : null;
            var (heading, names) = await ResolveNames(
                stock,
                read.ListedTicker,
                topGroups?.Select(NameRequest) ?? []
            );
            return RenderSummary(read, heading, topGroups, names, _institutionLinkBuilder);
        }
    }

    [McpServerTool(
        Name = "GetBeneficialOwnership",
        Title = "Stock 13D and 13G Filers",
        ReadOnly = true
    )]
    [Description(
        "Get the large holders of a stock or ETF listing, largest block first. A US ticker reads Schedule 13D and 13G: each filer's latest 13D or 13G, its event date, the block's shares (on today's split basis) and percent of class, the change since its previous one, and every reporting person with their own amount, percent and sole or shared voting and dispositive power. Reporting persons on one filing each claim the same block, so never add them together. MIC:TICKER outside the US reads the major-holding notifications covered for that listing (who crossed a threshold of the voting rights or capital, when, and the resulting holding), each regime in its own section, newest first, never added together or merged with 13D or 13G data, and says so where none is."
    )]
    public Task<string> GetBeneficialOwnership(
        [Description(
            "Stock or ETF ticker (NVDA, BRK-B), MIC:TICKER for a non-US listing (XLON:BARC), or a US listing's ID"
        )]
            string ticker,
        [Description(
            "Filers or notifications to return (default 20; clamped to 1-500; a non-US listing may be held to fewer, and the answer says so)"
        )]
            int maxResults = 20,
        [Description("Filers or notifications to skip, for paging")] int offset = 0
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetBeneficialOwnership",
            $"ticker: {ticker}, maxResults: {maxResults}, offset: {offset}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            maxResults = McpLimit.Clamp(maxResults);
            offset = McpLimit.ClampOffset(offset);
            // Schedules 13D and 13G are US filings: MIC:TICKER, or a provider suffix after a plain US miss, reads the
            // notifications the host covers for that listing.
            if (ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
            {
                var (issuer, venue, venueError) = await _commonStockRepository.ResolveListing(
                    ticker
                );
                return venue == null
                    ? McpToolExecutor.MarkTickerResolutionError(ticker, venueError)
                    : await ReadListing(issuer, venue, maxResults, offset);
            }
            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            // After a plain US miss the retired US ticker is tried before a provider suffix, as prices are.
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Refusal != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, retired.Refusal);
                if (retired?.Stock != null)
                    (stock, readTicker, stockError) = (retired.Stock, retired.ReadTicker, null);
            }
            if (stockError != null)
            {
                var suffixed = await _commonStockRepository.ResolveSuffixAfterUsMiss(
                    ticker,
                    stockError
                );
                return suffixed.Venue == null
                    ? McpToolExecutor.MarkTickerResolutionError(ticker, stockError)
                    : await ReadListing(suffixed.Stock, suffixed.Venue, maxResults, offset);
            }
            var listedTicker =
                SecondaryTickerPolicy.ResolveListedTicker(stock, readTicker)
                ?? UsEquityDirectory.MainLine(stock).Ticker;
            var label = ListingLabel(stock, listedTicker);
            var blocks = await _beneficialOwnershipReader.Read(
                stock,
                readTicker,
                line: await _retiredTickers.LineOf(_commonStockRepository, ticker)
            );
            if (blocks.Count == 0)
            {
                var none = $"No Schedule 13D or 13G filings found for {label}.";
                if (_listingSource == null)
                    return none;
                // A company listed outside the US too may have its large holders notify only regulators there: point to
                // those listings, from the listing registry.
                var elsewhere = await _listingSource.ListingsElsewhere(stock);
                return string.IsNullOrWhiteSpace(elsewhere) ? none : $"{none} {elsewhere}";
            }
            var page = blocks.Skip(offset).Take(maxResults).ToList();
            if (page.Count == 0)
                return McpOutput.PagedTruncationNote(0, blocks.Count, offset);
            return RenderBeneficialOwnership(
                label,
                blocks.Count,
                page,
                offset,
                _institutionLinkBuilder
            );
        }
    }

    private async Task<string> SharedTickerMiss(string ticker, string what) =>
        SharedListingTicker.Miss(
            await _retiredTickers.LineOf(_commonStockRepository, ticker),
            what
        );

    // A listing outside the US reaches the host's source with the clamped arguments; without one, only US listings are
    // covered, which is said plainly rather than answered with an empty list that would read as no large holders.
    private async Task<string> ReadListing(
        EquityIssuer issuer,
        EquityListing listing,
        int maxResults,
        int offset
    )
    {
        var symbol = EquityListingSymbol.Display(listing);
        if (_listingSource == null)
            return $"Schedules 13D and 13G cover US listings, and this server holds no major-holding notifications for listings outside the US, so nothing here says who the large holders of {symbol} are.";
        return await _listingSource.Read(
            new ListingMajorHoldingQuery(issuer, listing, symbol, maxResults, offset)
        );
    }

    private async Task<string> RenderDefault(
        StockOwnershipRead read,
        EquityIssuer stock,
        IReadOnlySet<HolderEntityType> typeFilter,
        int maxResults,
        int offset
    )
    {
        IReadOnlyList<StockHolderRow> tops = read.DefaultRows;
        var total = read.DefaultRowCount;
        if (typeFilter != null)
        {
            tops = tops.Where(row =>
                    typeFilter.Contains(row.EntityType ?? HolderEntityType.Unknown)
                )
                .ToList();
            total = tops.Count;
        }
        var page = tops.Skip(offset).Take(maxResults).ToList();
        if (page.Count == 0)
            return offset > 0
                ? McpOutput.PagedTruncationNote(0, total, offset)
                : $"No holders of {ListingLabel(stock, read.ListedTicker)} with holder type {HolderBucketTokens.Describe(typeFilter)}.";

        var (label, names) = await ResolveNames(
            stock,
            read.ListedTicker,
            page.SelectMany(top => top.Children.Take(ChildrenShown).Prepend(top)).Select(NameRequest)
        );
        var withPage = page.Any(top =>
            !string.IsNullOrEmpty(RowPage(top, _institutionLinkBuilder))
            || top.Children.Take(ChildrenShown)
                .Any(child => !string.IsNullOrEmpty(RowPage(child, _institutionLinkBuilder)))
        );
        var result = Start(
            read,
            label,
            $"{McpFormat.WholeNumber(total)} holders in the default view",
            withPage
        );
        var hidden = 0;
        for (var index = 0; index < page.Count; index++)
        {
            var top = page[index];
            var rank = McpFormat.Invariant(offset + index + 1, "0");
            result.AppendLine(Row(rank, top, nested: false, withPage, _institutionLinkBuilder, names));
            var shown = top.Children.Take(ChildrenShown).ToList();
            for (var child = 0; child < shown.Count; child++)
                result.AppendLine(
                    Row(
                        $"{rank}.{child + 1}",
                        shown[child],
                        nested: true,
                        withPage,
                        _institutionLinkBuilder,
                        names
                    )
                );
            hidden += Math.Max(0, top.ChildCount - shown.Count);
        }
        result.AppendLine();
        if (hidden > 0)
            result.AppendLine(
                $"_{McpFormat.WholeNumber(hidden)} more nested rows are not shown; view=all or a source filter lists every row._"
            );
        AppendRowNotes(result, read);
        result.Append(McpOutput.PagedTruncationNote(page.Count, total, offset));
        return result.ToString().TrimEnd();
    }

    private async Task<string> RenderFlat(
        StockOwnershipRead read,
        EquityIssuer stock,
        string source,
        IReadOnlySet<HolderEntityType> typeFilter,
        int maxResults,
        int offset
    )
    {
        var rows = read
            .Rows.Where(row => StockHolderSourceFilter.Matches(row.Source, source))
            .Where(row =>
                typeFilter == null
                || typeFilter.Contains(row.EntityType ?? HolderEntityType.Unknown)
            )
            .ToList();
        var page = rows.Skip(offset).Take(maxResults).ToList();
        if (page.Count == 0)
            return offset > 0
                ? McpOutput.PagedTruncationNote(0, rows.Count, offset)
                : $"No {StockHolderSourceFilter.Label(source)} rows for {ListingLabel(stock, read.ListedTicker)}.";

        var (label, names) = await ResolveNames(stock, read.ListedTicker, page.Select(NameRequest));
        var withPage = page.Any(row => !string.IsNullOrEmpty(RowPage(row, _institutionLinkBuilder)));
        var result = Start(
            read,
            label,
            $"{McpFormat.WholeNumber(rows.Count)} {StockHolderSourceFilter.Label(source)} rows, stale ones included",
            withPage
        );
        for (var index = 0; index < page.Count; index++)
            result.AppendLine(
                Row(
                    McpFormat.Invariant(offset + index + 1, "0"),
                    page[index],
                    nested: false,
                    withPage,
                    _institutionLinkBuilder,
                    names
                )
            );
        result.AppendLine();
        AppendRowNotes(result, read);
        result.Append(McpOutput.PagedTruncationNote(page.Count, rows.Count, offset));
        return result.ToString().TrimEnd();
    }

    private async Task<string> RenderUltimate(
        StockOwnershipRead read,
        EquityIssuer stock,
        int maxResults,
        int offset
    )
    {
        var groups = read.UltimateGroups;
        var page = groups.Skip(offset).Take(maxResults).ToList();
        if (page.Count == 0)
            return offset > 0
                ? McpOutput.PagedTruncationNote(0, groups.Count, offset)
                : $"No summed holders of {ListingLabel(stock, read.ListedTicker)}.";
        var (label, names) = await ResolveNames(
            stock,
            read.ListedTicker,
            page.SelectMany(group => ShownMembers(group).Select(NameRequest).Prepend(NameRequest(group)))
        );
        var withPage = page.Any(group =>
            !string.IsNullOrEmpty(GroupPage(group, _institutionLinkBuilder))
            || ShownMembers(group)
                .Any(member => !string.IsNullOrEmpty(RowPage(member, _institutionLinkBuilder)))
        );
        var result = MarkdownTable.Start(
            $"## Holders of {label} by ultimate parent",
            Subtitle(read, $"{McpFormat.WholeNumber(groups.Count)} ultimate parents"),
            "| # | Ultimate parent or member | CIK | Source | Shares | % Out | 13F shares | Holders | Linked by |"
                + (withPage ? " Page |" : ""),
            "|---|---------------------------|-----|--------|--------|-------|------------|---------|-----------|"
                + (withPage ? "------|" : "")
        );
        var hidden = 0;
        for (var index = 0; index < page.Count; index++)
        {
            var group = page[index];
            var rank = McpFormat.Invariant(offset + index + 1, "0");
            result.AppendLine(
                $"| {rank} | {MarkdownTable.EscapeCell(names.Name(NameRequest(group)) ?? group.Name, "—")} | {group.UltimateCik ?? "—"} | — | "
                    + $"{McpFormat.WholeNumber(group.Shares)} | {Percent(group.PercentOutstanding)} | "
                    + $"{McpFormat.WholeNumber(group.Form13FShares)} | {McpFormat.WholeNumber(group.Members.Count)} | — |"
                    + (
                        withPage
                            ? $" {MarkdownTable.EscapeCell(GroupPage(group, _institutionLinkBuilder), "—")} |"
                            : ""
                    )
            );
            // A parent holding alone through its own filing has nothing to list beneath it.
            if (group.Members is [var only] && only.Cik == group.UltimateCik)
                continue;
            var shown = ShownMembers(group).ToList();
            for (var member = 0; member < shown.Count; member++)
            {
                var row = shown[member];
                result.AppendLine(
                    $"| {rank}.{member + 1} | ↳ {MarkdownTable.EscapeCell(names.Name(NameRequest(row)) ?? row.Name, "—")} | {row.Cik ?? "—"} | {SourceText(row.Source)} | "
                        + $"{McpFormat.WholeNumber(row.Shares)} | {Percent(row.PercentOutstanding)} | "
                        + $"{(row.Source == StockHolderSource.Form13F ? McpFormat.WholeNumber(row.Shares) : "—")} | — | "
                        + $"{LinkText(row.RollupBasis)} |"
                        + (
                            withPage
                                ? $" {MarkdownTable.EscapeCell(RowPage(row, _institutionLinkBuilder), "—")} |"
                                : ""
                        )
                );
            }
            hidden += group.Members.Count - shown.Count;
        }
        result.AppendLine();
        if (hidden > 0)
            result.AppendLine(
                $"_{McpFormat.WholeNumber(hidden)} more members are not shown; each parent's Holders column counts all of them._"
            );
        result.AppendLine(
            "_Each group sums its 13F filers, which the 13F rules keep disjoint, plus the insider and 13D/G blocks no 13F report of the listing contains; funds are never summed. Linked by is the evidence that chose each member's own parent, and the chain continues from that parent's own link: a GLEIF ultimate parent, then a GLEIF direct parent, both matched to a filer by LEI, then an SEC reporting link (other-manager lists, 13F notices). Parents never come from names._"
        );
        result.Append(McpOutput.PagedTruncationNote(page.Count, groups.Count, offset));
        return result.ToString().TrimEnd();
    }

    private static IEnumerable<StockHolderRow> ShownMembers(UltimateHolderGroup group) =>
        group.Members is [var only] && only.Cik == group.UltimateCik
            ? []
            : group.Members.Take(ChildrenShown);

    private static DisplayNameRequest NameRequest(StockHolderRow row) =>
        row.Source switch
        {
            StockHolderSource.Form13F => new DisplayNameRequest.InstitutionalHolder(row.StoredHolderCik, row.Name),
            StockHolderSource.Insider => new DisplayNameRequest.InsiderOwner(
                McpDisplayNames.PaddedOwnerCik(row.Cik),
                row.Name
            ),
            _ => null,
        };

    private static DisplayNameRequest NameRequest(UltimateHolderGroup group) =>
        group.Name == group.StoredHolderName && group.StoredHolderCik != null
            ? new DisplayNameRequest.InstitutionalHolder(group.StoredHolderCik, group.StoredHolderName)
            : group.Members is [var only] && only.Cik == group.UltimateCik && only.Name == group.Name
                ? NameRequest(only)
                : null;

    private async Task<(string Label, McpDisplayNames Names)> ResolveNames(
        EquityIssuer stock,
        string ticker,
        IEnumerable<DisplayNameRequest> requests
    )
    {
        var company = SecondaryTickerPolicy.RequiresExactListingScope(stock, ticker)
            ? null
            : new DisplayNameRequest.Company(stock.Id, stock.Name);
        var names = await McpDisplayNames.Resolve(_displayNameSource, requests.Append(company));
        return (ListingLabel(stock, ticker, names.Name(company)), names);
    }

    private static string RenderSummary(
        StockOwnershipRead read,
        string label,
        IReadOnlyList<UltimateHolderGroup> topGroups,
        McpDisplayNames names,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        var summary = read.Summary;
        var result = MarkdownTable.Start(
            $"## Ownership summary of {label}",
            Subtitle(read, null),
            "| Holder group | Holders | Shares | % Out | Summed |",
            "|--------------|---------|--------|-------|--------|"
        );
        void Line(OwnershipSummaryLine line, string summed) =>
            result.AppendLine(
                $"| {line.Label} | {(line.Holders == 0 && line.Label == "Remaining" ? "—" : McpFormat.WholeNumber(line.Holders))} | "
                    + $"{McpFormat.WholeNumber(line.Shares)} | {Percent(line.PercentOutstanding)} | {summed} |"
            );
        Line(summary.Institutional, "yes");
        Line(summary.Insiders, summary.InsidersNotSummedReason == null ? "yes" : "no");
        Line(summary.Schedule13DGOnly, "yes");
        if (summary.Remaining != null)
            Line(summary.Remaining, summary.RemainingNegative ? "negative, see note" : "rest");
        Line(summary.Funds, "no");
        result.AppendLine();
        if (summary.SharesOutstanding is { } outstanding)
            result.AppendLine(
                $"_Shares outstanding: {McpFormat.WholeNumber(outstanding)}, the issuer's latest reported count of common shares, on today's split basis._"
            );
        if (summary.PercentUnavailableReason != null)
            result.AppendLine($"_% Out is unavailable: {summary.PercentUnavailableReason}._");
        if (summary.InsidersNotSummedReason != null)
            result.AppendLine(
                $"_Insiders are listed but not summed: {summary.InsidersNotSummedReason}._"
            );
        if (summary.RemainingNegative)
            result.AppendLine(
                "_Remaining is negative: the summed disclosures exceed shares outstanding (filings dated at different times, or shares counted twice by holders that do not disclose their links). It is flagged, not clipped._"
            );
        if (summary.SplitUnresolvedRows > 0)
            result.AppendLine(
                $"_{McpFormat.WholeNumber(summary.SplitUnresolvedRows)} summed rows keep their filed counts because a split since cannot be attributed to the listing._"
            );
        result.AppendLine(
            "_13D/G-only counts each filer's latest 13D or 13G that no 13F report of the listing contains, that names no 13F filer (directly or through filings naming one another) and that no counted insider files; filings naming one another's filers count once. Funds are never summed: their shares sit inside their advisers' 13F reports._"
        );

        AppendBreakdown(result, "By holder type (13F shares)", summary.ByHolderType);
        AppendBreakdown(
            result,
            summary.StyleAsOf is { } styleAsOf
                ? $"By style (13F shares, measured {FormatDate(styleAsOf)})"
                : "By style (13F shares, no measured quarter yet)",
            summary.ByStyle
        );
        AppendBreakdown(result, "By location (13F shares)", summary.ByLocation);

        if (topGroups != null)
        {
            var withPage = topGroups.Any(group =>
                !string.IsNullOrEmpty(GroupPage(group, institutionLinkBuilder))
            );
            result.AppendLine();
            result.AppendLine("### Largest ultimate parents");
            result.AppendLine();
            result.AppendLine(
                "| # | Ultimate parent | CIK | Shares | % Out | Holders |"
                    + (withPage ? " Page |" : "")
            );
            result.AppendLine(
                "|---|-----------------|-----|--------|-------|---------|"
                    + (withPage ? "------|" : "")
            );
            var rank = 0;
            foreach (var group in topGroups)
                result.AppendLine(
                    $"| {++rank} | {MarkdownTable.EscapeCell(names.Name(NameRequest(group)) ?? group.Name, "—")} | {group.UltimateCik ?? "—"} | "
                        + $"{McpFormat.WholeNumber(group.Shares)} | {Percent(group.PercentOutstanding)} | {McpFormat.WholeNumber(group.Members.Count)} |"
                        + (
                            withPage
                                ? $" {MarkdownTable.EscapeCell(GroupPage(group, institutionLinkBuilder), "—")} |"
                                : ""
                        )
                );
        }
        return result.ToString().TrimEnd();
    }

    private static void AppendBreakdown(
        StringBuilder result,
        string title,
        IReadOnlyList<OwnershipBreakdownLine> lines
    )
    {
        if (lines.Count == 0)
            return;
        result.AppendLine();
        result.AppendLine($"### {title}");
        result.AppendLine();
        result.AppendLine("| Bucket | Holders | Shares | % Out |");
        result.AppendLine("|--------|---------|--------|-------|");
        foreach (var line in lines)
            result.AppendLine(
                $"| {line.Label} | {McpFormat.WholeNumber(line.Holders)} | {McpFormat.WholeNumber(line.Shares)} | {Percent(line.PercentOutstanding)} |"
            );
    }

    private static string RenderBeneficialOwnership(
        string label,
        int total,
        List<BeneficialOwnershipBlock> page,
        int offset,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"## Schedule 13D and 13G filers of {label}");
        result.AppendLine(
            $"{McpFormat.WholeNumber(total)} {(total == 1 ? "filer" : "filers")}, each on its latest 13D or 13G; shares restated onto today's split basis"
        );
        var rank = offset;
        foreach (var block in page)
        {
            rank++;
            var form = FormLabel(block.FilingType, block.IsAmendment);
            var change = block.ChangeShares is { } delta
                ? $", change {SignedWhole(delta)} since {FormatDate(block.PriorEventDate!.Value)}"
                : "";
            result.AppendLine();
            result.AppendLine(
                $"### {rank}. {MarkdownTable.EscapeCell(block.FilerName, "—")} (CIK {block.FilerCik ?? "—"})"
            );
            var filerPage = institutionLinkBuilder?.BuildInstitutionUrl(
                block.StoredFilerCik ?? block.FilerCik,
                block.FilerName
            );
            if (!string.IsNullOrEmpty(filerPage))
                result.AppendLine($"Page: {filerPage}");
            result.AppendLine(
                $"{form}, event {FormatDate(block.EventDate)}, filed {FormatDate(block.FilingDate)}, accession {block.AccessionNumber ?? "—"}"
                    + $"{RuleText(block.Rules)}: {McpFormat.WholeNumber(block.Shares)} shares"
                    + $"{(block.PercentOfClass is { } percent ? $", {McpFormat.Invariant(percent, "0.##")}% of class" : "")}{change}"
                    + $"{(block.SplitUnresolved ? " (as filed: a split since cannot be attributed)" : "")}"
                    + $"; status: {StatusText(block.Status, block.EventDate, null)}"
            );
            if (block.Purpose != null)
            {
                result.AppendLine($"Purpose (Item 4): {block.Purpose.Summary}");
                foreach (var category in block.Purpose.Categories.Where(c => c.Quote != null))
                    result.AppendLine($"- {category.Name}: \"{category.Quote}\"");
            }
            if (block.Persons.Count == 0)
            {
                result.AppendLine();
                result.AppendLine(
                    block.HasCoverPage
                        ? "_No reporting persons were read from this filing._"
                        : "_This filing's cover pages were not read, so its reporting persons are unknown._"
                );
                continue;
            }
            result.AppendLine();
            result.AppendLine(
                "| Reporting person | CIK | Type | Shares | % of class | Sole vote | Shared vote | Sole disposition | Shared disposition |"
            );
            result.AppendLine(
                "|------------------|-----|------|--------|------------|-----------|-------------|------------------|--------------------|"
            );
            foreach (var person in block.Persons)
                result.AppendLine(
                    $"| {MarkdownTable.EscapeCell(person.Name, "—")}{(person.IsLead ? " (lead)" : "")} | {person.Cik ?? "—"} | {TypeCodes(person.Types)} | "
                        + $"{McpFormat.WholeNumber(person.AggregateAmountOwned)} | {(person.PercentOfClass is { } p ? McpFormat.Invariant(p, "0.##") + "%" : "—")} | "
                        + $"{McpFormat.WholeNumber(person.SoleVotingPower)} | {McpFormat.WholeNumber(person.SharedVotingPower)} | "
                        + $"{McpFormat.WholeNumber(person.SoleDispositivePower)} | {McpFormat.WholeNumber(person.SharedDispositivePower)} |"
                );
        }
        result.AppendLine();
        result.AppendLine(
            "_Reporting persons are not additive: each states its own beneficial ownership of the same block, so the filing's block is the lead person's amount. A 13D or 13G stays in force until the filer amends it, so an old event date can still be current: a block with no filing in 24 months reads unconfirmed, never sold; one amended below 5% ended the filer's duty to amend, not necessarily the holding._"
        );
        result.Append(McpOutput.PagedTruncationNote(page.Count, total, offset));
        return result.ToString().TrimEnd();
    }

    private static StringBuilder Start(
        StockOwnershipRead read,
        string label,
        string count,
        bool withPage
    ) =>
        MarkdownTable.Start(
            $"## Holders of {label}",
            Subtitle(read, count),
            "| # | Holder | ID | Source | As of | Shares | Change | % Out | Value | Type | Notes |"
                + (withPage ? " Page |" : ""),
            "|---|--------|----|--------|-------|--------|--------|-------|-------|------|-------|"
                + (withPage ? "------|" : "")
        );

    private static string Subtitle(StockOwnershipRead read, string count)
    {
        var parts = new List<string>();
        if (count != null)
            parts.Add(count);
        if (read.Anchor is { } anchor)
            parts.Add(
                anchor.IsCombined
                    ? $"13F quarter {FormatDate(anchor.ReportDate)}, combined view (the filing window is open, so filers that have not filed yet carry their {FormatDate(anchor.PreviousReportDate!.Value)} positions)"
                    : $"13F quarter {FormatDate(anchor.ReportDate)}"
            );
        if (read.ExactListing)
            parts.Add("exact listing: insiders and % Out are issuer-wide, so they are not shown");
        return string.Join("; ", parts);
    }

    private static string Row(
        string rank,
        StockHolderRow row,
        bool nested,
        bool withPage,
        IInstitutionLinkBuilder institutionLinkBuilder,
        McpDisplayNames names
    )
    {
        var notes = new List<string>();
        if (!string.IsNullOrEmpty(row.Detail))
            notes.Add(row.Detail);
        if (row.Purpose != null)
            notes.Add($"purpose: {row.Purpose.Summary}");
        var percentOnly = StockOwnershipPrecedence.StatesOnlyAPercentage(row);
        if (percentOnly)
            notes.Add(
                $"{McpFormat.Invariant(row.FiledPercentOfClass!.Value, "0.##")}% {StockOwnershipPrecedence.PercentMeasure(row)} as filed, no share count"
            );
        if (row.Carried)
            notes.Add("carried, not yet filed for the newest quarter");
        if (row.Has(StockHolderRowFlags.Stale))
            notes.Add("stale");
        if (row.Has(StockHolderRowFlags.Unconfirmed))
            notes.Add($"unconfirmed, last confirmed {FormatDate(row.AsOf)}");
        if (row.Has(StockHolderRowFlags.SplitUnresolved))
            notes.Add("as filed, split since unattributed");
        if (row.Has(StockHolderRowFlags.IssuerWide))
            notes.Add("issuer-wide");
        if (row.Has(StockHolderRowFlags.NotSummed))
            notes.Add("not summed");
        var change = row.ChangeShares is { } delta ? SignedWhole(delta) : "—";
        var shares = percentOnly ? "—" : McpFormat.WholeNumber(row.Shares);
        var name = names.Name(NameRequest(row)) ?? row.Name;
        return $"| {rank} | {(nested ? "↳ " : "")}{MarkdownTable.EscapeCell(name, "—")} | {IdText(row.HolderKey)} | {SourceText(row.Source)} | "
            + $"{FormatDate(row.AsOf)} | {shares} | {change} | {Percent(row.PercentOutstanding)} | "
            + $"{(row.Value is { } value ? McpFormat.CompactUsd(value) : "—")} | {HolderBucketTokens.Label(row.EntityType)} | "
            + $"{MarkdownTable.EscapeCell(string.Join("; ", notes), "—")} |"
            + (
                withPage
                    ? $" {MarkdownTable.EscapeCell(RowPage(row, institutionLinkBuilder), "—")} |"
                    : ""
            );
    }

    private static string RowPage(
        StockHolderRow row,
        IInstitutionLinkBuilder institutionLinkBuilder
    ) =>
        institutionLinkBuilder == null || row.InstitutionalHolderId == null
            ? null
            : institutionLinkBuilder.BuildInstitutionUrl(row.StoredHolderCik ?? row.Cik, row.Name);

    private static string GroupPage(
        UltimateHolderGroup group,
        IInstitutionLinkBuilder institutionLinkBuilder
    ) =>
        institutionLinkBuilder == null || string.IsNullOrWhiteSpace(group.StoredHolderCik)
            ? null
            : institutionLinkBuilder.BuildInstitutionUrl(
                group.StoredHolderCik,
                group.StoredHolderName
            );

    private static void AppendRowNotes(StringBuilder result, StockOwnershipRead read)
    {
        result.AppendLine(
            "_Shares are restated onto today's split basis. Change compares each row with the same holder's previous filing in the same source (13F quarter, 13D or 13G, Form 4, N-PORT report); a dash means no comparable previous filing, as when an insider's indirect line states several balances. Rows nest by CIK and SEC reporting links, never by name; funds and nested 13D/G rows are not summed, since a 13F report already holds them._"
        );
        if (
            read.Summary.SharesOutstanding is { } outstanding
            && read.Summary.PercentUnavailableReason == null
        )
            result.AppendLine(
                $"_% Out is of {McpFormat.WholeNumber(outstanding)} shares outstanding._"
            );
        else if (read.Summary.PercentUnavailableReason != null)
            result.AppendLine($"_% Out is unavailable: {read.Summary.PercentUnavailableReason}._");
    }

    private static string SourceText(StockHolderSource source) =>
        source switch
        {
            StockHolderSource.Form13F => "13F",
            StockHolderSource.Schedule13D => "13D",
            StockHolderSource.Schedule13G => "13G",
            StockHolderSource.Insider => "Insider",
            StockHolderSource.Fund => "Fund",
            StockHolderSource.NonUs => "Non-US",
            _ => source.ToString(),
        };

    private static string LinkText(HolderRollupBasis? basis) =>
        basis switch
        {
            HolderRollupBasis.Self => "the parent itself",
            HolderRollupBasis.ReportingParent => "13F reporting link",
            HolderRollupBasis.GleifDirectParent => "GLEIF direct parent",
            HolderRollupBasis.GleifUltimateParent => "GLEIF ultimate parent",
            _ => "—",
        };

    private static string IdText(StockHolderKey key) =>
        key.Kind switch
        {
            StockHolderKeyKind.Cik => $"CIK {key.Value}",
            StockHolderKeyKind.SeriesId => key.Value,
            StockHolderKeyKind.Lei => $"LEI {key.Value}",
            _ => "—",
        };

    internal static string FormLabel(FilingType type, bool amendment) =>
        (type == FilingType.Schedule13D ? "SC 13D" : "SC 13G") + (amendment ? "/A" : "");

    /// <summary>A stake's status as the tools word it, dated where the date carries the meaning.</summary>
    internal static string StatusText(
        Schedule13DGStakeStatus status,
        DateOnly eventDate,
        DateOnly? delistedOn
    ) =>
        status switch
        {
            Schedule13DGStakeStatus.Unconfirmed =>
                $"unconfirmed, last confirmed {FormatDate(eventDate)}",
            Schedule13DGStakeStatus.BelowThreshold => $"below 5% since {FormatDate(eventDate)}",
            Schedule13DGStakeStatus.Exited => $"exited {FormatDate(eventDate)}",
            Schedule13DGStakeStatus.SecurityRetired => delistedOn is { } date
                ? $"security delisted {FormatDate(date)}"
                : "security delisted",
            _ => "current",
        };

    internal static string RuleText(Schedule13GRules rules)
    {
        var parts = new List<string>();
        if (rules.HasFlag(Schedule13GRules.QualifiedInstitution))
            parts.Add("13d-1(b)");
        if (rules.HasFlag(Schedule13GRules.PassiveInvestor))
            parts.Add("13d-1(c)");
        if (rules.HasFlag(Schedule13GRules.ExemptInvestor))
            parts.Add("13d-1(d)");
        return parts.Count == 0 ? "" : $", Rule {string.Join(", ", parts)}";
    }

    private static string TypeCodes(ReportingPersonTypes types)
    {
        if (types == ReportingPersonTypes.None)
            return "—";
        var codes = Enum.GetValues<ReportingPersonTypes>()
            .Where(flag => flag != ReportingPersonTypes.None && types.HasFlag(flag))
            .Select(flag =>
            {
                var name = flag.NameForHumans();
                var open = name.LastIndexOf('(');
                return open >= 0 ? name[(open + 1)..].TrimEnd(')') : name;
            });
        return string.Join(", ", codes);
    }

    private static string ListingLabel(EquityIssuer stock, string listedTicker, string companyName = null) =>
        SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker)
            ? listedTicker
            : $"{companyName ?? stock.Name} ({listedTicker})";

    private static string Percent(decimal? value) =>
        value is { } percent ? McpFormat.Invariant(percent, "F2") + "%" : "—";

    private static string SignedWhole(long value) =>
        (value > 0 ? "+" : "") + McpFormat.WholeNumber(value);

    private static string FormatDate(DateOnly date) => McpFormat.Invariant(date, "yyyy-MM-dd");
}
