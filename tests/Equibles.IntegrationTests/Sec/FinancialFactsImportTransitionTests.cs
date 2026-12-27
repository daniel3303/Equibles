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
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class FinancialFactsImportTransitionTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Accession = "0000929351-26-000011";
    private readonly EquityIssuer _issuer = EquityIssuerSeed.Create(
        Ticker: "STRZ",
        Name: "Starz",
        Cik: "0000929351"
    );
    private readonly ISecEdgarClient _client = Substitute.For<ISecEdgarClient>();
    private readonly ServiceProvider _services = Services(fixture).BuildServiceProvider();

    private static IServiceCollection Services(ParadeDbFixture fixture) =>
        new ServiceCollection()
            .AddScoped(_ => fixture.CreateDbContext())
            .AddScoped<FinancialConceptRepository>()
            .AddScoped<FinancialFactsSyncStatusRepository>()
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<DocumentRepository>()
            .AddSingleton(Substitute.For<ISharesOutstandingProvider>());

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = fixture.CreateDbContext();
        db.Add(_issuer);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _services.DisposeAsync().AsTask();

    // SEC companyconcept/CIK0000929351/us-gaap/NetIncomeLoss, only the transition
    // accession's USD observations, in the equivalent Company Facts envelope.
    private static CompanyFactsResponse Recording() =>
        JsonConvert.DeserializeObject<CompanyFactsResponse>(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "Sec/Fixtures/companyfacts-transition-net-income.json"
                )
            )
        );

    private async Task Import(CompanyFactsResponse response)
    {
        _client.GetCompanyFacts(_issuer.Cik).Returns(response);
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        await new FinancialFactsImportService(
            scopes,
            _client,
            NullLogger<FinancialFactsImportService>.Instance,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>.Instance)
        ).Import(_issuer, CancellationToken.None);
        await using var db = fixture.CreateDbContext();
        var status = await db.Set<FinancialFactsSyncStatus>().SingleAsync();
        status.ImportAttempts.Should().Be(0);
        status.LastFiledDateSeen.Should().Be(new DateOnly(2026, 2, 26));
    }

    [Fact]
    public async Task Import_TransitionReport_KeepsTheFormAndEachReportedInterval()
    {
        await Import(Recording());

        await using var db = fixture.CreateDbContext();
        var rows = await db.Set<FinancialFact>()
            .OrderBy(f => f.PeriodEnd)
            .ThenBy(f => f.PeriodStart)
            .ToListAsync();
        rows.Select(f => (f.PeriodStart, f.PeriodEnd, f.Value))
            .Should()
            .Equal(
                (new DateOnly(2025, 4, 1), new DateOnly(2025, 5, 6), -7_300_000m),
                (new DateOnly(2025, 4, 1), new DateOnly(2025, 12, 31), -115_800_000m),
                (new DateOnly(2025, 5, 7), new DateOnly(2025, 12, 31), -108_500_000m)
            );
        rows.Should()
            .OnlyContain(f => f.FiscalYear == 2025 && f.FiscalPeriod == SecFiscalPeriod.FullYear);
        rows.Should().OnlyContain(f => f.DocumentId == null && f.AccessionNumber == Accession);
        rows.Should()
            .OnlyContain(f => f.Source == FinancialFactSource.CompanyFacts && f.Unit == "USD");
        rows.Select(f => f.Form.Value).Should().Equal("TenKT", "TenKT", "TenKT");
        FinancialFactSeriesShaper
            .PickBestFact(rows, new Dictionary<Guid, int>(), corroborationContext: rows)
            .Should()
            .BeNull("none of these short spans establishes an annual figure");
    }

    [Fact]
    public async Task Import_UnchangedWatermark_RollsBackTransitionRepairOnReconciliationFailure()
    {
        await Import(Recording());
        await using var db = fixture.CreateDbContext();
        foreach (var row in await db.Set<FinancialFact>().ToListAsync())
            row.Form = DocumentType.Other;
        await db.SaveChangesAsync();

        var observed = new List<DocumentType>();
        var observer = new FactWriteObserver(
            async (writer, token) =>
            {
                observed.AddRange(
                    await writer.Set<FinancialFact>().Select(f => f.Form).ToListAsync(token)
                );
                throw new InvalidOperationException("Reconciliation failed");
            }
        );
        await using var services = Services(fixture)
            .AddSingleton<IFinancialFactWritePolicy>(observer)
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await new FinancialFactsImportService(
            scopes,
            _client,
            NullLogger<FinancialFactsImportService>.Instance,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>.Instance)
        ).Import(_issuer, CancellationToken.None);

        observer.Locks.Should().Equal(_issuer.Id);
        observer.Publications.Should().Be(1);
        observed.Select(form => form.Value).Should().Equal("TenKT", "TenKT", "TenKT");
        (await db.Set<FinancialFact>().AsNoTracking().ToListAsync())
            .Should()
            .OnlyContain(f => f.Form == DocumentType.Other);
        (await db.Set<FinancialFactsSyncStatus>().SingleAsync()).ImportAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Import_UnchangedWatermark_RepairsOnlyTheMatchingCompanyFactsAndLinksOnce()
    {
        var response = Recording();
        var concept = response.Facts["us-gaap"]["NetIncomeLoss"];
        concept.Units["EUR"] = [Observations(Recording())[1]];
        await Import(response);

        await using var db = fixture.CreateDbContext();
        var original = await db.Set<FinancialFact>().ToListAsync();
        foreach (var row in original)
            row.Form = DocumentType.Other;
        var euro = original.Single(f => f.Unit == "EUR");
        var wrongForm = Filing(_issuer.Id, "TenK");
        db.Add(wrongForm);
        euro.DocumentId = wrongForm.Id;
        euro.Decimals = -3;
        euro.Frame = "original";
        euro.FiscalYear = 2024;
        var fill = original.Single(f => f.Value == -7_300_000m);
        fill.Source = FinancialFactSource.FilingXbrl;
        var replacement = original.Single(f => f.Value == -108_500_000m);
        replacement.Form = DocumentType.TenQ;
        await db.SaveChangesAsync();

        // A missing USD key cannot be inferred from EUR on the very same filing and span.
        Observations(response).RemoveAt(1);
        concept.Label = "A replay would update this label";
        await Import(response);

        var rows = await db.Set<FinancialFact>().AsNoTracking().ToDictionaryAsync(f => f.Id);
        rows.Keys.Should().BeEquivalentTo(original.Select(f => f.Id));
        var repaired = rows[euro.Id];
        repaired.Form.Value.Should().Be("TenKT");
        repaired.DocumentId.Should().BeNull("the old link points at an ordinary annual report");
        repaired.Value.Should().Be(-115_800_000m);
        repaired.Unit.Should().Be("EUR");
        repaired.Decimals.Should().Be(-3);
        repaired.Frame.Should().Be("original");
        repaired.FiscalYear.Should().Be(2024);
        repaired.CreationTime.Should().Be(euro.CreationTime);
        rows[fill.Id].Source.Should().Be(FinancialFactSource.FilingXbrl);
        rows[fill.Id].Form.Should().Be(DocumentType.Other);
        rows[replacement.Id].Form.Should().Be(DocumentType.TenQ);
        rows.Values.Single(f => f.Unit == "USD" && f.Value == euro.Value)
            .Form.Should()
            .Be(DocumentType.Other);
        (await db.Set<FinancialConcept>().SingleAsync()).Label.Should().BeNull();

        var unlinked = await Versions();
        await Import(response);
        (await Versions()).Should().Equal(unlinked);

        var document = Filing(_issuer.Id, "TenKT");
        db.Add(document);
        await db.SaveChangesAsync();
        await Import(response);
        rows = await db.Set<FinancialFact>().AsNoTracking().ToDictionaryAsync(f => f.Id);
        rows.Values.Where(f => f.DocumentId != null).Select(f => f.Id).Should().Equal(euro.Id);
        rows[euro.Id].DocumentId.Should().Be(document.Id);
        var linked = await Versions();
        await Import(response);
        (await Versions()).Should().Equal(linked);
    }

    [Fact]
    public async Task Import_UnchangedWatermark_RequiresParsedAcceptedAndWinningNaturalKey()
    {
        var response = Recording();
        await Import(response);
        await using var db = fixture.CreateDbContext();
        await db.Set<FinancialFact>()
            .ExecuteUpdateAsync(setters => setters.SetProperty(f => f.Form, DocumentType.Other));

        var values = Observations(response);
        values[0].Fp = null;
        var periodic = Observations(Recording())[1];
        periodic.Form = "10-Q";
        periodic.Accn = "0000929351-26-000010";
        values.Add(periodic);
        var revision = Observations(Recording())[2];
        revision.Form = "485BPOS";
        values[2].Filed = revision.Filed.AddDays(-1);
        values.Add(revision);

        // One row cannot be placed, one loses to a periodic report, and one was replaced
        // by a later observation on the same key. None authorizes a write or a replay.
        var before = await Versions();
        await Import(response);
        (await Versions()).Should().Equal(before);
    }

    [Fact]
    public async Task Import_TransitionAmendment_RequiresItsOwnLiveDocumentOnTheSameIssuer()
    {
        var response = Recording();
        var amendment = Observations(response)[1];
        amendment.Form = "10-KT/A";
        amendment.Start = new DateOnly(2025, 1, 1);
        amendment.Fy = 2026;
        response.Facts["us-gaap"]["NetIncomeLoss"].Units["USD"] = [amendment];
        var other = EquityIssuerSeed.Create(Ticker: "OTHER", Name: "Other issuer", Cik: "123456");
        await using var db = fixture.CreateDbContext();
        var archive = Filing(_issuer.Id, "TenKTa");
        db.AddRange(
            other,
            Filing(other.Id, "TenKTa"),
            Filing(_issuer.Id, "TenKTa", "0000929351-26-000012"),
            Filing(_issuer.Id, "TenKT"),
            Filing(_issuer.Id, "TenK"),
            archive,
            new SecArchiveDocument
            {
                DocumentId = archive.Id,
                AccessionNumber = Accession,
                FilerCik = "929351",
                FilingDate = amendment.Filed,
                Form = amendment.Form,
            }
        );
        await db.SaveChangesAsync();

        await Import(response);
        var fact = await db.Set<FinancialFact>().AsNoTracking().SingleAsync();
        fact.Form.Value.Should().Be("TenKTa");
        fact.DocumentId.Should().BeNull();
        fact.FiscalYear.Should().Be(2026, "a different form cannot anchor this fiscal year");

        var matching = Filing(_issuer.Id, "TenKTa");
        db.Add(matching);
        await db.SaveChangesAsync();
        await Import(response);
        var linked = await db.Set<FinancialFact>().AsNoTracking().SingleAsync();
        linked.DocumentId.Should().Be(matching.Id);
        linked.FiscalYear.Should().Be(fact.FiscalYear);
    }

    [Fact]
    public async Task Import_QuarterlyTransitionRevision_KeepsBothAccessionsAndTheReportedCurrency()
    {
        var response = Recording();
        var original = Observations(response)[0];
        original.Form = "10-QT";
        original.Fp = "Q2";
        original.Filed = original.Filed.AddDays(-1);
        var amended = Observations(Recording())[0];
        amended.Form = "10-QT/A";
        amended.Fp = "Q2";
        amended.Accn = "0000929351-26-000012";
        amended.Val += 100m;
        response.Facts["us-gaap"]["NetIncomeLoss"].Units = new() { ["EUR"] = [original, amended] };
        await using var db = fixture.CreateDbContext();
        var document = Filing(_issuer.Id, "TenQT");
        db.Add(document);
        await db.SaveChangesAsync();

        await Import(response);

        var rows = await db.Set<FinancialFact>().OrderBy(f => f.FiledDate).ToListAsync();
        rows.Select(f => f.Form.Value).Should().Equal("TenQT", "TenQTa");
        rows.Select(f => f.DocumentId).Should().Equal(document.Id, null);
        rows.Should().OnlyContain(f => f.Unit == "EUR" && f.FiscalPeriod == SecFiscalPeriod.Q2);
        var priority = new Dictionary<Guid, int>();
        FinancialFactSeriesShaper.PickBestFact(rows, priority).Value.Should().Be(amended.Val);
        FinancialFactSeriesShaper
            .PickBestFact(rows, priority, asOriginallyReported: true)
            .Value.Should()
            .Be(original.Val);
    }

    private static List<CompanyFactValue> Observations(CompanyFactsResponse response) =>
        response.Facts["us-gaap"]["NetIncomeLoss"].Units["USD"];

    private static Document Filing(Guid issuerId, string form, string accession = Accession) =>
        new()
        {
            EquityIssuerId = issuerId,
            DocumentType = new DocumentType(form),
            AccessionNumber = accession,
            ReportingDate = new DateOnly(2026, 2, 26),
            ReportingForDate = new DateOnly(2025, 12, 31),
            Content = new()
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
        };

    // PostgreSQL changes xmin even when an update simply repeats the values already stored.
    private async Task<List<string>> Versions()
    {
        await using var db = fixture.CreateDbContext();
        return await db
            .Database.SqlQueryRaw<string>(
                """
                SELECT "Id"::text || xmin AS "Value" FROM "FinancialFact"
                UNION ALL SELECT "Id"::text || xmin FROM "FinancialConcept"
                UNION ALL SELECT "Id"::text || xmin FROM "BalanceSheetJudgementState"
                ORDER BY 1
                """
            )
            .ToListAsync();
    }

    [Fact]
    public void StoredForms_ReaderPreservesUnregisteredValues()
    {
        using var db = fixture.CreateDbContext();
        var fact = db
            .Model.FindEntityType(typeof(FinancialFact))
            .FindProperty(nameof(FinancialFact.Form));
        var refusal = db
            .Model.FindEntityType(typeof(FinancialFactRefusal))
            .FindProperty(nameof(FinancialFactRefusal.Form));
        var document = db
            .Model.FindEntityType(typeof(Document))
            .FindProperty(nameof(Document.DocumentType));
        string[] values = ["TenKT", "TenKTa", "TenQT", "TenQTa", "UnknownFutureForm"];
        foreach (var column in new[] { fact, refusal, document })
        {
            var converter = column.GetTypeMapping().Converter;
            foreach (var value in values)
            {
                var read = (DocumentType)converter.ConvertFromProvider(value);
                read.Value.Should().Be(value);
                converter.ConvertToProvider(read).Should().Be(value);
            }
        }
    }
}
