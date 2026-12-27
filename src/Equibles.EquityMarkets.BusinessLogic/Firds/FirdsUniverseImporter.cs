using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Esma.Models;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.EquityMarkets.BusinessLogic.Firds;

// Keeps the FIRDS universe current per authority: shares, plus exchange-traded funds, commodities and notes on venues the
// catalog covers. Each CFI category's newest complete full set replaces that category's rows, then every delta published
// since is applied in order. A file is read again only for a venue the catalog started covering after it was read.
// Debt is kept only for the commodities and notes an exchange's own list names (ReadNamedDebt), never as a universe.
[Service]
public class FirdsUniverseImporter(
    IEnumerable<IFirdsFileIndex> indexes,
    IEnumerable<IExchangeTradedProductDirectorySource> productSources,
    IServiceScopeFactory scopeFactory,
    ILogger<FirdsUniverseImporter> logger
) : IImporter
{
    // Each batch is one short transaction, so an import never holds row locks for a whole file.
    private const int BatchSize = 1_000;
    private static readonly TimeSpan RegisterHeldDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StaleDownloadAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan IndexLookback = TimeSpan.FromDays(14);

    public async Task Import(CancellationToken cancellationToken)
    {
        FirdsDownloader.SweepStaleFiles(StaleDownloadAge);
        foreach (var index in indexes)
        {
            try
            {
                await ImportAuthority(index, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "FIRDS import for {Authority} failed; its stored universe is unchanged",
                    index.Authority
                );
            }
        }
    }

    private async Task ImportAuthority(IFirdsFileIndex index, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var runs = scope.ServiceProvider.GetRequiredService<FirdsImportRunRepository>();
        var records = scope.ServiceProvider.GetRequiredService<FirdsInstrumentRecordRepository>();
        // Taken before anything is read: whatever another importer recorded meanwhile is then never read twice.
        await using var hold = await HoldRegister(records, index.Authority, cancellationToken);
        var latestFull = new Dictionary<char, DateOnly?>();
        foreach (var category in Categories)
            latestFull[category] = await runs.GetLatestFullPublication(
                index.Authority,
                category,
                cancellationToken
            );
        var namedDebt = await NamedDebtLines(index.Authority, runs, cancellationToken);
        latestFull[Debt] =
            namedDebt.Count == 0
                ? null
                : await runs.GetLatestFullPublication(index.Authority, Debt, cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // A category with no full set yet looks back far enough to find its first one.
        var since = (namedDebt.Count == 0 ? Categories : [.. Categories, Debt]).Min(category =>
            latestFull[category] ?? today.AddDays(-IndexLookback.Days)
        );
        var files = await index.ListEquityFiles(since, cancellationToken);
        var readNow = new HashSet<char>();
        foreach (var category in Categories)
        {
            var newest = NewestCompleteSet(index.Authority, files, category);
            if (newest == null && latestFull[category] == null)
            {
                logger.LogWarning(
                    "{Authority} published no complete {Category} full set in the last {Days} days",
                    index.Authority,
                    category,
                    IndexLookback.Days
                );
                continue;
            }
            if (
                newest != null
                && (latestFull[category] == null || newest.Key > latestFull[category])
            )
            {
                try
                {
                    await ImportFullSet(
                        index,
                        runs,
                        records,
                        category,
                        newest.ToList(),
                        cancellationToken
                    );
                    latestFull[category] = newest.Key;
                    readNow.Add(category);
                }
                // A broken fund set must not stall the share deltas; it records no run, so the next pass retries it.
                catch (Exception exception)
                    when (category != 'E' && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(
                        exception,
                        "{Authority} full {Category} set {PublishedOn} failed; shares keep their deltas",
                        index.Authority,
                        category,
                        newest.Key
                    );
                }
            }
        }
        // Like a broken fund set, a failed re-read must not stall the share deltas; it records no coverage, so the
        // next pass retries it.
        try
        {
            await ReadNewlyCoveredVenues(
                index,
                runs,
                records,
                files,
                latestFull,
                readNow,
                cancellationToken
            );
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "{Authority} stored full sets could not be read again for newly covered venues; the next pass retries",
                index.Authority
            );
        }
        // Nor may a failed debt read: without its marker the next pass reads the set and the deltas since again.
        if (namedDebt.Count > 0)
            try
            {
                latestFull[Debt] = await ReadNamedDebt(
                    index,
                    runs,
                    records,
                    files,
                    namedDebt,
                    latestFull[Debt],
                    cancellationToken
                );
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    exception,
                    "{Authority} debt rows of exchange-listed commodities and notes could not be read; the next pass retries",
                    index.Authority
                );
                await runs.SetMarker(
                    index.Authority,
                    FirdsImportRunRepository.NamedDebtPrefix,
                    null,
                    cancellationToken
                );
            }
        // Shares drive the delta walk, as before; a delta older than a category's full set must not rewind that category.
        if (latestFull['E'] is not { } sharesFrom)
            return;
        foreach (
            var delta in files
                .Where(file =>
                    file.FileType == FirdsFileType.Delta && file.PublishedOn >= sharesFrom
                )
                .OrderBy(file => file.PublishedOn)
                .ThenBy(file => file.FileName)
        )
        {
            if (await runs.Exists(index.Authority, delta.FileName, cancellationToken))
                continue;
            var run = await ImportFile(
                index,
                records,
                delta,
                record => latestFull[record.Cfi[0]] is { } from && delta.PublishedOn >= from,
                cancellationToken,
                namedDebt
            );
            runs.Add(run);
            await runs.SaveChanges();
        }
    }

    // One importer at a time works on an authority's rows; a second one waits its turn. It asks again instead of waiting
    // inside PostgreSQL, where one long statement would keep vacuum from every row that died since it began.
    private async Task<IAsyncDisposable> HoldRegister(
        FirdsInstrumentRecordRepository records,
        string authority,
        CancellationToken cancellationToken
    )
    {
        var hold = await records.TryHoldRegister(authority, cancellationToken);
        if (hold == null)
            logger.LogInformation(
                "Another importer is reading the {Authority} register; this one waits for it",
                authority
            );
        while (hold == null)
        {
            await Task.Delay(RegisterHeldDelay, cancellationToken);
            hold = await records.TryHoldRegister(authority, cancellationToken);
        }
        return hold;
    }

    // Every commodity or note an exchange's own committed list names, on each register venue of its market: the only lines
    // whose debt rows are kept. A list that cannot be read names none and forgets the marker, so the next pass reads the
    // rows its deltas would have updated again.
    private async Task<HashSet<(string Isin, string Mic)>> NamedDebtLines(
        string authority,
        FirdsImportRunRepository runs,
        CancellationToken cancellationToken
    )
    {
        var named = new HashSet<(string Isin, string Mic)>();
        try
        {
            foreach (
                var market in EquityMarketCatalog.All.Where(m => m.FirdsAuthority == authority)
            )
            {
                foreach (var source in productSources.Where(source => source.Supports(market)))
                {
                    var isins = await source.GetCommodityAndNoteIsins(cancellationToken);
                    named.UnionWith(
                        isins.SelectMany(isin => market.FirdsVenueCodes.Select(mic => (isin, mic)))
                    );
                }
            }
            return named;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                exception,
                "{Authority} exchange-listed commodities and notes could not be read; no debt row is kept in this pass",
                authority
            );
            await runs.SetMarker(
                authority,
                FirdsImportRunRepository.NamedDebtPrefix,
                null,
                cancellationToken
            );
            return [];
        }
    }

    // Reads the newest debt set for the named lines when it is new or the exchange's list changed since the last read, then
    // the deltas already recorded since that set, which kept no debt row for a line not named then. Nothing is stored
    // until all of it is read, so a failure never revives a line a delta ended. Answers the set the stored rows stand on.
    private async Task<DateOnly?> ReadNamedDebt(
        IFirdsFileIndex index,
        FirdsImportRunRepository runs,
        FirdsInstrumentRecordRepository records,
        IReadOnlyList<FirdsFile> files,
        HashSet<(string Isin, string Mic)> named,
        DateOnly? latest,
        CancellationToken cancellationToken
    )
    {
        var marker =
            FirdsImportRunRepository.NamedDebtPrefix
            + Fingerprint(named.Select(line => line.Isin + ":" + line.Mic));
        var listRead = await runs.Exists(index.Authority, marker, cancellationToken);
        var newest = NewestCompleteSet(index.Authority, files, Debt);
        if (newest == null || newest.Key < latest)
        {
            if (!listRead)
                logger.LogWarning(
                    "{Authority} lists no complete debt full set to read exchange-listed commodities and notes from",
                    index.Authority
                );
            return latest;
        }
        if (listRead && newest.Key == latest)
            return latest;
        var held = new Dictionary<(string Isin, string Mic), FirdsInstrumentRecord>();
        async Task<int> Collect(FirdsFile file)
        {
            var read = 0;
            await foreach (var record in ReadRecords(index, file, cancellationToken))
            {
                read++;
                var line = (record.Isin, record.Mic);
                if (!named.Contains(line))
                    continue;
                // A delta that moves the line out of debt leaves it to its new category's rows.
                if (record.Cfi[0] == Debt)
                    held[line] = Map(index.Authority, record, DateTime.UtcNow);
                else
                    held.Remove(line);
            }
            return read;
        }
        var parts = new List<(FirdsFile File, int Read, int Stored)>();
        foreach (var part in newest.OrderBy(part => part.FileName))
        {
            var before = held.Count;
            var read = await Collect(part);
            parts.Add((part, read, held.Count - before));
        }
        // A set that states debt but none of the named lines leaves nothing held, and their rows end below: unlike a whole
        // category, a short list of lines can all leave the register. A set that states no record at all was not read.
        if (parts.Sum(part => part.Read) == 0)
            throw new InvalidDataException(
                $"{index.Authority} full debt set {newest.Key:yyyy-MM-dd} states no record; no line is retired."
            );
        foreach (
            var delta in files
                .Where(file =>
                    file.FileType == FirdsFileType.Delta && file.PublishedOn >= newest.Key
                )
                .OrderBy(file => file.PublishedOn)
                .ThenBy(file => file.FileName)
        )
        {
            if (await runs.Exists(index.Authority, delta.FileName, cancellationToken))
                await Collect(delta);
        }
        foreach (var batch in held.Values.Chunk(BatchSize))
            await records.UpsertRange(batch, cancellationToken);
        var removed = await records.RetireAbsent(
            index.Authority,
            Debt,
            held.Keys.ToHashSet(),
            DateTime.UtcNow,
            cancellationToken
        );
        if (newest.Key != latest)
        {
            foreach (var (file, read, stored) in parts)
                runs.Add(Run(index.Authority, file, read, stored));
        }
        await runs.SetMarker(
            index.Authority,
            FirdsImportRunRepository.NamedDebtPrefix,
            marker,
            cancellationToken
        );
        logger.LogInformation(
            "{Authority} full debt set {PublishedOn} read for {Named} exchange-listed commodity and note lines: {Stored} rows stored, {Removed} rows retired",
            index.Authority,
            newest.Key,
            named.Count,
            held.Count,
            removed
        );
        return newest.Key;
    }

    // Products are stored only on covered venues, so a venue the catalog starts covering holds none of its rows until
    // the next weekly full set. When the covered set changes, each stored full set is read once more for the covered
    // venues holding no product row of its category; every other row stays as the deltas since left it.
    private async Task ReadNewlyCoveredVenues(
        IFirdsFileIndex index,
        FirdsImportRunRepository runs,
        FirdsInstrumentRecordRepository records,
        IReadOnlyList<FirdsFile> files,
        Dictionary<char, DateOnly?> latestFull,
        HashSet<char> readNow,
        CancellationToken cancellationToken
    )
    {
        if (await runs.Exists(index.Authority, Coverage, cancellationToken))
            return;
        var reads =
            new List<(
                char Category,
                DateOnly PublishedOn,
                HashSet<string> Added,
                List<FirdsFile> Parts
            )>();
        // A set read in this pass already carries every covered venue.
        foreach (
            var category in Categories.Where(category =>
                !readNow.Contains(category) && latestFull[category].HasValue
            )
        )
        {
            var publishedOn = latestFull[category].Value;
            var held = await records.GetProductVenues(
                index.Authority,
                category == 'C' ? "CE" : "EY",
                cancellationToken
            );
            var added = CoveredVenues
                .Where(venue => !held.Contains(venue))
                .ToHashSet(StringComparer.Ordinal);
            if (added.Count == 0)
                continue;
            var parts = files
                .Where(file =>
                    file.FileType == FirdsFileType.Full
                    && FirdsFileNames.FullCategory(file.FileName) == category
                    && file.PublishedOn == publishedOn
                )
                .ToList();
            // The index lists the stored set in part or not at all: nothing is read and the coverage stays unrecorded,
            // so a later pass asks again without reading another category's set twice.
            if (parts.Count == 0 || !IsCompleteSet(index.Authority, publishedOn, parts))
                return;
            reads.Add((category, publishedOn, added, parts));
        }
        foreach (var (category, publishedOn, added, parts) in reads)
        {
            var stored = 0;
            foreach (var part in parts.OrderBy(part => part.FileName))
                stored += (
                    await ImportFile(
                        index,
                        records,
                        part,
                        record =>
                            record.Cfi[0] == category
                            && IsExchangeTradedProduct(record.Cfi)
                            && added.Contains(record.Mic ?? ""),
                        cancellationToken
                    )
                ).RowsStored;
            logger.LogInformation(
                "{Authority} full {Category} set {PublishedOn} read again for {Venues} covered venues holding no product row: {Stored} rows stored",
                index.Authority,
                category,
                publishedOn,
                added.Count,
                stored
            );
        }
        await runs.SetCoverage(index.Authority, Coverage, cancellationToken);
    }

    // The register-led reader covers shares. Adding those venues must not retain or replay their structured products.
    private static readonly HashSet<string> CoveredVenues = EquityMarketCatalog
        .All.Where(market => market.DirectorySource != EquityMarketCatalog.RegisterDirectorySource)
        .SelectMany(market => market.FirdsVenueCodes)
        .ToHashSet(StringComparer.Ordinal);

    // The covered product venue set as one stored marker per authority.
    private static readonly string Coverage =
        FirdsImportRunRepository.CoveragePrefix + Fingerprint(CoveredVenues);

    private static string Fingerprint(IEnumerable<string> values) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        ',',
                        values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    )
                )
            )
        )[..16];

    private IGrouping<DateOnly, FirdsFile> NewestCompleteSet(
        string authority,
        IReadOnlyList<FirdsFile> files,
        char category
    ) =>
        files
            .Where(file =>
                file.FileType == FirdsFileType.Full
                && FirdsFileNames.FullCategory(file.FileName) == category
            )
            .GroupBy(file => file.PublishedOn)
            .Where(set => IsCompleteSet(authority, set.Key, set.ToList()))
            .OrderByDescending(set => set.Key)
            .FirstOrDefault();

    // Parts are named NNofMM; a set is complete only when every part is listed once and all agree on the total.
    private bool IsCompleteSet(string authority, DateOnly publishedOn, List<FirdsFile> parts)
    {
        var totals = parts
            .Select(part => int.Parse(part.FileName[^6..^4], CultureInfo.InvariantCulture))
            .Distinct()
            .ToList();
        var names = parts.Select(part => part.FileName).Distinct().Count();
        if (totals.Count == 1 && totals[0] > 0 && names == parts.Count && parts.Count == totals[0])
            return true;
        if (totals.Count == 1 && names == parts.Count && parts.Count < totals[0])
            logger.LogDebug(
                "{Authority} full set {PublishedOn} lists {Parts} of {Expected} parts so far",
                authority,
                publishedOn,
                parts.Count,
                totals[0]
            );
        else
            logger.LogWarning(
                "{Authority} full set {PublishedOn} is inconsistent ({Parts} entries, totals {Totals}) and is ignored until the index is coherent",
                authority,
                publishedOn,
                parts.Count,
                string.Join(",", totals)
            );
        return false;
    }

    private async Task ImportFullSet(
        IFirdsFileIndex index,
        FirdsImportRunRepository runs,
        FirdsInstrumentRecordRepository records,
        char category,
        List<FirdsFile> parts,
        CancellationToken cancellationToken
    )
    {
        // Every key the set states, across all its parts: a part that fails ends the read here, before any line is retired.
        var stated = new HashSet<(string Isin, string Mic)>();
        var imported = new List<FirdsImportRun>();
        foreach (var part in parts.OrderBy(part => part.FileName))
            imported.Add(
                await ImportFile(
                    index,
                    records,
                    part,
                    record => record.Cfi[0] == category,
                    cancellationToken,
                    stated: stated
                )
            );
        // No register loses a whole category between two sets: one that states no line of it was misread, or is broken.
        if (stated.Count == 0)
            throw new InvalidDataException(
                $"{index.Authority} full {category} set {parts[0].PublishedOn:yyyy-MM-dd} states no line this stores; no line is retired."
            );
        var removed = await records.RetireAbsent(
            index.Authority,
            category,
            stated,
            DateTime.UtcNow,
            cancellationToken
        );
        // Runs are recorded only once the whole set and its sweep landed, so a retry re-reads every part.
        foreach (var run in imported)
            runs.Add(run);
        await runs.SaveChanges();
        logger.LogInformation(
            "{Authority} full {Category} set {PublishedOn} imported: {Stored} rows stored across {Parts} parts, {Removed} rows retired",
            index.Authority,
            category,
            parts[0].PublishedOn,
            imported.Sum(run => run.RowsStored),
            parts.Count,
            removed
        );
    }

    private async Task<FirdsImportRun> ImportFile(
        IFirdsFileIndex index,
        FirdsInstrumentRecordRepository records,
        FirdsFile file,
        Func<FirdsRecord, bool> admits,
        CancellationToken cancellationToken,
        IReadOnlySet<(string Isin, string Mic)> namedDebt = null,
        HashSet<(string Isin, string Mic)> stated = null
    )
    {
        var observedAt = DateTime.UtcNow;
        var read = 0;
        var stored = 0;
        var written = 0;
        var batch = new Dictionary<(string Isin, string Mic), FirdsInstrumentRecord>();
        await foreach (var record in ReadRecords(index, file, cancellationToken))
        {
            read++;
            var stores =
                IsStored(record)
                || record.Cfi[0] == Debt && namedDebt?.Contains((record.Isin, record.Mic)) == true;
            if (!stores || !admits(record))
                continue;
            stated?.Add((record.Isin, record.Mic));
            batch[(record.Isin, record.Mic)] = Map(index.Authority, record, observedAt);
            if (batch.Count >= BatchSize)
            {
                written += await records.UpsertRange(batch.Values, cancellationToken);
                stored += batch.Count;
                batch.Clear();
            }
        }
        if (batch.Count > 0)
        {
            written += await records.UpsertRange(batch.Values, cancellationToken);
            stored += batch.Count;
        }
        logger.LogInformation(
            "{Authority} {FileName}: {Read} records read, {Stored} rows stored, {Written} of them new or changed",
            index.Authority,
            file.FileName,
            read,
            stored,
            written
        );
        return Run(index.Authority, file, read, stored);
    }

    private static async IAsyncEnumerable<FirdsRecord> ReadRecords(
        IFirdsFileIndex index,
        FirdsFile file,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        using var download = await index.Download(file, cancellationToken);
        await using var xml = download.OpenXml();
        await foreach (var record in FirdsRecordReader.Read(xml, cancellationToken))
            yield return record;
    }

    private static FirdsImportRun Run(string authority, FirdsFile file, int read, int stored) =>
        new()
        {
            Authority = authority,
            Kind = file.FileType == FirdsFileType.Full ? FirdsFileKind.Full : FirdsFileKind.Delta,
            FileName = file.FileName,
            PublishedOn = file.PublishedOn,
            Checksum = file.Checksum,
            ImportedAt = DateTime.UtcNow,
            RowsRead = read,
            RowsStored = stored,
        };

    private static readonly char[] Categories = ['E', 'C'];
    private const char Debt = 'D';

    internal static bool IsStored(FirdsRecord record) =>
        IsEquity(record.Cfi)
        || IsExchangeTradedProduct(record.Cfi) && CoveredVenues.Contains(record.Mic ?? "");

    // CFI category E is equities; group Y is structured products sold under equity ISINs, not ownership.
    internal static bool IsEquity(string cfi) =>
        cfi is { Length: 6 } && cfi[0] == 'E' && cfi[1] != 'Y';

    // Group CE is exchange-traded funds; EY holds the exchange-traded commodities and notes a venue lists as products.
    internal static bool IsExchangeTradedProduct(string cfi) =>
        cfi is { Length: 6 }
        && (
            cfi.StartsWith("CE", StringComparison.Ordinal)
            || cfi.StartsWith("EY", StringComparison.Ordinal)
        );

    private static FirdsInstrumentRecord Map(
        string authority,
        FirdsRecord record,
        DateTime observedAt
    ) =>
        new()
        {
            Authority = authority,
            Isin = record.Isin,
            Mic = record.Mic,
            IssuerRequested = record.IssuerRequested,
            Lei = record.Lei,
            Cfi = record.Cfi,
            Currency = Clip(record.Currency, 3),
            FullName = Clip(record.FullName, 350),
            ShortName = Clip(record.ShortName, 35),
            FirstTradeDate = record.FirstTradeDate,
            TerminationDate = record.TerminationDate,
            RelevantCompetentAuthority = Clip(record.RelevantCompetentAuthority, 2),
            RelevantTradingVenue = Clip(record.RelevantTradingVenue, 4),
            ObservedAt = observedAt,
            // A termination the delta reports without a date leaves the live universe from this observation on.
            RemovedAt =
                record.Kind == FirdsRecordKind.Terminated && record.TerminationDate == null
                    ? observedAt
                    : null,
        };

    private static string Clip(string value, int length) =>
        value == null ? null
        : value.Length <= length ? value
        : value[..length];
}
