using System.Collections.Concurrent;
using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// The shadow run of <see cref="ShareCountScale"/>: every verdict the filings supported on the archive's share counts, for
/// the days it held, and whether the count is the line's latest period, which is the one a page shows first.
/// </summary>
public sealed class ShareCountReplay
{
    private static readonly string Header = string.Join(
        '\t',
        "cik",
        "name",
        "family",
        "outcome",
        "reason",
        "latest",
        "tag",
        "start",
        "end",
        "accession",
        "form",
        "filed",
        "value",
        "factor",
        "proven",
        "known_from",
        "known_until",
        "guard",
        "proofs",
        "guard_figures",
        "for_filed",
        "close",
        "chosen_from",
        "adding_up"
    );

    private static readonly HashSet<string> TagsRead =
    [
        .. ShareCountScale.UsGaapTagsRead.Select(tag => $"us-gaap:{tag}"),
        $"dei:{ShareCountScale.CoverCount}",
    ];

    private readonly ILookup<long, ShareCountSplit> _splits;
    private readonly ILookup<long, ShareCountFiling> _filings;
    private readonly Dictionary<(long Cik, DateOnly Start, DateOnly End), decimal> _closes;
    private readonly ConcurrentBag<Row> _rows = [];
    private readonly ConcurrentBag<(ShareCountFamily Family, long Cik)> _judged = [];
    private int _counts;

    private sealed record Row(
        long Cik,
        string Name,
        string Form,
        bool Latest,
        ShareCountScaleVerdict Verdict
    );

    public ShareCountReplay(string splitsPath, string closesPath, string filingsPath)
    {
        _splits = Lines(splitsPath)
            .ToLookup(
                cells => long.Parse(cells[0]),
                cells => new ShareCountSplit(Day(cells[1]), Number(cells[2]), cells[3] == "1")
            );
        _filings = Lines(filingsPath)
            .ToLookup(
                cells => long.Parse(cells[0]),
                cells => new ShareCountFiling(
                    cells[1],
                    Day(cells[2]),
                    cells[3] == "1",
                    cells[4] == "1"
                )
            );
        _closes = Lines(closesPath)
            .ToDictionary(
                cells => (long.Parse(cells[0]), Day(cells[1]), Day(cells[2])),
                cells => Number(cells[3])
            );
    }

    public void Add(Filer filer)
    {
        var read = filer
            .Facts.Where(fact =>
                fact.DimensionsKey == string.Empty
                && TagsRead.Contains(filer.ConceptNames[fact.FinancialConceptId])
            )
            .ToList();
        var forms = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in read)
            forms[fact.AccessionNumber] = fact.Form.DisplayName;
        Add(
            new FilerCounts(
                filer.Cik,
                filer.Name,
                read.Select(fact => Figure(fact, filer)).ToList(),
                forms
            )
        );
    }

    public void Add(FilerCounts filer)
    {
        var figures = filer.Figures;
        foreach (var family in Enum.GetValues<ShareCountFamily>())
        {
            var counts = figures.Count(figure =>
                ShareCountScale.CountTags(family).Contains(figure.Tag)
            );
            if (counts == 0)
                continue;
            Interlocked.Add(ref _counts, counts);
            _judged.Add((family, filer.Cik));
        }
        var verdicts = ShareCountScale.Judge(
            new ShareCountEvidence(
                figures,
                _splits[filer.Cik].ToList(),
                _filings[filer.Cik].ToList(),
                (start, end) =>
                    _closes.TryGetValue((filer.Cik, start, end), out var close) ? close : null
            )
        );
        foreach (var verdict in verdicts)
        {
            var latest = figures
                .Where(figure => figure.Tag == verdict.Count.Tag)
                .Max(figure => figure.End);
            _rows.Add(
                new Row(
                    filer.Cik,
                    filer.Name,
                    filer.Forms[verdict.Count.Accession],
                    verdict.Count.End == latest,
                    verdict
                )
            );
        }
    }

    private static ShareCountFigure Figure(FinancialFact fact, Filer filer) =>
        new(
            filer.ConceptNames[fact.FinancialConceptId].Split(':')[1],
            fact.Unit,
            fact.PeriodType,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.Value,
            fact.Decimals,
            fact.AccessionNumber,
            fact.FiledDate,
            IsAmendment: SecForms.Find(fact.Form)?.AmendmentOf != null
        );

    public IEnumerable<string> Rows() =>
        _rows
            .OrderBy(row => row.Verdict.Family)
            .ThenBy(row => row.Cik)
            .ThenBy(row => row.Verdict.Count.Tag, StringComparer.Ordinal)
            .ThenBy(row => row.Verdict.Count.End)
            .ThenBy(row => row.Verdict.Count.Start)
            .ThenBy(row => row.Verdict.Count.Accession, StringComparer.Ordinal)
            .ThenBy(row => row.Verdict.KnownFrom)
            .Select(row =>
                string.Join(
                    '\t',
                    row.Cik,
                    row.Name,
                    row.Verdict.Family,
                    row.Verdict.Outcome,
                    row.Verdict.Reason,
                    row.Latest ? "latest" : "",
                    row.Verdict.Count.Tag,
                    Day(row.Verdict.Count.Start),
                    Day(row.Verdict.Count.End),
                    row.Verdict.Count.Accession,
                    row.Form,
                    Day(row.Verdict.Count.Filed),
                    row.Verdict.Count.Value,
                    row.Verdict.Factor,
                    row.Verdict.Proven,
                    Day(row.Verdict.KnownFrom),
                    row.Verdict.KnownUntil is { } until ? Day(until) : "",
                    row.Verdict.Guard.Says,
                    string.Join(" | ", row.Verdict.Proofs.Select(Describe)),
                    string.Join(", ", row.Verdict.Guard.Figures.Select(Describe)),
                    string.Join(", ", row.Verdict.ForFiled.Select(Describe)),
                    row.Verdict.Guard.Close,
                    row.Verdict.Guard.ChosenFrom.Count,
                    string.Join(", ", row.Verdict.AddingUp.Select(Describe))
                )
            )
            .Prepend(Header);

    private static string Describe(ShareCountScaleProof proof) =>
        $"{proof.Kind} " + string.Join(", ", proof.Figures.Select(Describe));

    private static string Describe(ShareCountFigure figure) =>
        $"{figure.Tag} {Day(figure.Start)}/{Day(figure.End)} = {figure.Value} dec {figure.Decimals} ({figure.Accession} {Day(figure.Filed)})";

    public string Summary()
    {
        var lines = new List<string>
        {
            $"{_counts} share counts read at {_judged.Select(item => item.Cik).Distinct().Count()} filers.",
            $"{_rows.Count(row => !row.Verdict.Stands)} more verdicts held once and later filings changed them.",
            "family\toutcome\treason\tcounts\tfilers\tfilings\tlatest counts",
        };
        lines.AddRange(
            _rows
                .Where(row => row.Verdict.Stands)
                .GroupBy(row => (row.Verdict.Family, row.Verdict.Outcome, row.Verdict.Reason))
                .OrderBy(group => group.Key)
                .Select(group =>
                    string.Join(
                        '\t',
                        group.Key.Family,
                        group.Key.Outcome,
                        group.Key.Reason,
                        group.Count(),
                        group.Select(row => row.Cik).Distinct().Count(),
                        group.Select(row => row.Verdict.Count.Accession).Distinct().Count(),
                        group.Count(row => row.Latest)
                    )
                )
        );
        return string.Join(Environment.NewLine, lines);
    }

    private static IEnumerable<string[]> Lines(string path) =>
        path == null ? [] : File.ReadLines(path).Skip(1).Select(line => line.Split(','));

    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Day(DateOnly value) =>
        value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal Number(string value) =>
        decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
}
