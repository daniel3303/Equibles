using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// One ESEF report as the calculation rules read it: its calculation blocks, its company lines as it anchors them and
/// its values per fiscal year, written as in the recorded fixtures (<c>ifrs:Tag</c> for an IFRS concept, any other
/// prefix for the company's own). Values are in <see cref="Scale"/> units, newest year first.
/// </summary>
internal sealed class CalculationReport
{
    private readonly Dictionary<string, Guid> _ids = [];
    private readonly Dictionary<Guid, string> _ifrsTags = [];
    private readonly List<(
        string Role,
        string Parent,
        (string Child, decimal Weight)[] Children
    )> _blocks = [];
    private readonly List<ReportedDepreciationParts.Line> _lines = [];
    private readonly List<ReportedDepreciationParts.Line> _statementLines = [];
    private readonly List<ReportedParts.AnchoredLine> _debtLines = [];
    private readonly List<FinancialFact> _facts = [];
    private readonly HashSet<Guid> _stating = [];
    private readonly decimal _scale;
    private readonly string _unit;
    private readonly string _filed;
    private readonly int[] _years;
    private readonly (int Month, int Day)? _balanceDate;

    public CalculationReport(
        Guid documentId,
        string accession,
        string filed,
        string unit,
        decimal scale,
        Guid? issuerId = null,
        int[] years = null,
        (int Month, int Day)? balanceDate = null
    )
    {
        DocumentId = documentId;
        Accession = accession;
        IssuerId = issuerId ?? Guid.NewGuid();
        _filed = filed;
        _unit = unit;
        _scale = scale;
        _years = years ?? [2025, 2024];
        _balanceDate = balanceDate;
    }

    public Guid DocumentId { get; }
    public string Accession { get; }
    public Guid IssuerId { get; }

    public IReadOnlyDictionary<Guid, string> IfrsTags => _ifrsTags;
    public IReadOnlySet<Guid> Stating => _stating;
    public IReadOnlyList<FinancialFact> Facts => _facts;
    public IReadOnlyList<ReportedDepreciationParts.Line> Lines => _lines;
    public IReadOnlyList<ReportedParts.AnchoredLine> DebtLines => _debtLines;

    public IReadOnlyList<CalculationBlock> Blocks =>
        [
            .. _blocks.Select(block => new CalculationBlock(
                DocumentId,
                block.Role,
                Id(block.Parent),
                [
                    .. block.Children.Select(child => new CalculationBlock.Child(
                        Id(child.Child),
                        child.Weight
                    )),
                ]
            )),
        ];

    public Guid Id(string name)
    {
        if (_ids.TryGetValue(name, out var id))
            return id;
        id = Guid.NewGuid();
        _ids[name] = id;
        if (name.StartsWith("ifrs:", StringComparison.Ordinal))
        {
            var tag = name["ifrs:".Length..];
            _ifrsTags[id] = tag;
            if (IsStatingTag(tag))
                _stating.Add(id);
        }
        return id;
    }

    private static bool IsStatingTag(string tag)
    {
        FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var family);
        return family
            .Concat(DepreciationTotal.ImpairmentPartRefs)
            .Any(r => r.Taxonomy == FactTaxonomy.IfrsFull && r.Tag == tag);
    }

    /// <summary>
    /// Names every concept <paramref name="earlier"/> names with the same ID, as one company's reports share its IFRS and
    /// own tags; call it before naming any concept.
    /// </summary>
    public CalculationReport SharingConcepts(CalculationReport earlier)
    {
        foreach (var (name, id) in earlier._ids)
            _ids[name] = id;
        foreach (var (id, tag) in earlier._ifrsTags)
            _ifrsTags[id] = tag;
        _stating.UnionWith(earlier._stating);
        return this;
    }

    public CalculationReport Block(string role, string parent, params (string, decimal)[] children)
    {
        _blocks.Add((role, parent, children));
        return this;
    }

    /// <summary>A company line with the IFRS concepts it is under and over.</summary>
    public CalculationReport Company(
        string name,
        string label,
        string[] under = null,
        string[] over = null
    )
    {
        var full = name + " " + label;
        _lines.Add(
            new ReportedDepreciationParts.Line(
                DocumentId,
                Id(name),
                full,
                (under ?? []).ToHashSet(),
                (over ?? []).ToHashSet()
            )
        );
        _debtLines.Add(
            new ReportedParts.AnchoredLine(
                DocumentId,
                full,
                (under ?? []).ToHashSet(),
                (over ?? []).ToHashSet(),
                Id(name)
            )
        );
        return this;
    }

    /// <summary>A company line the report anchors outside its blocks, such as an impairment note line.</summary>
    public CalculationReport StatementLine(string name, string label, string[] under)
    {
        _statementLines.Add(
            new ReportedDepreciationParts.Line(
                DocumentId,
                Id(name),
                name + " " + label,
                under.ToHashSet(),
                new HashSet<string>()
            )
        );
        return this;
    }

    /// <summary>The values of one concept, one per fiscal year newest first; null states none.</summary>
    public CalculationReport V(string name, params decimal?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is { } value)
                _facts.Add(Fact(Id(name), _years[i], value));
        }
        return this;
    }

    private FinancialFact Fact(Guid conceptId, int year, decimal value)
    {
        var instant = _balanceDate is not null;
        var end = instant
            ? new DateOnly(year, _balanceDate.Value.Month, _balanceDate.Value.Day)
            : new DateOnly(year, 12, 31);
        return new FinancialFact
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = IssuerId,
            DocumentId = DocumentId,
            FinancialConceptId = conceptId,
            Unit = _unit,
            PeriodType = instant ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = instant ? end : new DateOnly(year, 1, 1),
            PeriodEnd = end,
            Value = value * _scale,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.EsefAnnualReport,
            FiledDate = DateOnly.Parse(_filed),
            AccessionNumber = Accession,
            DimensionsKey = "",
        };
    }

    public List<FinancialFact> DepreciationSums(params CalculationReport[] others)
    {
        var all = new[] { this }.Concat(others).ToList();
        return CalculatedDepreciationParts.Sums(
            [.. all.SelectMany(report => report.Blocks)],
            all.SelectMany(report => report.IfrsTags).DistinctBy(pair => pair.Key).ToDictionary(),
            [.. all.SelectMany(report => report.Lines)],
            [.. all.SelectMany(report => report.Facts)],
            all.SelectMany(report => report.Stating).ToHashSet(),
            [.. all.SelectMany(report => report._statementLines)]
        );
    }

    public List<FinancialFact> DebtSums(AnchoredStandIn debt)
    {
        FinancialConceptAliases.TryResolve(debt.Alias, out var family);
        return debt.Parts.CalculatedSums(
            _facts,
            _ifrsTags,
            new HashSet<Guid> { DocumentId },
            Blocks,
            _debtLines,
            [.. family.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag)],
            debt.ConceptId
        );
    }
}
