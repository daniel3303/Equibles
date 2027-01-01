using System.Data.Common;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The read that proves a bank's sums also holds the lines around its provision. A caller that needs them must get each
/// row as filed, for no further query, though the proof itself has nothing to say of an ordinary bank.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class BankTopLineFactsProofReadingTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // One quarterly report that states its provision under two tags at different amounts.
    private const string TwoProvisions = """
        0000000001-17-000001 10-Q 2017-08-08 2017-04-01 2017-06-30 2017 Q2 NII=200701 NONII=127673 GROSS=235341 IE=34640 AFTER=202701 PROV=-100 PROV2=-2000 COST=217917 PRETAX=112457 TAX=17253 PROFIT=95204 NI=92352 GAINS=45600 GAINS2=405 REV=330374
        """;

    // The year after, the same quarter's provision under the third tag.
    private const string LaterReport = """
        0000000001-18-000001 10-Q 2018-08-07 2017-04-01 2017-06-30 2017 Q2 NII=200701 NONII=127673 AFTER=202701 PROV3=-2100
        """;

    private const string OtherBank = """
        0000000002-22-000001 10-Q 2022-11-03 2022-07-01 2022-09-30 2022 Q3 NII=146443 NONII=15585 AFTER=140356 COST=95034 PROV2=6087 DOMESTIC=60907
        """;

    private static readonly DateOnly FirstReport = new(2017, 8, 8);

    private readonly ReadLog _log = new();
    private EquiblesFinancialDbContext _reads;

    // The loads run through a context of their own, whose commands are counted.
    private EquiblesFinancialDbContext Reads =>
        _reads ??= Fixture.CreateDbContext(options => options.AddInterceptors(_log));

    private FinancialFactRepository Facts => new(Reads);

    private FinancialConceptRepository Concepts => new(Reads);

    public override async Task DisposeAsync()
    {
        if (_reads != null)
            await _reads.DisposeAsync();
        await base.DisposeAsync();
    }

    // The content of a proof that decides no figure, whichever object carries it.
    private static void ProvesNothing(BankSumProof proof)
    {
        proof.Sums.Should().BeEmpty();
        proof.Refused.Should().BeEmpty();
        proof.UnsupportedComponentQuarters.Should().BeEmpty();
        proof.Periods.Should().BeNull();
    }

    [Fact]
    public async Task LoadProofReadings_AnOrdinaryBank_HandsOutItsProvisionLinesAsStored()
    {
        var bank = Add("PLAIN", TwoProvisions + "\n" + LaterReport);
        await Save();

        var reading = (await BankTopLineFacts.LoadProofReadings(Facts, [bank.Id]))[bank.Id];

        // An ordinary bank whose filings add up to a sum has a proof of its own, which proves and withholds nothing.
        ProvesNothing(reading.Proof);
        reading
            .ProvisionLines.Select(line => (line.Tag, line.Fact.AccessionNumber, line.Fact.Value))
            .Should()
            .BeEquivalentTo([
                (Tag("AFTER"), "0000000001-17-000001", 202_701_000m),
                (Tag("PROV"), "0000000001-17-000001", -100_000m),
                (Tag("PROV2"), "0000000001-17-000001", -2_000_000m),
                (Tag("AFTER"), "0000000001-18-000001", 202_701_000m),
                (Tag("PROV3"), "0000000001-18-000001", -2_100_000m),
            ]);
        await ShouldBeAsStored(reading.ProvisionLines);
    }

    [Fact]
    public async Task LoadProofReadings_SeveralIssuers_KeepsEachOnesLinesAndTheKeysOfLoadProofs()
    {
        var bank = Add("PLAIN", TwoProvisions);
        var other = Add("OTHER", OtherBank);
        var proven = Add("PROVEN", RecordedBankQuarters.StBancorp);
        var noProvision = Add(
            "NOPROV",
            "0000000003-22-000001 10-Q 2022-11-03 2022-07-01 2022-09-30 2022 Q3 NII=100 NONII=20"
        );
        var absent = Add("ABSENT", "");
        await Save();
        Guid[] asked = [bank.Id, other.Id, proven.Id, noProvision.Id, absent.Id];

        var readings = await BankTopLineFacts.LoadProofReadings(Facts, asked);
        var proofs = await BankTopLineFacts.LoadProofs(Facts, asked);

        readings.Keys.Should().BeEquivalentTo([bank.Id, other.Id, proven.Id, noProvision.Id]);
        proofs.Keys.Should().BeEquivalentTo(readings.Keys);
        readings[noProvision.Id].ProvisionLines.Should().BeEmpty();
        readings[other.Id]
            .ProvisionLines.Select(line => (line.Tag, line.Fact.Value))
            .Should()
            .BeEquivalentTo([(Tag("AFTER"), 140_356_000m), (Tag("PROV2"), 6_087_000m)]);
        foreach (var (id, reading) in readings)
            reading.ProvisionLines.Should().OnlyContain(line => line.Fact.EquityIssuerId == id);
        ProvesNothing(proofs[bank.Id]);
        proofs[proven.Id].Sums.Should().NotBeEmpty();
        proofs[proven.Id]
            .Sums.Select(Stated)
            .Should()
            .Equal(readings[proven.Id].Proof.Sums.Select(Stated));
    }

    [Fact]
    public async Task LoadProofReadings_AsOfADay_HoldsOnlyWhatWasFiledByThen()
    {
        var bank = Add("PLAIN", TwoProvisions + "\n" + LaterReport);
        await Save();

        var before = await BankTopLineFacts.LoadProofReadings(
            Facts.KnownOn(FirstReport.AddDays(-1)),
            [bank.Id]
        );
        var onTheDay = await BankTopLineFacts.LoadProofReadings(
            Facts.KnownOn(FirstReport),
            [bank.Id]
        );
        var components = await BankTopLineFacts.Load(Facts.KnownOn(FirstReport), Concepts, bank.Id);

        before.Should().BeEmpty();
        onTheDay[bank.Id]
            .ProvisionLines.Should()
            .HaveCount(3)
            .And.OnlyContain(line => line.Fact.FiledDate == FirstReport);
        components
            .ProvisionLines.Select(line => line.Fact.Id)
            .Should()
            .BeEquivalentTo(onTheDay[bank.Id].ProvisionLines.Select(line => line.Fact.Id));
    }

    [Fact]
    public async Task Load_OfOneOrManyBanks_CarriesTheLinesThroughALaterProof()
    {
        var bank = Add("PLAIN", TwoProvisions);
        var other = Add("OTHER", OtherBank);
        // It states neither income line, so its proof is never asked for.
        var noParts = Add(
            "NOPARTS",
            "0000000003-22-000001 10-Q 2022-11-03 2022-07-01 2022-09-30 2022 Q3 PROV=100 IE=20"
        );
        await Save();

        var one = await BankTopLineFacts.Load(Facts, Concepts, bank.Id);
        var many = await BankTopLineFacts.LoadMany(
            Facts,
            Concepts,
            [bank.Id, other.Id, noParts.Id]
        );

        await ShouldBeAsStored(one.ProvisionLines);
        one.ProvisionLines.Should().HaveCount(3);
        one.With(BankSumProof.None).ProvisionLines.Should().BeSameAs(one.ProvisionLines);
        many[bank.Id].ProvisionLines.Should().HaveCount(3);
        many[other.Id].ProvisionLines.Should().HaveCount(2);
        many[noParts.Id].ProvisionLines.Should().BeEmpty();
    }

    [Fact]
    public async Task Loads_ReadTheEvidenceOnce()
    {
        var bank = Add("PLAIN", TwoProvisions);
        await Save();

        (await FactReads(() => BankTopLineFacts.LoadProofs(Facts, [bank.Id]))).Should().Be(1);
        (await FactReads(() => BankTopLineFacts.LoadProofReadings(Facts, [bank.Id])))
            .Should()
            .Be(1);
        // The three parts, then the evidence.
        (await FactReads(() => BankTopLineFacts.Load(Facts, Concepts, bank.Id)))
            .Should()
            .Be(2);
    }

    [Fact]
    public async Task Loads_ACancelledCaller_ReadNothing()
    {
        var bank = Add("PLAIN", TwoProvisions);
        await Save();
        var cancelled = new CancellationToken(canceled: true);

        var reads = await FactReads(async () =>
        {
            await FluentActions
                .Awaiting(() => BankTopLineFacts.LoadProofs(Facts, [bank.Id], cancelled))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            await FluentActions
                .Awaiting(() => BankTopLineFacts.LoadProofReadings(Facts, [bank.Id], cancelled))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            return 0;
        });

        reads.Should().Be(0);
    }

    [Fact]
    public async Task Components_WithProvisionLines_SerializeAsThePartsWithoutThem()
    {
        var bank = Add("PLAIN", TwoProvisions);
        await Save();
        var loaded = await BankTopLineFacts.Load(Facts, Concepts, bank.Id);
        // Only the parts differ from a caller's own, so emptying them leaves the lines as the one difference.
        var emptied = loaded with
        {
            NetInterestIncome = [],
            NoninterestIncome = [],
            InterestExpense = [],
        };
        emptied.ProvisionLines.Should().NotBeEmpty();

        JsonSerializer
            .Serialize(emptied)
            .Should()
            .Be(JsonSerializer.Serialize(new BankTopLineFacts.Components([], [], [])));
    }

    // Every column a reader could date, source or stamp the line by, against the row itself.
    private async Task ShouldBeAsStored(IReadOnlyList<(string Tag, FinancialFact Fact)> lines)
    {
        var ids = lines.Select(line => line.Fact.Id).ToList();
        ids.Should().OnlyHaveUniqueItems();
        var stored = await DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(f => ids.Contains(f.Id))
            .Select(f => new { f.FinancialConcept.Tag, Fact = f })
            .ToListAsync();

        lines
            .Select(line => Row(line.Tag, line.Fact))
            .Should()
            .BeEquivalentTo(stored.Select(row => Row(row.Tag, row.Fact)));
        lines
            .Should()
            .OnlyContain(line => line.Fact.DocumentId != null && line.Fact.WorkedOutFrom == null);

        static object Row(string tag, FinancialFact f) =>
            new
            {
                tag,
                f.Id,
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.DocumentId,
                f.AccessionNumber,
                f.Form,
                f.FiledDate,
                f.PeriodType,
                f.PeriodStart,
                f.PeriodEnd,
                f.FiscalYear,
                f.FiscalPeriod,
                f.Unit,
                f.Value,
                f.Source,
            };
    }

    private static (string, DateOnly, DateOnly, DateOnly, decimal) Stated(FinancialFact f) =>
        (f.AccessionNumber, f.FiledDate, f.PeriodStart, f.PeriodEnd, f.Value);

    private static string Tag(string line) => RecordedBankQuarters.Tags[line];

    private async Task<int> FactReads<T>(Func<Task<T>> load)
    {
        _log.FactReads = 0;
        await load();
        return _log.FactReads;
    }

    private EquityIssuer Add(string ticker, string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Bancorp"
        );
        DbContext.Add(issuer);
        var documents = new Dictionary<string, Document>();
        foreach (var (tag, fact) in RecordedBankQuarters.Read(rows))
        {
            if (!documents.TryGetValue(fact.AccessionNumber, out var document))
            {
                document = FactDocumentSeed.Filing(issuer, fact.Form, "Statements of income");
                document.AccessionNumber = fact.AccessionNumber;
                document.ReportingDate = fact.FiledDate;
                document.ReportingForDate = fact.PeriodEnd;
                documents.Add(fact.AccessionNumber, document);
                DbContext.Add(document);
            }
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = Concept(tag);
            fact.Document = document;
            DbContext.Add(fact);
        }
        return issuer;
    }

    private FinancialConcept Concept(string tag)
    {
        var concept = DbContext.Set<FinancialConcept>().Local.SingleOrDefault(c => c.Tag == tag);
        if (concept == null)
            DbContext.Add(
                concept = new()
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        return concept;
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        // Without statistics on a freshly filled table the loads' plans can run past the command timeout.
        await DbContext.Database.ExecuteSqlRawAsync("ANALYZE");
    }

    private sealed class ReadLog : DbCommandInterceptor
    {
        public int FactReads { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("FROM \"FinancialFact\"", StringComparison.Ordinal))
                FactReads++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
