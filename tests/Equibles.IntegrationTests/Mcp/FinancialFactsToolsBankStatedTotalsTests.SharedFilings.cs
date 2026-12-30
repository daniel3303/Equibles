using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Mcp;

public partial class FinancialFactsToolsBankStatedTotalsTests
{
    private const string ComponentAccession = "0000000001-20-000001";
    private const string ComponentFiled = "2020-03-03";
    private const string ReleaseAccession = "0000000001-20-000002";
    private const string ReleaseFiled = "2020-02-20";
    private const string ComponentFacts =
        ComponentAccession
        + " 10-K "
        + ComponentFiled
        + " 2018-01-01 2018-12-31 2018 FY NII=129612 NONII=2655 ALT=56754 GROSS=151264 IE=21652"
        + " AFTER=124164 PROV2=5448 COST=125977 OPINC=54941 NI=46255 TAX=8686";
    private static readonly DateOnly ComponentDay = new(2020, 3, 3);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RevenueReaders_AHeldSharedStatementCannotSupplyItsComponentAsRevenue(
        bool omitGrossAndExpense,
        bool omitOtherIncome
    )
    {
        await SeedOrdinaryBank();
        var (issuer, statement) = await SeedComponentFiling(
            ComponentColumn(omitGrossAndExpense, omitOtherIncome)
        );
        var ordinary = await Reads
            .Set<EquityIssuer>()
            .SingleAsync(row => row.Name == "PLAIN Bancorp");
        var repository = new ReportedFinancialStatementRepository(DbContext);
        var document = statement.Document;
        using var assertions = new AssertionScope();

        (await ReadableIncome()).Should().Be(1);
        AssertFullRevenue(await ReadComponentRevenue(issuer));

        await AddSharedCopy(document);
        (await ReadableIncome()).Should().Be(0);
        AssertNoComponent(await ReadComponentRevenue(issuer), "the cover is unproved");

        // A pending parser attempt can delete the legacy rows before the cover is available.
        var parser = new ReportedStatementsParseService(repository, Substitute.For<IFileManager>());
        (await parser.Parse(document, CancellationToken.None)).Should().Be(0);
        DbContext.Entry(statement).State = EntityState.Detached;
        await Save();
        var stored = Reads
            .Set<ReportedFinancialStatement>()
            .Where(row => row.DocumentId == document.Id);
        (await stored.AnyAsync()).Should().BeFalse();
        document
            .ReportedStatementsOwnershipKey.Should()
            .Be(ReportedStatementOwnership.AwaitingCover);
        AssertNoComponent(
            await ReadComponentRevenue(issuer),
            "the pending parser deleted the rows"
        );

        await new IssuerCoverStatementRepository(DbContext).Upsert(
            new IssuerCoverStatement
            {
                DocumentId = document.Id,
                EquityIssuerId = issuer.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                RegistrantRole = FilingRegistrantRole.Filer,
            },
            CancellationToken.None
        );
        var key = await repository.GetOwnership(document).Select(row => row.Key).SingleAsync();
        key.Should().NotBeNullOrEmpty();
        (await ReadableIncome()).Should().Be(0);
        AssertNoComponent(
            await ReadComponentRevenue(issuer),
            "the filer still awaits a fresh stamp"
        );

        document.ReportedStatementsOwnershipKey = key;
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        await Save();
        (await stored.AnyAsync()).Should().BeFalse();
        var completed = await ReadComponentRevenue(issuer);
        if (omitGrossAndExpense || omitOtherIncome)
        {
            completed.Amount.Should().Be(132_267_000m);
            completed.Reads.Should().OnlyContain(read => read.Contains("$132,267,000"));
        }
        else
            AssertNoComponent(completed, "the filed figures independently rule out the sum");

        statement.OwnershipKey = key;
        DbContext.Add(statement);
        await Save();
        (await ReadableIncome()).Should().Be(1);
        AssertFullRevenue(await ReadComponentRevenue(issuer));

        statement.OwnershipKey = ReportedStatementOwnership.AwaitingCover;
        await Save();
        (await ReadableIncome()).Should().Be(0);
        AssertNoComponent(
            await ReadComponentRevenue(issuer),
            "the stored statement still has a stale key"
        );

        statement.OwnershipKey = key;
        document.ReportedStatementsParseAttempts = 1;
        await Save();
        (await ReadableIncome()).Should().Be(0);
        AssertNoComponent(await ReadComponentRevenue(issuer), "the current parse attempt failed");
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        await Save();

        (await Facts().GetFinancialFact("TOTAL", "noninterest-income"))
            .Should()
            .Contain("$2,655,000");
        (await Facts().GetFinancialFact("PLAIN", "revenue")).Should().Contain("$162,028,000");

        (await StatementReads(ordinary.Id)).Should().Be(0);
        (await StatementReads(issuer.Id)).Should().Be(1);
        (await StatementReads(issuer.Id, ordinary.Id)).Should().Be(1);

        Task<int> ReadableIncome() =>
            new StatementFactRepository(Reads)
                .GetReportedStatements()
                .CountAsync(row =>
                    row.DocumentId == document.Id && row.Kind == ReportedStatementKind.Income
                );

        async Task<int> StatementReads(params Guid[] issuers)
        {
            _commands.Texts.Clear();
            await BankTopLineFacts.LoadProofs(new StatementFactRepository(Reads), issuers);
            return _commands.Texts.Count(text => text.Contains("\"ReportedFinancialStatement\""));
        }
    }

    [Theory]
    [InlineData("REV=207", "$207,000", false)]
    [InlineData("REV=207", "$207,000", true)]
    [InlineData("FEE=50252", "$50,252,000", false)]
    [InlineData("FEE=50252", "$50,252,000", true)]
    public async Task RevenueReaders_AHeldFilingCannotFallBackToItsSmallRevenueTag(
        string tag,
        string suspect,
        bool omitOtherIncome
    )
    {
        // Seed the two raw revenue tags separately so neither one masks the other.
        var (issuer, statement) = await SeedComponentFiling(
            ComponentColumn(false, omitOtherIncome) + " " + tag
        );
        await AddSharedCopy(statement.Document);
        var readable = new StatementFactRepository(Reads).GetReportedStatements();
        (await readable.AnyAsync()).Should().BeFalse();
        var revenue = await ReadComponentRevenue(issuer);
        var concept = Concept(RecordedBankQuarters.Tags[tag.Split('=')[0]]);
        var raw = await new StatementFactRepository(Reads)
            .GetAll()
            .SingleAsync(fact =>
                fact.EquityIssuerId == issuer.Id
                && fact.AccessionNumber == ComponentAccession
                && fact.FinancialConceptId == concept.Id
            );
        raw.Value.Should().Be(tag.StartsWith("REV") ? 207_000m : 50_252_000m);
        using var assertions = new AssertionScope();
        revenue.Amount.Should().BeNull();
        AssertNoComponent(revenue, "the only income statement is held");
        revenue.Reads.Should().NotContain(read => read.Contains(suspect));
    }

    [Fact]
    public async Task RevenueReaders_AReadableComponentWithoutAProvenTotalDoesNotPromoteTheSmallTag()
    {
        var (issuer, statement) = await SeedComponentFiling(
            ComponentColumn(false, true) + " REV=207"
        );
        var payload = JsonSerializer.Deserialize<ReportedStatementPayload>(statement.Payload);
        // The labels still identify the component, but the pretax line cannot verify the total.
        payload.Rows.Single(row => row.Concept == "OperatingIncomeLoss").Values[0] += 1m;
        statement.Payload = JsonSerializer.Serialize(payload);
        await Save();

        var revenue = await ReadComponentRevenue(issuer);
        revenue.Amount.Should().BeNull();
        revenue.Reads.Should().NotContain(read => read.Contains("$207,000"));
    }

    [Fact]
    public async Task RevenueReaders_AHeldFilingWithUnlinkedFactsLeavesTheSameAccessionsPeerAlone()
    {
        var (issuer, statement) = await SeedComponentFiling(ComponentColumn(false, true));
        var peer = AddFacts(
            "PEER",
            ComponentColumn(false, true).Replace("NONII=2655", "NONII=56754")
        );
        await AddSharedCopy(statement.Document, peer);
        await DbContext
            .Set<FinancialFact>()
            .Where(fact => fact.EquityIssuerId == issuer.Id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(fact => fact.DocumentId, (Guid?)null)
            );

        var comparison = await Facts()
            .CompareFinancialFact(["TOTAL", "PEER"], "revenue", 2018, "FY");
        comparison.Should().Contain("$186,366,000").And.NotContain("$132,267,000");
        (await ReadBankRevenue(issuer, ComponentDay)).Should().BeEmpty();
        (await ReadBankRevenue(peer, ComponentDay))
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(186_366_000m);
    }

    [Theory]
    [InlineData(2_655)]
    [InlineData(56_754)]
    public async Task RevenueReaders_AnEarlierReleaseKeepsOnlyAnIndependentPair(int other)
    {
        // All of the annual filing's recorded arithmetic is present. It independently refuses
        // the annual component, even while the statement is unreadable.
        var release =
            $"{ReleaseAccession} 8-K {ReleaseFiled} 2018-01-01 2018-12-31 2018 FY "
            + $"NII=129612 NONII={other}";
        var (issuer, statement) = await SeedComponentFiling(ComponentFacts + "\n" + release);
        var peer = AddFacts("PEER", release);
        await AddSharedCopy(statement.Document);
        var facts = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var raw = await facts
            .GetAll()
            .SingleAsync(row =>
                row.EquityIssuerId == issuer.Id
                && row.AccessionNumber == ComponentAccession
                && row.FinancialConcept.Tag == "NoninterestIncome"
            );
        var proof = (await BankTopLineFacts.LoadProofs(facts, [issuer.Id]))[issuer.Id];
        proof
            .RevenueNoninterest(raw)
            .Should()
            .BeNull("the held 10-K component has already dropped");

        var earlier = ComponentDay.AddDays(-1);
        var before = (await ReadBankRevenue(issuer, earlier)).Should().ContainSingle().Which;
        before.AccessionNumber.Should().Be(ReleaseAccession);
        before.Value.Should().Be((129_612m + other) * 1_000m);
        var independent = (await ReadBankRevenue(peer, ComponentDay))
            .Should()
            .ContainSingle()
            .Which;
        independent.AccessionNumber.Should().Be(ReleaseAccession);
        independent.Value.Should().Be(before.Value);

        using var assertions = new AssertionScope();
        foreach (var original in new[] { false, true })
        {
            var selected = await ReadBankRevenue(issuer, ComponentDay, original);
            if (other == 2_655)
            {
                selected.Should().BeEmpty();
                (await Facts().GetFinancialFact("TOTAL", "revenue", asOriginallyReported: original))
                    .Should()
                    .NotContain("$132,267,000");
            }
            else
                selected
                    .Should()
                    .ContainSingle()
                    .Which.Should()
                    .Match<FinancialFact>(row =>
                        row.Value == 186_366_000m
                        && row.AccessionNumber == ReleaseAccession
                        && row.FiledDate == before.FiledDate
                    );
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevenueReaders_NonconfirmingOrDuplicateStatementsCannotProveTheTotal(
        bool duplicate
    )
    {
        var (issuer, statement) = await SeedComponentFiling(ComponentFacts);
        if (duplicate)
        {
            var second = (ReportedFinancialStatement)
                DbContext.Entry(statement).CurrentValues.ToObject();
            second.Id = Guid.NewGuid();
            second.RoleUri = "second-operations-statement";
            DbContext.Add(second);
        }
        else
        {
            var payload = JsonSerializer.Deserialize<ReportedStatementPayload>(statement.Payload);
            payload.Rows.Single(row => row.Concept == "OtherIncome").IsTotal = false;
            statement.Payload = JsonSerializer.Serialize(payload);
        }
        await Save();
        (await new StatementFactRepository(Reads).GetReportedStatements().CountAsync())
            .Should()
            .Be(duplicate ? 2 : 1);
        AssertNoComponent(
            await ReadComponentRevenue(issuer),
            "a readable row must prove the total"
        );
    }

    [Fact]
    public async Task RevenueReaders_AHeldStatementKeepsAnOrdinaryPairWithinRounding()
    {
        // This variant replaces the component with the whole noninterest line, less one dollar.
        var (issuer, statement) = await SeedComponentFiling(
            ComponentColumn(false, true)
                .Replace("NONII=2655", "NONII=56754", StringComparison.Ordinal)
        );
        await DbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.DocumentId == statement.DocumentId
                && fact.FinancialConcept.Tag == "NoninterestIncome"
            )
            .ExecuteUpdateAsync(setters => setters.SetProperty(fact => fact.Value, 56_753_999m));
        await AddSharedCopy(statement.Document);

        (await ReadBankRevenue(issuer, ComponentDay))
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(186_365_999m);
    }

    [Fact]
    public async Task RevenueReaders_SharedWashingtonFederalAnnualKeepsItsReconciledTotal()
    {
        var issuer = AddFacts("WAFD", RecordedBankQuarters.WashingtonFederal);
        const string accession = "0001193125-10-261986";
        var filed = new DateOnly(2010, 11, 16);
        var periodEnd = new DateOnly(2010, 9, 30);
        issuer.Cik = "936528";
        var document = FactDocumentSeed.Filing(issuer, DocumentType.TenK, "Annual filing");
        document.AccessionNumber = accession;
        document.ReportingDate = filed;
        document.ReportingForDate = periodEnd;
        DbContext.Add(document);
        await Save();
        await AddSharedCopy(document);
        var annualColumn = RecordedBankQuarters
            .Read(RecordedBankQuarters.WashingtonFederal)
            .Where(item =>
                item.Fact.AccessionNumber == accession && item.Fact.PeriodEnd == periodEnd
            )
            .ToList();
        BankSumProof
            .ComponentStatementAccessions(annualColumn)
            .Should()
            .Contain(candidate => candidate.Accession == accession);
        var amounts = annualColumn.ToDictionary(item => item.Tag, item => item.Fact.Value);
        decimal Amount(string tag) => amounts[RecordedBankQuarters.Tags[tag]];
        (Amount("GROSS") - Amount("IE")).Should().Be(Amount("NII"));
        (Amount("AFTER") + Amount("PROV")).Should().Be(Amount("NII"));
        (Amount("PRETAX") + Amount("COST") + Amount("PROV") - Amount("PROPERTY"))
            .Should()
            .Be(514_889_000m);
        (
            await new ReportedFinancialStatementRepository(DbContext)
                .GetOwnership(document)
                .Select(state => state.RequiresProof)
                .SingleAsync()
        )
            .Should()
            .BeTrue();
        (await ReadBankRevenue(issuer, filed, year: 2010))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFact>(row =>
                row.Value == 514_889_000m && row.AccessionNumber == accession
            );
    }

    private static string ComponentColumn(bool omitGrossAndExpense, bool omitOtherIncome)
    {
        // The reduced columns deliberately omit evidence from the recorded fixture.
        var column = ComponentFacts;
        if (omitGrossAndExpense)
            column = column.Replace(" GROSS=151264 IE=21652", "", StringComparison.Ordinal);
        return omitOtherIncome
            ? column.Replace(" ALT=56754", "", StringComparison.Ordinal)
            : column;
    }

    private async Task<(
        EquityIssuer Issuer,
        ReportedFinancialStatement Statement
    )> SeedComponentFiling(string facts)
    {
        var issuer = AddFacts("TOTAL", facts);
        issuer.Cik = "1";
        var recorded = ComponentStatement(ComponentAccession, ComponentFiled, 129612) with
        {
            PeriodEnd = new DateOnly(2018, 12, 31),
        };
        var statement = AddStatement(issuer, recorded);
        var document = statement.Document;
        document.XbrlContent = document.Content;
        document.ReportedStatementsContent = document.Content;
        document.ReportedStatementsStatus = XbrlCaptureStatus.Captured;
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        foreach (
            var fact in DbContext
                .Set<FinancialFact>()
                .Local.Where(row =>
                    row.EquityIssuerId == issuer.Id && row.AccessionNumber == ComponentAccession
                )
        )
            fact.Document = document;
        await Save();
        return (issuer, statement);
    }

    private async Task AddSharedCopy(Document document, EquityIssuer other = null)
    {
        if (other == null)
        {
            other = EquityIssuerSeed.Create(Ticker: "MEMBER", Name: "Other registrant", Cik: "2");
            DbContext.Add(other);
        }
        var copy = FactDocumentSeed.Filing(other, document.DocumentType, "Other registrant");
        copy.AccessionNumber = document.AccessionNumber;
        copy.ReportingDate = document.ReportingDate;
        copy.ReportingForDate = document.ReportingForDate;
        DbContext.Add(copy);
        await Save();
    }

    private async Task<(string[] Reads, decimal? Amount)> ReadComponentRevenue(EquityIssuer issuer)
    {
        var asOf = (await ReadBankRevenue(issuer, ComponentDay)).SingleOrDefault();
        return (
            [
                await Facts().GetFinancialFact("TOTAL", "revenue"),
                await Facts().GetFinancialFact("TOTAL", "revenue", asOriginallyReported: true),
                await Facts().CompareFinancialFact(["TOTAL"], "revenue", 2018, "FY"),
                await Statements()
                    .GetFinancialStatement("TOTAL", "income", 2018, "FY", ComponentFiled),
                await Statements().GetFinancialStatement("TOTAL", "income", 2018, "FY"),
            ],
            asOf?.Value
        );
    }

    private async Task<List<FinancialFact>> ReadBankRevenue(
        EquityIssuer issuer,
        DateOnly day,
        bool original = false,
        int year = 2018
    )
    {
        var repository = new StatementFactRepository(Reads).KnownOn(day);
        var concepts = new FinancialConceptRepository(Reads);
        return (
            await BankRevenueSeries.Read(
                repository,
                await BankTopLineFacts.Load(repository, concepts, issuer.Id),
                await concepts.Resolve([FactTaxonomy.UsGaap], ["Revenues"]),
                ComparableRevenueTotals.None,
                issuer.Id,
                firstFiled: null,
                asOriginallyReported: original
            )
        )
            .Where(row => row.FiscalYear == year && row.FiscalPeriod == SecFiscalPeriod.FullYear)
            .ToList();
    }

    private static void AssertNoComponent((string[] Reads, decimal? Amount) result, string reason)
    {
        result.Amount.Should().NotBe(132_267_000m, reason).And.NotBe(186_366_000m, reason);
        result
            .Reads.Should()
            .NotContain(
                read => read.Contains("$132,267,000") || read.Contains("$186,366,000"),
                reason
            );
    }

    private static void AssertFullRevenue((string[] Reads, decimal? Amount) result)
    {
        result.Amount.Should().Be(186_366_000m);
        result.Reads.Should().OnlyContain(read => read.Contains("$186,366,000"));
    }
}
