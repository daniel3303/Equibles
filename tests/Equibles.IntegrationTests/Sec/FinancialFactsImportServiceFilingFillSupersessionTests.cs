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
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A 10-Q/10-K consolidated fill from the filing's own XBRL stands in only until Company Facts
/// carries the accession. The import that does carry it must take over the rows it re-emits and
/// delete the fills it does not state, while extension, dimensional and foreign-form rows and fills
/// on accessions the API still lacks survive.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsImportServiceFilingFillSupersessionTests : IAsyncLifetime
{
    private const string Cik = "0001517175";
    private const string EmittedAccession = "0001517175-26-000028";
    private const string ForeignAccession = "0001517175-26-000030";
    private const string MissingAccession = "0001517175-26-000040";

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public FinancialFactsImportServiceFilingFillSupersessionTests(ParadeDbFixture fixture) =>
        _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_MultipleBatchesAndAnUnstatedProfitWithdrawalPublishTogether(bool fail)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CHEF",
            Name: "Chefs",
            Cik: Cik
        );
        var profit = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "NetIncomeLoss" };
        var revenue = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        await using var seed = _fixture.CreateDbContext();
        var unstated = Fill(issuer, profit, EmittedAccession, DocumentType.TenQ, 42m);
        var matched = Fill(issuer, revenue, EmittedAccession, DocumentType.TenQ, 98m);
        matched.FiledDate = new DateOnly(2026, 7, 28);
        seed.AddRange(issuer, profit, revenue, unstated, matched);
        await seed.SaveChangesAsync();
        var client = Substitute.For<ISecEdgarClient>();
        client
            .GetCompanyFacts(Cik)
            .Returns(
                Response(
                    ("Revenues", "USD", EmittedAccession, 100m),
                    ("Revenues", "EUR", ForeignAccession, 90m)
                )
            );
        var observed = new List<FinancialFact>();
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                observed.AddRange(await db.Set<FinancialFact>().AsNoTracking().ToListAsync(token));
                var dependent = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.Custom,
                    Tag = "example:Dependent",
                };
                db.Add(Fill(issuer, dependent, "DEPENDENT", DocumentType.TenQ, 10m));
                await db.SaveChangesAsync(token);
                if (fail)
                    throw new InvalidOperationException("Reconciliation failed");
            }
        );
        await Sut(client, observer).Import(issuer, CancellationToken.None);

        observer.Locks.Should().Equal(issuer.Id);
        observer.Publications.Should().Be(1);
        observed.Should().HaveCount(2);
        observed.Single(f => f.Id == matched.Id).FiledDate.Should().Be(new DateOnly(2026, 7, 29));
        observed.Single(f => f.Unit == "EUR").Value.Should().Be(90m);
        var rows = await seed.Set<FinancialFact>().AsNoTracking().ToListAsync();
        rows.Single(f => f.Id == matched.Id).Value.Should().Be(fail ? 98m : 100m);
        rows.Any(f => f.Id == unstated.Id).Should().Be(fail);
        rows.Any(f => f.AccessionNumber == "DEPENDENT").Should().Be(!fail);
        rows.Count.Should().Be(fail ? 2 : 3);
    }

    [Fact]
    public async Task Import_EmittedAccession_TakesOverMatchingFillsAndDeletesTheRest()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CHEF",
            Name: "Chefs' Warehouse",
            Cik: Cik
        );
        var revenues = new FinancialConcept { Taxonomy = FactTaxonomy.UsGaap, Tag = "Revenues" };
        var eps = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "EarningsPerShareDiluted",
        };
        var extension = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Custom,
            Tag = "chef:CustomerCount",
        };
        FinancialFact matched,
            unstated,
            extensionFill,
            dimensional,
            foreignFill,
            missingFill;
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.AddRange(issuer, revenues, eps, extension);
            matched = Fill(issuer, revenues, EmittedAccession, DocumentType.TenQ, 1_168_613_000m);
            matched.Decimals = -3;
            unstated = Fill(issuer, eps, EmittedAccession, DocumentType.TenQ, 0.76m, "USD/shares");
            extensionFill = Fill(issuer, extension, EmittedAccession, DocumentType.TenQ, 42m);
            dimensional = Fill(issuer, revenues, EmittedAccession, DocumentType.TenQ, 500m);
            dimensional.DimensionsKey = new string('a', 64);
            foreignFill = Fill(issuer, eps, ForeignAccession, DocumentType.SixK, 1m, "USD/shares");
            foreignFill.Decimals = 2;
            missingFill = Fill(issuer, eps, MissingAccession, DocumentType.TenQ, 2m, "USD/shares");
            seed.AddRange(matched, unstated, extensionFill, dimensional, foreignFill, missingFill);
            await seed.SaveChangesAsync();
        }
        var client = Substitute.For<ISecEdgarClient>();
        client
            .GetCompanyFacts(Cik)
            .Returns(
                Response(
                    ("Revenues", "USD", EmittedAccession, 1_168_613_000m),
                    ("EarningsPerShareDiluted", "USD/shares", ForeignAccession, 1.5m)
                )
            );

        await Sut(client).Import(issuer, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var rows = await verify
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(f => f.EquityIssuerId == issuer.Id)
            .ToDictionaryAsync(f => f.Id);
        rows.Should().ContainKey(matched.Id, "the API re-emitted it, so it keeps its row");
        rows[matched.Id].Source.Should().Be(FinancialFactSource.CompanyFacts);
        rows[matched.Id].Frame.Should().Be("CY2026Q2");
        rows[matched.Id]
            .Decimals.Should()
            .Be(-3, "the API rewrote only labels, so the value keeps its precision");
        rows.Should().NotContainKey(unstated.Id, "the API carries the accession but not this fact");
        rows.Should().ContainKey(extensionFill.Id);
        rows.Should().ContainKey(dimensional.Id);
        rows[foreignFill.Id].Source.Should().Be(FinancialFactSource.CompanyFacts);
        rows[foreignFill.Id].Value.Should().Be(1.5m);
        rows[foreignFill.Id]
            .Decimals.Should()
            .BeNull("the old precision described the value the API replaced");
        rows[missingFill.Id].Source.Should().Be(FinancialFactSource.FilingXbrl);
        rows.Should().HaveCount(5);
    }

    [Fact]
    public async Task Import_NothingNewFiled_StillSupersedesFillsOnALateProcessedAccession()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CHEF",
            Name: "Chefs' Warehouse",
            Cik: Cik
        );
        var eps = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "EarningsPerShareDiluted",
        };
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.AddRange(issuer, eps);
            await seed.SaveChangesAsync();
        }
        var client = Substitute.For<ISecEdgarClient>();
        client
            .GetCompanyFacts(Cik)
            .Returns(Response(("Revenues", "USD", EmittedAccession, 1_168_613_000m)));
        await Sut(client).Import(issuer, CancellationToken.None);

        // The watermark already covers the accession's filed date when the fill shows up.
        FinancialFact unstated;
        await using (var seed = _fixture.CreateDbContext())
        {
            unstated = Fill(issuer, eps, EmittedAccession, DocumentType.TenQ, 0.76m, "USD/shares");
            unstated.FinancialConceptId = eps.Id;
            unstated.FinancialConcept = null;
            seed.Add(unstated);
            await seed.SaveChangesAsync();
        }
        await Sut(client).Import(issuer, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        (await verify.Set<FinancialFact>().AnyAsync(f => f.Id == unstated.Id))
            .Should()
            .BeFalse("the nothing-new skip must not keep a superseded fill");
    }

    // A cover-page share count the filing itself supplied goes only when the API states that filing's count; until
    // then the API's statements of the same filing leave it, and the import before the read changes nothing.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Import_CoverShareCountFill_LeavesExactlyOneRow(
        bool importedBefore,
        bool apiStatesTheCount
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CHEF",
            Name: "Chefs' Warehouse",
            Cik: Cik
        );
        var count = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.AddRange(issuer, count);
            await seed.SaveChangesAsync();
        }
        var client = Substitute.For<ISecEdgarClient>();
        var statements = Response(("Revenues", "USD", EmittedAccession, 1_168_613_000m));
        client.GetCompanyFacts(Cik).Returns(statements);
        if (importedBefore)
            await Sut(client).Import(issuer, CancellationToken.None);
        await using (var seed = _fixture.CreateDbContext())
        {
            var fill = Fill(
                issuer,
                null,
                EmittedAccession,
                DocumentType.TenQ,
                40_796_083m,
                "shares"
            );
            fill.FinancialConceptId = count.Id;
            fill.PeriodType = FactPeriodType.Instant;
            fill.PeriodStart = CoverDay;
            fill.PeriodEnd = CoverDay;
            seed.Add(fill);
            await seed.SaveChangesAsync();
        }
        if (apiStatesTheCount)
            statements.Facts["dei"] = new()
            {
                [count.Tag] = new CompanyFactConcept
                {
                    Label = count.Tag,
                    Units = new()
                    {
                        ["shares"] =
                        [
                            new CompanyFactValue
                            {
                                End = CoverDay,
                                Val = 40_796_083m,
                                Accn = EmittedAccession,
                                Fy = 2026,
                                Fp = "Q2",
                                Form = "10-Q",
                                Filed = new DateOnly(2026, 7, 29),
                            },
                        ],
                    },
                },
            };

        await Sut(client).Import(issuer, CancellationToken.None);
        await Sut(client).Import(issuer, CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var stored = await verify
            .Set<FinancialFact>()
            .Where(f => f.EquityIssuerId == issuer.Id && f.FinancialConceptId == count.Id)
            .SingleAsync();
        stored.Value.Should().Be(40_796_083m);
        stored
            .Source.Should()
            .Be(
                apiStatesTheCount
                    ? FinancialFactSource.CompanyFacts
                    : FinancialFactSource.FilingXbrl
            );
    }

    private static readonly DateOnly CoverDay = new(2026, 7, 24);

    private FinancialFactsImportService Sut(
        ISecEdgarClient client,
        IFinancialFactWritePolicy policy = null
    ) =>
        new(
            ScopeFactory(policy),
            client,
            Substitute.For<ILogger<FinancialFactsImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            persistenceOptions: policy == null
                ? null
                : Options.Create(new FinancialFactsPersistenceOptions { InsertBatchSize = 1 })
        );

    private static FinancialFact Fill(
        EquityIssuer issuer,
        FinancialConcept concept,
        string accession,
        DocumentType form,
        decimal value,
        string unit = "USD"
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConcept = concept,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2026, 3, 28),
            PeriodEnd = new DateOnly(2026, 6, 26),
            Value = value,
            FiscalYear = 2026,
            FiscalPeriod = SecFiscalPeriod.Q2,
            Form = form,
            FiledDate = new DateOnly(2026, 7, 29),
            AccessionNumber = accession,
            Source = FinancialFactSource.FilingXbrl,
        };

    private static CompanyFactsResponse Response(
        params (string Tag, string Unit, string Accession, decimal Value)[] facts
    ) =>
        new()
        {
            Cik = 1517175,
            EntityName = "Chefs' Warehouse",
            Facts = new()
            {
                ["us-gaap"] = facts
                    .GroupBy(f => f.Tag)
                    .ToDictionary(
                        g => g.Key,
                        g => new CompanyFactConcept
                        {
                            Label = g.Key,
                            Units = g.GroupBy(f => f.Unit)
                                .ToDictionary(
                                    u => u.Key,
                                    u =>
                                        u.Select(f => new CompanyFactValue
                                            {
                                                Start = new DateOnly(2026, 3, 28),
                                                End = new DateOnly(2026, 6, 26),
                                                Val = f.Value,
                                                Accn = f.Accession,
                                                Fy = 2026,
                                                Fp = "Q2",
                                                Form =
                                                    f.Accession == ForeignAccession
                                                        ? "6-K"
                                                        : "10-Q",
                                                Filed = new DateOnly(2026, 7, 29),
                                                Frame = "CY2026Q2",
                                            })
                                            .ToList()
                                ),
                        }
                    ),
            },
        };

    private IServiceScopeFactory ScopeFactory(IFinancialFactWritePolicy policy = null)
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
                provider.GetService(typeof(IFinancialFactWritePolicy)).Returns(policy);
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
