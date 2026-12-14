using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The refusal gate over the recorded filings of Sec/Fixtures/README.md: Universe Pharmaceuticals' mis-scaled 20-F,
/// which Company Facts states and a 6-K fill contradicts, and TRX Gold's 40-F fill. The survivors and the ledger
/// must not depend on which lane lands first or how often a lane replays.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class BalanceSheetRefusalGateTests : IAsyncLifetime
{
    private const string MisscaledTwentyF = "0001213900-26-009000";

    // Filed after the 20-F, it states the 20-F's own year-end at the scale of the 20-F filed before it.
    private const string SixK = "filing-xbrl-universe-pharmaceuticals-6k-0001213900-26-082789.json";

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public BalanceSheetRefusalGateTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CompanyFactsAndFillLane_EitherOrder_StoreTheSameSurvivorsAndRefusals()
    {
        var importFirst = await SeedIssuer("UPCI", "0001809616");
        await Import(importFirst, "companyfacts-universe-pharmaceuticals-balance-sheet.json");
        await FillLane(importFirst, SixK);

        var fillFirst = await SeedIssuer("UPCJ", "0001809617");
        await FillLane(fillFirst, SixK);
        await Import(fillFirst, "companyfacts-universe-pharmaceuticals-balance-sheet.json");

        var (importFirstFacts, importFirstRefusals) = await Stored(importFirst);
        var (fillFirstFacts, fillFirstRefusals) = await Stored(fillFirst);
        fillFirstFacts.Should().BeEquivalentTo(importFirstFacts);
        fillFirstRefusals.Should().BeEquivalentTo(importFirstRefusals);
        importFirstRefusals.Should().NotBeEmpty();
        importFirstRefusals.Should().OnlyContain(refusal => refusal.Accession == MisscaledTwentyF);
        importFirstFacts.Should().NotContain(fact => importFirstRefusals.Contains(fact));
    }

    [Fact]
    public async Task Import_Replayed_KeepsOneLedgerRowPerRefusalWithItsFirstRefusalTime()
    {
        var issuer = await SeedIssuer("UPCI", "0001809616");
        await FillLane(issuer, SixK);
        await Import(issuer, "companyfacts-universe-pharmaceuticals-balance-sheet.json");
        var first = await Ledger(issuer);

        await Import(issuer, "companyfacts-universe-pharmaceuticals-balance-sheet.json");
        var second = await Ledger(issuer);

        first.Should().NotBeEmpty();
        second
            .Select(row => (row.Id, row.RefusedAt, row.Value, row.Rule, row.Evidence))
            .Should()
            .BeEquivalentTo(
                first.Select(row => (row.Id, row.RefusedAt, row.Value, row.Rule, row.Evidence))
            );
    }

    [Fact]
    public async Task Import_RefusedFact_RecordsTheRuleEvidenceAndVersion()
    {
        var issuer = await SeedIssuer("UPCI", "0001809616");
        await FillLane(issuer, SixK);
        await Import(issuer, "companyfacts-universe-pharmaceuticals-balance-sheet.json");

        var assets = (await Ledger(issuer)).Single(row =>
            row.FinancialConcept.Tag == "Assets" && row.PeriodEnd == new DateOnly(2024, 9, 30)
        );
        assets.AccessionNumber.Should().Be(MisscaledTwentyF);
        assets.Form.Should().Be(DocumentType.TwentyF);
        assets.Source.Should().Be(FinancialFactSource.CompanyFacts);
        assets.Rule.Should().Be(nameof(BalanceSheetRule.TotalAgainstOtherFilings));
        assets.EvaluatorVersion.Should().Be(BalanceSheetEvaluator.Version);
        using var evidence = JsonDocument.Parse(assets.Evidence);
        evidence
            .RootElement.GetProperty("refused")
            .GetProperty("value")
            .GetDecimal()
            .Should()
            .Be(assets.Value);
        var against = evidence.RootElement.GetProperty("against").EnumerateArray().ToList();
        against.Should().NotBeEmpty();
        against
            .Should()
            .OnlyContain(fact =>
                fact.GetProperty("accession").GetString() != MisscaledTwentyF
                && fact.GetProperty("tag").GetString() == "Assets"
                && fact.GetProperty("date").GetString() == "2024-09-30"
            );
        await using var verify = _fixture.CreateDbContext();
        (
            await verify
                .Set<BalanceSheetJudgementState>()
                .SingleAsync(state => state.EquityIssuerId == issuer.Id)
        )
            .EvaluatorVersion.Should()
            .Be(BalanceSheetEvaluator.Version);
    }

    // TRX Gold's 40-F tags the current portion of its borrowings to the unit in a statement rounded to thousands.
    [Fact]
    public async Task FillLane_FigureOffItsStatementsRounding_RefusesItAndStoresTheRest()
    {
        var issuer = await SeedIssuer("TRX", "0001173643");
        await FillLane(issuer, "filing-xbrl-trx-gold-6k-0001171843-26-004688.json");
        await FillLane(issuer, "filing-xbrl-trx-gold-40f-0001171843-26-007750.json");

        var (facts, refusals) = await Stored(issuer);
        refusals
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new StoredFact(
                    "CurrentPortionOfLongtermBorrowings",
                    new DateOnly(2026, 8, 31),
                    "0001171843-26-007750",
                    416m
                )
            );
        facts
            .Should()
            .Contain(
                new StoredFact(
                    "CurrentPortionOfLongtermBorrowings",
                    new DateOnly(2026, 5, 31),
                    "0001171843-26-004688",
                    408_000m
                )
            );
        facts
            .Should()
            .Contain(
                new StoredFact(
                    "Borrowings",
                    new DateOnly(2026, 8, 31),
                    "0001171843-26-007750",
                    416_000m
                )
            );
        (await Ledger(issuer)).Single().Source.Should().Be(FinancialFactSource.FilingXbrl);
    }

    private sealed record StoredFact(string Tag, DateOnly Date, string Accession, decimal Value);

    private async Task<EquityIssuer> SeedIssuer(string ticker, string cik)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
        await using var seed = _fixture.CreateDbContext();
        seed.Add(issuer);
        await seed.SaveChangesAsync();
        return issuer;
    }

    private async Task Import(EquityIssuer issuer, string fixture)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(Read(fixture));
        var client = Substitute.For<ISecEdgarClient>();
        client.GetCompanyFacts(Arg.Any<string>()).Returns(response);
        var importer = new FinancialFactsImportService(
            ScopeFactory(),
            client,
            Substitute.For<ILogger<FinancialFactsImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );
        await importer.Import(issuer, CancellationToken.None);
    }

    // What XbrlFactExtractionService does with a filing's consolidated fills: judge them with the issuer's stored
    // balance sheets while holding the issuer, then store the survivors without replacing a stored fact.
    private async Task FillLane(EquityIssuer issuer, string fixture)
    {
        var filing = JObject.Parse(Read(fixture));
        var accession = (string)filing["accession"];
        var form = DocumentType.FromDisplayName((string)filing["form"]);
        var filed = DateOnly.Parse((string)filing["filed"]);
        var concepts = await Concepts(
            filing["facts"]
                .Select(fact => ((string)fact["taxonomy"], (string)fact["tag"]))
                .Distinct()
        );
        var fills = filing["facts"]
            .Select(fact =>
            {
                var date = DateOnly.Parse((string)fact["date"]);
                return new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concepts[((string)fact["taxonomy"], (string)fact["tag"])],
                    Unit = (string)fact["unit"],
                    PeriodType = FactPeriodType.Instant,
                    PeriodStart = date,
                    PeriodEnd = date,
                    Value = (decimal)fact["value"],
                    FiscalYear = date.Year,
                    Form = form,
                    FiledDate = filed,
                    AccessionNumber = accession,
                    Source = FinancialFactSource.FilingXbrl,
                };
            })
            .ToList();

        var gate = new BalanceSheetRefusalGate(
            ScopeFactory(),
            NullLogger<BalanceSheetRefusalGate>.Instance
        );
        await using (await gate.Hold(issuer.Id, CancellationToken.None))
        {
            var verdict = await gate.Judge(
                issuer.Id,
                fills,
                incomingWins: false,
                CancellationToken.None
            );
            await using var write = _fixture.CreateDbContext();
            var stored = await write
                .Set<FinancialFact>()
                .Where(fact => fact.EquityIssuerId == issuer.Id)
                .Select(fact => new
                {
                    fact.FinancialConceptId,
                    fact.Unit,
                    fact.PeriodEnd,
                    fact.AccessionNumber,
                })
                .ToListAsync();
            write.AddRange(
                fills.Where(fact =>
                    !verdict.Refuses(fact)
                    && !stored.Contains(
                        new
                        {
                            fact.FinancialConceptId,
                            fact.Unit,
                            fact.PeriodEnd,
                            fact.AccessionNumber,
                        }
                    )
                )
            );
            await write.SaveChangesAsync();
        }
    }

    private async Task<Dictionary<(string, string), Guid>> Concepts(
        IEnumerable<(string Taxonomy, string Tag)> tags
    )
    {
        await using var context = _fixture.CreateDbContext();
        var result = new Dictionary<(string, string), Guid>();
        foreach (var (taxonomyKey, tag) in tags)
        {
            var taxonomy = taxonomyKey == "ifrs-full" ? FactTaxonomy.IfrsFull : FactTaxonomy.UsGaap;
            var concept = await context
                .Set<FinancialConcept>()
                .FirstOrDefaultAsync(row => row.Taxonomy == taxonomy && row.Tag == tag);
            if (concept == null)
            {
                concept = new FinancialConcept { Taxonomy = taxonomy, Tag = tag };
                context.Add(concept);
                await context.SaveChangesAsync();
            }
            result[(taxonomyKey, tag)] = concept.Id;
        }
        return result;
    }

    private async Task<(List<StoredFact> Facts, List<StoredFact> Refusals)> Stored(
        EquityIssuer issuer
    )
    {
        await using var verify = _fixture.CreateDbContext();
        var facts = await verify
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuer.Id
                && fact.PeriodType == FactPeriodType.Instant
                && fact.DimensionsKey == ""
            )
            .Select(fact => new StoredFact(
                fact.FinancialConcept.Tag,
                fact.PeriodEnd,
                fact.AccessionNumber,
                fact.Value
            ))
            .ToListAsync();
        var refusals = (await Ledger(issuer))
            .Select(row => new StoredFact(
                row.FinancialConcept.Tag,
                row.PeriodEnd,
                row.AccessionNumber,
                row.Value
            ))
            .ToList();
        return (facts, refusals);
    }

    private async Task<List<FinancialFactRefusal>> Ledger(EquityIssuer issuer)
    {
        await using var verify = _fixture.CreateDbContext();
        return await verify
            .Set<FinancialFactRefusal>()
            .AsNoTracking()
            .Include(row => row.FinancialConcept)
            .Where(row => row.EquityIssuerId == issuer.Id)
            .OrderBy(row => row.Id)
            .ToListAsync();
    }

    private static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));

    private IServiceScopeFactory ScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = _fixture.CreateDbContext();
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
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }
}
