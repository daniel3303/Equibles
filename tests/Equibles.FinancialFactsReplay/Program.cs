using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Equibles.FinancialFactsReplay;

// Replays FinancialFactImportQualityFilter over SEC's bulk Company Facts archive at a PR's base
// and at its head, and fails when the head newly serves a wrong figure or wrongly refuses a figure
// on a served latest period that acknowledged.json does not name. Run by
// .github/workflows/financial-facts-replay.yml:
//   replay  --corpus companyfacts.zip --out base.tsv              (built at the base commit)
//   compare --corpus companyfacts.zip --base base.tsv --out dir   (built at the head commit)
// share-counts is a shadow run by hand: what ShareCountScale would correct and refuse, changing nothing:
//   share-counts --corpus companyfacts.zip --out dir [--splits splits.csv] [--closes closes.csv] [--filings filings.csv]
//   filings.csv: cik,accession,filed,read,states_classes (1 or 0); a cover count proves nothing without it
//   --rows rows.tsv instead of --corpus reads stored figures with their precision (StoredRows), as the gate does
//   splits.csv: cik,date,ratio,in_prices      closes.csv: cik,start,end,close (a typical close, today's share basis)
// Optional: --workers N, --only CIK[,CIK...], --skip CIK[,CIK...], --filer-minutes M (default 10),
// --acknowledged file, --base-label, --head-label.
// Exit codes: 0 passed, 1 unacknowledged violations or a filer the head cannot finish, 2 the replay
// itself is invalid.

// One number format for the report wherever it runs.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var command = args.FirstOrDefault();
var options = ReplayOptions.Parse(args.Skip(1).ToArray());
var clock = Stopwatch.StartNew();
try
{
    switch (command)
    {
        case "replay":
            return Replay(options, clock);
#if !REPLAY_ONLY
        case "compare":
            return Compare(options, clock);
        case "share-counts":
            return ShareCounts(options, clock);
#endif
        default:
            Console.Error.WriteLine("usage: replay|compare|share-counts --corpus <zip> ...");
            return 2;
    }
}
catch (Exception exception) when (exception is InvalidOperationException or IOException)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

static int Replay(ReplayOptions options, Stopwatch clock)
{
    using var output = new StreamWriter(options.Required("out"));
    var gate = new object();
    var unreadable = 0;
    ForEachFiler(
        options,
        clock,
        (entry, filer) =>
        {
            if (filer == null)
            {
                Interlocked.Increment(ref unreadable);
                return;
            }
            var line = ReplayLine.Format(
                entry,
                filer.Facts.Count,
                RejectedWithin(filer, FilerBudget(options))
            );
            lock (gate)
                output.WriteLine(line);
        }
    );
    Console.Error.WriteLine(
        $"replay done in {clock.Elapsed:hh\\:mm\\:ss}; unreadable entries: {unreadable}"
    );
    return 0;
}

#if !REPLAY_ONLY
static int Compare(ReplayOptions options, Stopwatch clock)
{
    var baseResults = ReplayLine.Load(options.Required("base"));
    var outDir = Directory.CreateDirectory(options.Required("out")).FullName;
    var report = new ReplayReport
    {
        BaseLabel = options.Get("base-label") ?? "base",
        HeadLabel = options.Get("head-label") ?? "head",
        Corpus = Path.GetFileName(options.Required("corpus")),
    };
    ForEachFiler(
        options,
        clock,
        (entry, filer) =>
        {
            if (!baseResults.TryGetValue(entry, out var baseResult))
            {
                if (filer != null)
                    report.AddMismatch(entry);
                else
                    report.AddUnreadable(entry);
                return;
            }
            if (filer == null || filer.Facts.Count != baseResult.Facts)
            {
                report.AddMismatch(entry);
                return;
            }
            var head = RejectedWithin(filer, FilerBudget(options));
            if (head == null || baseResult.Rejected == null)
            {
                report.AddTimedOut(
                    entry,
                    atHead: head == null,
                    atBase: baseResult.Rejected == null
                );
                return;
            }
            report.Add(FilerComparison.Compare(filer, baseResult.Rejected, head.ToHashSet()));
        }
    );
    report.Settle(Acknowledgement.Load(options.Get("acknowledged")));

    File.WriteAllText(Path.Combine(outDir, "report.md"), report.Markdown());
    File.WriteAllText(Path.Combine(outDir, "report.json"), report.Json());
    Console.Error.WriteLine($"compare done in {clock.Elapsed:hh\\:mm\\:ss}");
    Console.WriteLine(report.Markdown());
    return report.Invalid ? 2
        : report.Failed ? 1
        : 0;
}

static int ShareCounts(ReplayOptions options, Stopwatch clock)
{
    var replay = new ShareCountReplay(
        options.Get("splits"),
        options.Get("closes"),
        options.Get("filings")
    );
    var unreadable = 0;
    if (options.Get("rows") is { } rows)
        Parallel.ForEach(
            StoredRows.Read(rows),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = int.Parse(
                    options.Get("workers") ?? Environment.ProcessorCount.ToString()
                ),
            },
            filer => replay.Add(filer)
        );
    else
        ForEachFiler(
            options,
            clock,
            (_, filer) =>
            {
                if (filer == null)
                    Interlocked.Increment(ref unreadable);
                else
                    replay.Add(filer);
            }
        );
    var outDir = Directory.CreateDirectory(options.Required("out")).FullName;
    File.WriteAllLines(Path.Combine(outDir, "share-counts.tsv"), replay.Rows());
    Console.WriteLine(replay.Summary());
    Console.Error.WriteLine(
        $"share counts done in {clock.Elapsed:hh\\:mm\\:ss}; unreadable entries: {unreadable}"
    );
    return 0;
}
#endif

// The filter's refusals for one filer, or null when it does not finish within the budget: a filer
// the vote could not finish once held a whole replay for hours. The abandoned run keeps its thread
// until the process exits.
static int[] RejectedWithin(Filer filer, TimeSpan budget)
{
    var run = Task.Factory.StartNew(
        () => QualityFilterReplay.Rejected(filer),
        TaskCreationOptions.LongRunning
    );
    return run.Wait(budget) ? run.Result : null;
}

static TimeSpan FilerBudget(ReplayOptions options) =>
    TimeSpan.FromMinutes(double.Parse(options.Get("filer-minutes") ?? "10"));

static HashSet<string> EntryNames(string ciks) =>
    ciks
        ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(cik => $"CIK{long.Parse(cik):D10}.json")
        .ToHashSet();

// Reads every filer of the archive on the given number of workers, largest first, and hands each
// to the action; a filer that cannot be read arrives as null.
static void ForEachFiler(ReplayOptions options, Stopwatch clock, Action<string, Filer> action)
{
    var corpus = options.Required("corpus");
    var only = EntryNames(options.Get("only"));
    var skip = EntryNames(options.Get("skip")) ?? [];
    var entries = CompanyFactsCorpus
        .Entries(corpus)
        .Where(e => only == null || only.Contains(Path.GetFileName(e)))
        .Where(e => !skip.Contains(Path.GetFileName(e)))
        .ToList();
    var workers = int.Parse(options.Get("workers") ?? Environment.ProcessorCount.ToString());
    var next = -1;
    var done = 0;
    var threads = Enumerable
        .Range(0, workers)
        .Select(_ => new Thread(() =>
        {
            using var zip = ZipFile.OpenRead(corpus);
            int i;
            while ((i = Interlocked.Increment(ref next)) < entries.Count)
            {
                Filer filer;
                try
                {
                    filer = CompanyFactsCorpus.Read(zip, entries[i]);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    filer = null;
                }
                action(entries[i], filer);
                var finished = Interlocked.Increment(ref done);
                if (finished % 1000 == 0)
                    Console.Error.WriteLine(
                        $"{finished} of {entries.Count} filers, {clock.Elapsed:hh\\:mm\\:ss}"
                    );
            }
        })
        {
            IsBackground = true,
        })
        .ToList();
    threads.ForEach(t => t.Start());
    threads.ForEach(t => t.Join());
}
