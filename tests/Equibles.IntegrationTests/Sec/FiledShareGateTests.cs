using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The share figures of SEC filings through complete imports and fills: what is stored, what the ledger keeps as filed,
/// and that neither depends on the order the filings arrive in.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FiledShareGateTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Count = nameof(FiledShareRule.CorrectedShareCount);
    private const string Negated = nameof(FiledShareRule.CorrectedLossPerShare);
    private const string Withheld = nameof(FiledShareRule.UnprovenLossPerShare);

    private const string Shares = "AdjustedWeightedAverageShares";
    private const string Eps = "DilutedEarningsLossPerShare";
    private const string Profit = "ProfitLossAttributableToOwnersOfParent";

    private const string UsProfit = "NetIncomeLoss";
    private const string UsDilutedEps = "EarningsPerShareDiluted";

    private static readonly string[] UsEps =
    [
        "EarningsPerShareBasic",
        UsDilutedEps,
        "EarningsPerShareBasicAndDiluted",
    ];

    private static readonly string[] UsCounts =
    [
        "WeightedAverageNumberOfSharesOutstandingBasic",
        "WeightedAverageNumberOfDilutedSharesOutstanding",
        "WeightedAverageNumberOfShareOutstandingBasicAndDiluted",
    ];

    private const string First = "0000000001-24-000001";
    private const string Second = "0000000001-25-000001";

    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Import_RoyalBankOfCanada_StoresTheCountAtItsSizeAndKeepsTheFiledOne()
    {
        var issuer = await SeedIssuer("RY", "0001000275");

        await Import(issuer, Recorded("companyfacts-royal-bank-of-canada-share-figures.json"));

        var year = new DateOnly(2018, 10, 31);
        const string report = "0001193125-18-335763";
        var refusal = (await Ledger(issuer))
            .Should()
            .ContainSingle(row => row.AccessionNumber == report)
            .Subject;
        refusal.Value.Should().Be(1_450_485m);
        refusal.Rule.Should().Be(Count);
        refusal.EvaluatorVersion.Should().Be(FiledShareFigures.Version);
        using var evidence = JsonDocument.Parse(refusal.Evidence);
        evidence.RootElement.GetProperty("corrected").GetDecimal().Should().Be(1_450_485_000m);
        evidence
            .RootElement.GetProperty("against")
            .GetProperty("shares")
            .GetProperty("accession")
            .GetString()
            .Should()
            .NotBe(report);
        (await Stored(issuer))
            .Should()
            .Contain(new Figure(refusal.FinancialConcept.Tag, year, report, 1_450_485_000m));
    }

    [Fact]
    public async Task Import_Tmc_StoresEveryLossPerShareNegative()
    {
        var issuer = await SeedIssuer("TMC", "0001798562");

        await Import(issuer, Recorded("companyfacts-tmc-share-figures.json"));

        var earnings = (await Stored(issuer)).Where(figure => figure.Tag == UsDilutedEps);
        earnings.Should().HaveCount(11).And.OnlyContain(figure => figure.Value < 0);
        (await Ledger(issuer))
            .Should()
            .HaveCount(11)
            .And.OnlyContain(row => row.Rule == Negated && row.Value > 0);
    }

    // What every issuer looks like the day the rule ships: as filed, with nothing new to import.
    [Fact]
    public async Task Import_FiguresStoredBeforeTheRule_CorrectsThemWithoutAReplay()
    {
        var issuer = await SeedIssuer("OLD", "0000000001");
        var filings = Filings(
            Year(First, 2023, 100, 2m, 50_000),
            Year(Second, 2024, 110, 2.2m, 50_000_000)
        );
        await Import(issuer, filings);
        await using (var context = fixture.CreateDbContext())
        {
            await context.Set<FinancialFactRefusal>().ExecuteDeleteAsync();
            await context
                .Set<FinancialFact>()
                .Where(fact => fact.Value == 50_000_000m && fact.AccessionNumber == First)
                .ExecuteUpdateAsync(set => set.SetProperty(fact => fact.Value, 50_000m));
        }

        await Import(issuer, filings);

        (await Stored(issuer))
            .Should()
            .Contain(new Figure(Shares, YearEnd(2023), First, 50_000_000m));
        (await Refusals(issuer)).Should().Equal((First, 50_000m, Count));
    }

    [Fact]
    public async Task Import_Repeated_WritesNothing()
    {
        var issuer = await SeedIssuer("SAME", "0000000001");
        var filings = Filings(
            Year(First, 2023, 100, 2m, 50_000),
            Year(Second, 2024, -110, 2.2m, 50_000_000)
        );
        await Import(issuer, filings);
        var ledger = (await Ledger(issuer)).Select(row => (row.Id, row.RefusedAt)).ToList();

        await Import(issuer, filings);
        await ForceReplay(issuer);
        await Import(issuer, filings);

        ledger.Should().HaveCount(2);
        (await Ledger(issuer)).Select(row => (row.Id, row.RefusedAt)).Should().Equal(ledger);
    }

    // The second filing confirms the count; a third then states the filed one, and the proof is gone.
    [Fact]
    public async Task Import_ALaterFilingThatRemovesTheProof_RestoresTheFiledCount()
    {
        var issuer = await SeedIssuer("LIFT", "0000000001");
        var before = new[]
        {
            Year(First, 2023, 100, 2m, 50_000),
            Year(Second, 2024, 110, 2.2m, 50_000_000),
        };
        await Import(issuer, Filings(before));
        (await Refusals(issuer)).Should().Equal((First, 50_000m, Count));

        var later = Year("0000000001-26-000001", 2023, 0.1m, 2m, 50_000);
        await Import(issuer, Filings([.. before, later]));

        (await Refusals(issuer)).Should().BeEmpty();
        (await Stored(issuer)).Should().Contain(new Figure(Shares, YearEnd(2023), First, 50_000m));
    }

    [Fact]
    public async Task Import_AWithheldFigureLaterEvidenceSettles_IsStoredAgain()
    {
        var issuer = await SeedIssuer("BACK", "0000000001");
        var loss = Year(First, 2023, -100, 0.6m, 50_000_000, "20-F");
        await Import(issuer, Filings(loss));
        (await Stored(issuer)).Should().NotContain(figure => figure.Tag == Eps);
        (await Refusals(issuer)).Should().Equal((First, 0.6m, Withheld));

        // Its next report proves that it tags each owners' profit as a loss.
        List<Stated> proof =
        [
            .. Year(Second, 2024, -110, 2.2m, 50_000_000, "20-F"),
            new("ProfitLoss", 2024, Second, 115_000_000m, "20-F"),
            new(
                "ProfitLossAttributableToNoncontrollingInterests",
                2024,
                Second,
                5_000_000m,
                "20-F"
            ),
        ];
        await Fill(issuer, proof);

        (await Refusals(issuer)).Should().BeEmpty();
        (await Stored(issuer)).Should().Contain(new Figure(Eps, YearEnd(2023), First, 0.6m));
    }

    // Withheld beside a count nothing proves yet. Once a later filing proves the count, the loss adds up.
    [Fact]
    public async Task Fill_ThatProvesAWithheldFigure_StoresItCorrected()
    {
        var issuer = await SeedIssuer("PROV", "0000000001");
        var imported = Filings(Year(First, 2023, -100, 2m, 50_000));
        await Import(issuer, imported);
        (await Refusals(issuer)).Should().Equal((First, 2m, Withheld));

        await Fill(issuer, Year(Second, 2024, -110, -2.2m, 50_000_000, "6-K"));

        await Verify();
        await Import(issuer, imported);
        await Verify();

        async Task Verify()
        {
            (await Stored(issuer))
                .Should()
                .Contain([
                    new Figure(Eps, YearEnd(2023), First, -2m),
                    new Figure(Shares, YearEnd(2023), First, 50_000_000m),
                ]);
            (await Refusals(issuer))
                .Should()
                .BeEquivalentTo([(First, 2m, Negated), (First, 50_000m, Count)]);
        }
    }

    // A fill never replaces what Company Facts states, and a withheld figure is still what it states.
    [Fact]
    public async Task Fill_OfAFigureTheImportWithheld_LeavesTheImportedOneInTheLedger()
    {
        var issuer = await SeedIssuer("KEEP", "0000000001");
        await Import(issuer, Filings(Year(First, 2023, -100, 0.6m, 50_000_000, "20-F")));

        await Fill(issuer, [new Stated(Eps, 2023, First, 2m, "20-F")]);

        (await Refusals(issuer)).Should().Equal((First, 0.6m, Withheld));
        (await Ledger(issuer))
            .Should()
            .OnlyContain(row => row.Source == FinancialFactSource.CompanyFacts);
        (await Stored(issuer)).Should().NotContain(figure => figure.Tag == Eps);
    }

    // Printed as 0.050, which is not 0.054. The stored fact is gone, so the ledger alone remembers the third decimal.
    [Fact]
    public async Task Import_AfterAFigureWasWithheldAtItsReportedPrecision_KeepsItWithheld()
    {
        var issuer = await SeedIssuer("PREC", "0000000001");
        var loss = Year(First, 2023, -5.4m, 0.05m, 100_000_000, "6-K");
        await Fill(issuer, [loss[0], loss[1] with { Decimals = 3 }, loss[2]]);
        (await Refusals(issuer)).Should().Equal((First, 0.05m, Withheld));

        await Import(issuer, Filings(Year(Second, 2024, 100, 1m, 100_000_000)));

        (await Refusals(issuer)).Should().Equal((First, 0.05m, Withheld));
        (await Stored(issuer))
            .Should()
            .NotContain(figure => figure.Tag == Eps && figure.Accession == First);
    }

    // During a rollout a worker without the rule reads a new filing and writes every figure as filed again, the withheld
    // one included, then records the visit. The next regular check finds nothing new to import and must undo it.
    [Fact]
    public async Task Import_AfterAnOlderWorkerWroteTheFiguresAsFiled_CorrectsThemAgain()
    {
        var issuer = await SeedIssuer("ROLL", "0000000001");
        const string third = "0000000001-26-000001";
        Stated[] before =
        [
            .. Year(First, 2023, 100, 2m, 50_000),
            .. Year(Second, 2024, -110, 0.6m, 50_000_000),
        ];
        // What proves the count of 2023 is in the filing the older worker reads.
        var witness = Year("0000000001-24-000002", 2023, 100, 2m, 50_000_000);
        await Import(issuer, Filings(before, witness));
        var ledger = await Refusals(issuer);
        ledger.Should().BeEquivalentTo([(First, 50_000m, Count), (Second, 0.6m, Withheld)]);

        var latest = Year(third, 2025, 120, 2.4m, 50_000_000);
        await ImportWithoutTheRule(issuer, [.. before, .. witness, .. latest]);
        (await Stored(issuer))
            .Should()
            .Contain([
                new Figure(Shares, YearEnd(2023), First, 50_000m),
                new Figure(Eps, YearEnd(2024), Second, 0.6m),
            ]);

        await Import(issuer, Filings(before, witness, latest));

        (await Refusals(issuer)).Should().BeEquivalentTo(ledger);
        var stored = await Stored(issuer);
        stored.Should().Contain(new Figure(Shares, YearEnd(2023), First, 50_000_000m));
        stored.Should().NotContain(figure => figure.Tag == Eps && figure.Accession == Second);
        stored.Should().Contain(new Figure(Eps, YearEnd(2025), third, 2.4m));
    }

    // The last release's import, from the upsert on: every stated value over the stored one, without a precision, and the
    // visit recorded under the importer version both releases share.
    private async Task ImportWithoutTheRule(EquityIssuer issuer, Stated[] facts)
    {
        await using var context = fixture.CreateDbContext();
        var concepts = await context
            .Set<FinancialConcept>()
            .ToDictionaryAsync(concept => concept.Tag, concept => concept.Id);
        var rows = await context
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == issuer.Id)
            .ToListAsync();
        foreach (var fact in facts)
        {
            var row = rows.Find(row =>
                row.FinancialConceptId == concepts[fact.Tag]
                && row.AccessionNumber == fact.Accession
                && row.PeriodEnd == YearEnd(fact.Year)
            );
            if (row == null)
            {
                row = new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concepts[fact.Tag],
                    Unit = fact.Unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(fact.Year, 1, 1),
                    PeriodEnd = YearEnd(fact.Year),
                    FiscalYear = fact.Year,
                    Form = DocumentType.FromDisplayName(fact.Form),
                    FiledDate = fact.Filed,
                    AccessionNumber = fact.Accession,
                };
                context.Add(row);
            }
            row.Value = fact.Value;
            row.Decimals = null;
        }
        var status = await context
            .Set<FinancialFactsSyncStatus>()
            .SingleAsync(row => row.EquityIssuerId == issuer.Id);
        status.LastFiledDateSeen = facts.Max(fact => fact.Filed);
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ImportAndFill_InEitherOrder_StoreTheSame()
    {
        var imported = Filings(Year(First, 2023, 100, 2m, 50_000));
        var filled = Year(Second, 2024, 110, 2.2m, 50_000_000, "6-K");

        var importFirst = await SeedIssuer("FRST", "0000000001");
        await Import(importFirst, imported);
        await Fill(importFirst, filled);
        var fillFirst = await SeedIssuer("SCND", "0000000002");
        await Fill(fillFirst, filled);
        await Import(fillFirst, imported);

        (await Refusals(importFirst)).Should().Equal((First, 50_000m, Count));
        (await Refusals(fillFirst)).Should().Equal(await Refusals(importFirst));
        (await Stored(fillFirst)).Should().BeEquivalentTo(await Stored(importFirst));
        (await Stored(importFirst))
            .Should()
            .Contain(new Figure(Shares, YearEnd(2023), First, 50_000_000m));
    }

    // Company Facts stops stating a withheld figure: nothing is left to restore.
    [Fact]
    public async Task Import_AWithheldFigureNoLongerStated_LeavesTheLedger()
    {
        var issuer = await SeedIssuer("GONE", "0000000001");
        var loss = Year(First, 2023, -100, 0.6m, 50_000_000);
        await Import(issuer, Filings(loss));
        await ForceReplay(issuer);

        await Import(issuer, Filings([.. loss.Where(fact => fact.Tag != Eps)]));

        (await Refusals(issuer)).Should().BeEmpty();
        (await Stored(issuer)).Should().NotContain(figure => figure.Tag == Eps);
    }

    // An archived report may prove another filing wrong, but reading it changes only its own rows; the issuer's next
    // visit does the rest.
    [Fact]
    public async Task Fill_OfAnArchivedReport_ChangesNoOtherReportsRows()
    {
        var issuer = await SeedIssuer("ARCH", "0000000001");
        var filings = Filings(Year(Second, 2024, 110, 2.2m, 50_000));
        await Import(issuer, filings);

        await Fill(issuer, Year(First, 2023, -100, 2m, 50_000_000), archived: Guid.NewGuid());

        (await Refusals(issuer)).Should().Equal((First, 2m, Negated));
        (await Stored(issuer)).Should().Contain(new Figure(Shares, YearEnd(2024), Second, 50_000m));

        await Import(issuer, filings);

        (await Refusals(issuer))
            .Should()
            .BeEquivalentTo([(First, 2m, Negated), (Second, 50_000m, Count)]);
        (await Stored(issuer))
            .Should()
            .Contain(new Figure(Shares, YearEnd(2024), Second, 50_000_000m));
    }

    // The US filing of 2023 counts its shares in thousands and the next one proves it. Neither are the counts corrected
    // for that, nor is the loss per share negated on what they would be, in any lane and however often it is read.
    [Theory]
    [InlineData("import")]
    [InlineData("fill")]
    [InlineData("archived")]
    public async Task UsWeightedCounts_StayAsFiledAndProveNoSign_HoweverOftenTheyAreRead(
        string lane
    )
    {
        var issuer = await SeedIssuer("USGP", "0000000001");
        var off = UsYear(First, -100, 2m, 50_000);
        // Its own count proves the sign of this one, whatever the other filing tags.
        var proven = UsYear(Second, -110, 2.2m, 50_000_000);

        await Read();
        var counts = await Counts();
        var ledger = (await Ledger(issuer)).Select(row => (row.Id, row.RefusedAt)).ToList();
        counts
            .Select(fact => (fact.Accession, fact.Value))
            .Should()
            .BeEquivalentTo([
                .. Enumerable.Repeat((First, 50_000m), 3),
                .. Enumerable.Repeat((Second, 50_000_000m), 3),
            ]);
        (await Refusals(issuer))
            .Should()
            .BeEquivalentTo([
                .. Enumerable.Repeat((First, 2m, Withheld), 3),
                .. Enumerable.Repeat((Second, 2.2m, Negated), 3),
            ]);
        (await Stored(issuer))
            .Where(figure => UsEps.Contains(figure.Tag))
            .Select(figure => (figure.Accession, figure.Value))
            .Should()
            .Equal(Enumerable.Repeat((Second, -2.2m), 3));

        await Read();
        await ForceReplay(issuer);
        await Read();

        (await Counts()).Should().Equal(counts);
        (await Ledger(issuer)).Select(row => (row.Id, row.RefusedAt)).Should().Equal(ledger);

        async Task Read()
        {
            if (lane == "import")
            {
                await Import(issuer, Filings(off, proven));
                return;
            }
            await Import(issuer, Filings(proven));
            await Fill(
                issuer,
                [.. off.Select(fact => fact with { Form = "6-K" })],
                lane == "archived" ? Guid.NewGuid() : null
            );
        }

        async Task<List<(Guid Id, string Accession, decimal Value, int? Decimals)>> Counts()
        {
            await using var verify = fixture.CreateDbContext();
            return (
                await verify
                    .Set<FinancialFact>()
                    .Where(fact =>
                        fact.EquityIssuerId == issuer.Id
                        && UsCounts.Contains(fact.FinancialConcept.Tag)
                    )
                    .OrderBy(fact => fact.Id)
                    .ToListAsync()
            )
                .Select(fact => (fact.Id, fact.AccessionNumber, fact.Value, fact.Decimals))
                .ToList();
        }
    }

    // Not even a ledger row of this gate's own rule makes it touch a US count: neither the row nor the fact beside it.
    [Fact]
    public async Task ALedgerRowOfAUsWeightedCount_IsNeitherReadNorLiftedNorGivenAPrecision()
    {
        var issuer = await SeedIssuer("USLG", "0000000001");
        var filings = Filings(
            UsYear(First, 100, 2m, 50_000),
            UsYear(Second, 110, 2.2m, 50_000_000)
        );
        await Import(issuer, filings);
        Guid rowId;
        await using (var seed = fixture.CreateDbContext())
        {
            var count = await seed.Set<FinancialFact>()
                .FirstAsync(fact =>
                    fact.FinancialConcept.Tag == UsCounts[0] && fact.AccessionNumber == First
                );
            var row = new FinancialFactRefusal
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = count.FinancialConceptId,
                Unit = count.Unit,
                PeriodType = count.PeriodType,
                PeriodStart = count.PeriodStart,
                PeriodEnd = count.PeriodEnd,
                Value = 50m,
                Form = count.Form,
                FiledDate = count.FiledDate,
                AccessionNumber = First,
                Rule = Count,
                Evidence = """{"corrected":50000}""",
                RefusedAt = DateTime.UtcNow,
            };
            seed.Add(row);
            await seed.SaveChangesAsync();
            rowId = row.Id;
        }

        var gate = new FiledShareGate(ScopeFactory(), NullLogger<FiledShareGate>.Instance);
        var start = new DateOnly(2023, 1, 1);
        var slot = (FactTaxonomy.UsGaap, UsCounts[0], "shares", start, YearEnd(2023));
        var reported = new[] { slot }.ToDictionary(key => key, _ => (50m, (int?)0));
        await gate.TakePrecision(issuer.Id, First, reported, CancellationToken.None);
        await Import(issuer, filings);
        await ForceReplay(issuer);
        await Import(issuer, filings);

        var left = (await Ledger(issuer)).Should().ContainSingle().Subject;
        left.Id.Should().Be(rowId);
        left.Evidence.Should().NotContain("decimals");
        (await Stored(issuer))
            .Should()
            .Contain(new Figure(UsCounts[0], YearEnd(2023), First, 50_000m));
    }

    private sealed record Stated(
        string Tag,
        int Year,
        string Accession,
        decimal Value,
        string Form = "20-F",
        int? Decimals = null
    )
    {
        public bool IsUs => Tag is UsProfit || UsEps.Contains(Tag) || UsCounts.Contains(Tag);

        public string Unit =>
            Tag == Eps || UsEps.Contains(Tag) ? "USD/shares"
            : Tag == Shares || UsCounts.Contains(Tag) ? "shares"
            : "USD";

        public DateOnly Filed => new(2000 + int.Parse(Accession[11..13]), 3, 1);
    }

    private sealed record Figure(string Tag, DateOnly End, string Accession, decimal Value);

    private static DateOnly YearEnd(int year) => new(year, 12, 31);

    private static Stated[] Year(
        string accession,
        int year,
        decimal millions,
        decimal eps,
        decimal shares,
        string form = "20-F"
    ) =>
        [
            new(Profit, year, accession, millions * 1_000_000m, form),
            new(Eps, year, accession, eps, form),
            new(Shares, year, accession, shares, form),
        ];

    // The same year in US GAAP, with every weighted count beside the earnings per share of its own line.
    private static Stated[] UsYear(
        string accession,
        decimal millions,
        decimal eps,
        decimal shares,
        string form = "10-K"
    )
    {
        var year = 2000 + int.Parse(accession[11..13]) - 1;
        return
        [
            new(UsProfit, year, accession, millions * 1_000_000m, form),
            .. UsEps.Select(tag => new Stated(tag, year, accession, eps, form, 2)),
            .. UsCounts.Select(tag => new Stated(tag, year, accession, shares, form, 0)),
        ];
    }

    private static CompanyFactsResponse Filings(params Stated[][] filings) =>
        new()
        {
            Facts = filings
                .SelectMany(filing => filing)
                .GroupBy(fact => fact.IsUs ? "us-gaap" : "ifrs-full")
                .ToDictionary(taxonomy => taxonomy.Key, taxonomy => Concepts(taxonomy)),
        };

    private static Dictionary<string, CompanyFactConcept> Concepts(IEnumerable<Stated> facts) =>
        facts
            .GroupBy(fact => fact.Tag)
            .ToDictionary(
                concept => concept.Key,
                concept => new CompanyFactConcept
                {
                    Units = new Dictionary<string, List<CompanyFactValue>>
                    {
                        [concept.First().Unit] =
                        [
                            .. concept.Select(fact => new CompanyFactValue
                            {
                                Start = new DateOnly(fact.Year, 1, 1),
                                End = YearEnd(fact.Year),
                                Val = fact.Value,
                                Accn = fact.Accession,
                                Fy = fact.Year,
                                Fp = "FY",
                                Form = fact.Form,
                                Filed = fact.Filed,
                            }),
                        ],
                    },
                }
            );

    private static CompanyFactsResponse Recorded(string name) =>
        JsonConvert.DeserializeObject<CompanyFactsResponse>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name))
        );

    private async Task Import(EquityIssuer issuer, CompanyFactsResponse response)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client.GetCompanyFacts(Arg.Any<string>()).Returns(response);
        var logger = new FakeLogger<FinancialFactsImportService>();
        var importer = new FinancialFactsImportService(
            ScopeFactory(),
            client,
            logger,
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );
        await importer.Import(issuer, CancellationToken.None);
        // The importer reports a failure and goes on to the next company.
        logger.Errors.Should().BeEmpty();
    }

    // What a raised importer version does to every issuer.
    private async Task ForceReplay(EquityIssuer issuer)
    {
        await using var context = fixture.CreateDbContext();
        await context
            .Set<FinancialFactsSyncStatus>()
            .Where(row => row.EquityIssuerId == issuer.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ImporterVersion, 0));
    }

    // What XbrlFactExtractionService does with a filing's consolidated fills: judge them while holding the issuer, then
    // store what is left.
    private async Task Fill(EquityIssuer issuer, IReadOnlyList<Stated> facts, Guid? archived = null)
    {
        var fills = new List<FinancialFact>();
        await using var write = fixture.CreateDbContext();
        foreach (var fact in facts)
        {
            var taxonomy = fact.IsUs ? FactTaxonomy.UsGaap : FactTaxonomy.IfrsFull;
            var concept = await write
                .Set<FinancialConcept>()
                .FirstOrDefaultAsync(row => row.Taxonomy == taxonomy && row.Tag == fact.Tag);
            if (concept == null)
            {
                concept = new FinancialConcept { Taxonomy = taxonomy, Tag = fact.Tag };
                write.Add(concept);
                await write.SaveChangesAsync();
            }
            fills.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = fact.Unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(fact.Year, 1, 1),
                    PeriodEnd = YearEnd(fact.Year),
                    Value = fact.Value,
                    Decimals = fact.Decimals,
                    FiscalYear = fact.Year,
                    Form = DocumentType.FromDisplayName(fact.Form),
                    FiledDate = fact.Filed,
                    AccessionNumber = fact.Accession,
                    Source = FinancialFactSource.FilingXbrl,
                }
            );
        }
        var hold = new BalanceSheetRefusalGate(
            ScopeFactory(),
            NullLogger<BalanceSheetRefusalGate>.Instance
        );
        var gate = new FiledShareGate(ScopeFactory(), NullLogger<FiledShareGate>.Instance);
        await using (await hold.Hold(issuer.Id, CancellationToken.None))
        {
            var kept = await gate.JudgeFills(issuer.Id, fills, archived, CancellationToken.None);
            if (kept.Count > 0)
                await write
                    .Set<FinancialFact>()
                    .UpsertRange(kept)
                    .On(FinancialFactStorage.ConflictKey)
                    .NoUpdate()
                    .RunAsync();
        }
    }

    private async Task<EquityIssuer> SeedIssuer(string ticker, string cik)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
        await using var seed = fixture.CreateDbContext();
        seed.Add(issuer);
        await seed.SaveChangesAsync();
        return issuer;
    }

    private async Task<List<Figure>> Stored(EquityIssuer issuer)
    {
        await using var verify = fixture.CreateDbContext();
        return await verify
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == issuer.Id)
            .Select(fact => new Figure(
                fact.FinancialConcept.Tag,
                fact.PeriodEnd,
                fact.AccessionNumber,
                fact.Value
            ))
            .ToListAsync();
    }

    private async Task<List<(string Accession, decimal Filed, string Rule)>> Refusals(
        EquityIssuer issuer
    ) => (await Ledger(issuer)).Select(row => (row.AccessionNumber, row.Value, row.Rule)).ToList();

    private async Task<List<FinancialFactRefusal>> Ledger(EquityIssuer issuer)
    {
        await using var verify = fixture.CreateDbContext();
        return await verify
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .Include(row => row.FinancialConcept)
            .Where(row => row.EquityIssuerId == issuer.Id)
            .OrderBy(row => row.AccessionNumber)
            .ThenBy(row => row.Id)
            .ToListAsync();
    }

    private sealed class FakeLogger<T> : ILogger<T>
    {
        public List<string> Errors { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel >= LogLevel.Error)
                Errors.Add($"{formatter(state, exception)} {exception}");
        }
    }

    private IServiceScopeFactory ScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = fixture.CreateDbContext();
                _contexts.Add(context);
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                provider
                    .GetService(typeof(ISharesOutstandingProvider))
                    .Returns(Substitute.For<ISharesOutstandingProvider>());
                provider
                    .GetService(typeof(FinancialConceptRepository))
                    .Returns(new FinancialConceptRepository(context));
                provider
                    .GetService(typeof(FinancialFactsSyncStatusRepository))
                    .Returns(new FinancialFactsSyncStatusRepository(context));
                provider
                    .GetService(typeof(DocumentRepository))
                    .Returns(new DocumentRepository(context));
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(context));
                provider
                    .GetService(typeof(EquityListingRepository))
                    .Returns(new EquityListingRepository(context));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }
}
