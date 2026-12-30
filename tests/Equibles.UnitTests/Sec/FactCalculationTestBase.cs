using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Made-up companies whose stored figures carry a made-up host's mark where that host calculated them.
/// </summary>
public abstract class FactCalculationTestBase : IDisposable
{
    protected const string Mark = "host:calculated";
    protected const string OtherMark = "host:estimated";

    protected static readonly FactCalculation Calculated = new()
    {
        Note = "The host adds the parts the filing states.",
        CardNote = "Calculated from the filing's parts.",
    };

    protected static readonly FactCalculation Estimated = new()
    {
        Note = "The host estimates it from the filing's text.",
    };

    protected readonly EquiblesFinancialDbContext Db = NewDb();
    protected readonly FinancialConcept Revenue = Concept("Revenues");
    protected readonly FinancialConcept NetIncome = Concept("NetIncomeLoss");

    public void Dispose() => Db.Dispose();

    protected FinancialFactsTools Facts(
        IAnnualFinancialFactsReader annual = null,
        INetIncomeFactsReader netIncome = null,
        IFactCalculationReader calculations = null,
        INotedFigureSource noted = null,
        ILogger<FinancialFactsTools> logger = null,
        bool readsReleases = false
    ) =>
        new(
            new StatementFactRepository(Db),
            new FinancialConceptRepository(Db),
            new EquityIssuerRepository(Db),
            new StockSplitRepository(Db),
            null,
            logger ?? NullLogger<FinancialFactsTools>.Instance,
            new DocumentRepository(Db),
            releaseFigureRepository: readsReleases
                ? new ReleaseStatementFigureRepository(Db)
                : null,
            netIncomeFactsReader: netIncome,
            annualFactsReader: annual,
            factCalculationReader: calculations,
            notedFigureSource: noted
        );

    protected FinancialStatementTools Statements(
        IAnnualFinancialFactsReader annual = null,
        IFactCalculationReader calculations = null,
        bool readsAnchors = false,
        INotedFigureSource noted = null,
        ILogger<FinancialStatementTools> logger = null,
        bool readsReleases = false
    ) =>
        new(
            new StatementFactRepository(Db),
            new FinancialConceptRepository(Db),
            new EquityIssuerRepository(Db),
            new StockSplitRepository(Db),
            null,
            logger ?? NullLogger<FinancialStatementTools>.Instance,
            new DocumentRepository(Db),
            releaseFigureRepository: readsReleases
                ? new ReleaseStatementFigureRepository(Db)
                : null,
            financialConceptAnchorRepository: readsAnchors
                ? new FinancialConceptAnchorRepository(Db)
                : null,
            annualFactsReader: annual,
            factCalculationReader: calculations,
            notedFigureSource: noted
        );

    protected EquityIssuer Issuer(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Company",
            Cik: ticker
        );
        Db.Add(issuer);
        return issuer;
    }

    /// <summary>
    /// 2023 and 2024 of a quarterly filer whose second and third quarters are filed as running totals, so every
    /// quarter but the first is worked out.
    /// </summary>
    protected EquityIssuer QuarterlyCompany(string ticker, params string[] calculated)
    {
        var issuer = Issuer(ticker);
        foreach (var year in new[] { 2023, 2024 })
        foreach (
            var (concept, share) in new[] { (Revenue, 10m), (NetIncome, 1m + (year - 2023) * 0.1m) }
        )
        foreach (
            var (period, end, filed, form, millions) in new[]
            {
                (SecFiscalPeriod.Q1, "03-31", $"{year}-05-08", DocumentType.TenQ, 10m),
                (SecFiscalPeriod.Q2, "06-30", $"{year}-08-08", DocumentType.TenQ, 22m),
                (SecFiscalPeriod.Q3, "09-30", $"{year}-11-07", DocumentType.TenQ, 36m),
                (SecFiscalPeriod.FullYear, "12-31", $"{year + 1}-02-14", DocumentType.TenK, 50m),
            }
        )
            Fact(
                issuer,
                concept,
                millions * share,
                $"{year}-01-01",
                $"{year}-{end}",
                period,
                filed,
                form,
                concept == NetIncome && calculated.Contains($"{year} {period}") ? Mark : null
            );
        return issuer;
    }

    /// <summary>2024 of a company that reports a first half and a year.</summary>
    protected EquityIssuer HalfYearlyCompany(
        string ticker,
        string halfMark = null,
        string yearMark = null
    )
    {
        var issuer = Issuer(ticker);
        foreach (var (concept, share) in new[] { (Revenue, 10m), (NetIncome, 1m) })
        {
            // The report states the half beside the same half a year earlier, which is what makes it a half-year.
            Fact(
                issuer,
                concept,
                40m * share,
                "2023-01-01",
                "2023-06-30",
                SecFiscalPeriod.Q2,
                "2024-08-10",
                DocumentType.SixK
            );
            Fact(
                issuer,
                concept,
                45m * share,
                "2024-01-01",
                "2024-06-30",
                SecFiscalPeriod.Q2,
                "2024-08-10",
                DocumentType.SixK,
                concept == NetIncome ? halfMark : null
            );
            Fact(
                issuer,
                concept,
                100m * share,
                "2024-01-01",
                "2024-12-31",
                SecFiscalPeriod.FullYear,
                "2025-03-20",
                DocumentType.TwentyF,
                concept == NetIncome ? yearMark : null
            );
        }
        return issuer;
    }

    protected FinancialFact Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        string start,
        string end,
        SecFiscalPeriod period,
        string filed,
        DocumentType form,
        string frame = null
    )
    {
        var accession = $"{issuer.Name.Split(' ')[0]}-{filed}";
        var fact = new FinancialFact
        {
            EquityIssuerId = issuer.Id,
            FinancialConcept = concept,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = millions * 1_000_000m,
            FiscalYear = DateOnly.Parse(end).Year,
            FiscalPeriod = period,
            Form = form,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
            Frame = frame,
            DimensionsKey = "",
        };
        Db.Add(fact);
        return fact;
    }

    /// <summary>A readable stored filing the fact is offered from.</summary>
    protected Document Filed(FinancialFact fact)
    {
        var document = new Document
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = fact.EquityIssuerId,
            DocumentType = fact.Form,
            AccessionNumber = fact.AccessionNumber,
            LineCount = 1,
            Content = new Equibles.Media.Data.Models.File
            {
                StorageProvider = StorageProvider.Database,
                Size = 1,
                FileContent = new FileContent { Bytes = [1] },
            },
        };
        Db.Add(document);
        fact.DocumentId = document.Id;
        return document;
    }

    /// <summary>A host that knows its stored figures by the mark it gave them.</summary>
    protected sealed class MarkReader : IFactCalculationReader
    {
        public List<FinancialFact> Asked { get; } = [];

        public FactCalculation Of(FinancialFact fact)
        {
            Asked.Add(fact);
            return fact.Frame switch
            {
                Mark => Calculated,
                OtherMark => Estimated,
                _ => null,
            };
        }
    }

    /// <summary>A host's own annual net income.</summary>
    protected sealed class AnnualHost(Guid issuerId, params AnnualFact[] years)
        : IAnnualFinancialFactsReader
    {
        public Task<AnnualFactsReading> Read(
            EquityIssuer issuer,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                issuer.Id != issuerId
                    ? null
                    : new AnnualFactsReading(
                        new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                        {
                            [AnnualFactsMetric.NetIncome] = years,
                        }
                    )
            );
    }

    protected static AnnualFact Year(int year, decimal millions, DocumentType form = null) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Unit = "USD",
            FiledValue = millions * 1_000_000m,
            FiledDate = new DateOnly(year + 1, 2, 14),
            SplitKind = FactSplitKind.None,
            Form = form,
            AccessionNumber = form == null ? null : $"host-{year}",
        };

    /// <summary>A host's own net income, by quarter and year.</summary>
    protected sealed class NetIncomeHost(NetIncomeReading reading) : INetIncomeFactsReader
    {
        public Task<NetIncomeReading> Read(
            EquityIssuer issuer,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                reading.Facts.Any(fact => fact.EquityIssuerId == issuer.Id) ? reading : null
            );
    }

    protected static readonly Guid HostConceptId = Guid.NewGuid();

    protected static readonly IReadOnlyDictionary<
        Guid,
        FinancialConceptAliases.ConceptRef
    > HostConcepts = new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
    {
        [HostConceptId] = new(FactTaxonomy.IfrsFull, "ProfitLossAttributableToOwnersOfParent"),
    };

    /// <summary>A figure a host states for 2024; without a form it names no filing.</summary>
    protected static FinancialFact HostFact(
        EquityIssuer issuer,
        SecFiscalPeriod period,
        decimal millions,
        DocumentType form
    )
    {
        var start =
            period == SecFiscalPeriod.FullYear
                ? new DateOnly(2024, 1, 1)
                : new DateOnly(2024, 3 * ((int)period - 1) + 1, 1);
        var end =
            period == SecFiscalPeriod.FullYear
                ? new DateOnly(2024, 12, 31)
                : start.AddMonths(3).AddDays(-1);
        return new FinancialFact
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = HostConceptId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = millions * 1_000_000m,
            FiscalYear = 2024,
            FiscalPeriod = period,
            Form = form,
            FiledDate = end.AddDays(45),
            AccessionNumber = form == null ? null : $"host-{period}",
            DimensionsKey = "",
        };
    }

    protected static FinancialConcept Concept(
        string tag,
        FactTaxonomy taxonomy = FactTaxonomy.UsGaap
    ) =>
        new()
        {
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };

    private sealed class AnchorModule : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) =>
            builder.Entity<FinancialConceptAnchor>();
    }

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new AnchorModule(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}
