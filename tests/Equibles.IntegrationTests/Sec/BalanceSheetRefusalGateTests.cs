using System.Reflection;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;
using MediaFile = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The refusal gate over complete imports: raw Company Facts and filing-XBRL fills through the evaluator, the quality
/// filter's vote and storage, for the recorded filings of Sec/Fixtures/README.md and small made-up filers. The
/// survivors and the ledger must not depend on which lane lands first or how often a lane replays.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class BalanceSheetRefusalGateTests : IAsyncLifetime
{
    private const string Debt = "LongTermDebt";
    private const string Inventory = "InventoryNet";
    private const string Outvoted = nameof(BalanceSheetRule.OutvotedByOtherFilings);
    private const string AboveOwnTotal = nameof(BalanceSheetRule.LineAboveOwnTotal);

    private static readonly DateOnly YearEnd = new(2025, 12, 31);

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

    // AIOS's 6-K fill tags a note's figure as its debt beside totals its annual report vouches for; Universe's 20-F is a
    // thousand-fold off filings of both lanes, which the import's vote settles for one series.
    [Theory]
    [InlineData(
        "companyfacts-aios-tech-balance-sheet.json",
        "filing-xbrl-aios-tech-6k-0001213900-26-101658.json"
    )]
    [InlineData(
        "companyfacts-universe-pharmaceuticals-balance-sheet.json",
        "filing-xbrl-universe-pharmaceuticals-6k-0001213900-26-082789.json"
    )]
    public async Task CompanyFactsAndFillLane_EitherOrder_StoreTheSameSurvivorsAndRefusals(
        string companyFacts,
        string fill
    )
    {
        var importFirst = await SeedIssuer("FRST", "0001809616");
        await Import(importFirst, Recorded(companyFacts));
        await FillLane(importFirst, RecordedFill(fill));
        await Import(importFirst, Recorded(companyFacts));

        var fillFirst = await SeedIssuer("SCND", "0001809617");
        await FillLane(fillFirst, RecordedFill(fill));
        await Import(fillFirst, Recorded(companyFacts));

        var importFirstFacts = await Stored(importFirst);
        var importFirstRefusals = await Refusals(importFirst);
        (await Stored(fillFirst)).Should().BeEquivalentTo(importFirstFacts);
        (await Refusals(fillFirst)).Should().BeEquivalentTo(importFirstRefusals);
        importFirstRefusals.Should().NotBeEmpty();
        importFirstFacts
            .Should()
            .NotContain(fact => importFirstRefusals.Any(refusal => refusal.Fact == fact));
    }

    // Hill-Rom's FY2021 10-K tags its totals in millions as units beside a lease of 73,300,000: the totals go, the
    // lease, impossible beside them, is right and stays.
    [Fact]
    public async Task Import_HillRom_StoresTheLeaseAndRefusesTheTotals()
    {
        var issuer = await SeedIssuer("HRC", "0000047518");
        await Import(issuer, Recorded("companyfacts-hill-rom-balance-sheet.json"));

        var date = new DateOnly(2021, 9, 30);
        (await Stored(issuer))
            .Should()
            .Contain(fact =>
                fact.Tag == "OperatingLeaseLiability"
                && fact.Date == date
                && fact.Value == 73_300_000m
            )
            .And.NotContain(fact => fact.Tag == "Assets" && fact.Date == date);
        (await Refusals(issuer))
            .Where(refusal => refusal.Rule == nameof(BalanceSheetRule.TotalBelowOwnLine))
            .Select(refusal => (refusal.Fact.Tag, refusal.Fact.Value))
            .Should()
            .BeEquivalentTo([
                ("Assets", 4_999.1m),
                ("Liabilities", 3_119.4m),
                ("StockholdersEquity", 1_879.7m),
                ("LiabilitiesAndStockholdersEquity", 4_999.1m),
            ]);
    }

    // Solitron's 10-Qs repeat its debt a thousand-fold against one 10-K: the right figure survives the vote.
    [Fact]
    public async Task Import_Solitron_StoresTheAnnualReportsDebtAndRefusesTheThousandFoldOnes()
    {
        var issuer = await SeedIssuer("SODI", "0000091668");
        await Import(issuer, Recorded("companyfacts-solitron-balance-sheet.json"));

        (await Stored(issuer))
            .Where(fact => fact.Tag == Debt)
            .Should()
            .Contain(
                new StoredFact(Debt, new DateOnly(2026, 2, 28), "0001437749-26-018779", 3_765_000m)
            )
            .And.OnlyContain(fact => fact.Value < 1_000_000_000m);
        (await Refusals(issuer))
            .Should()
            .Contain(refusal =>
                refusal.Fact.Value == 3_684_000_000m && refusal.Rule == AboveOwnTotal
            );
    }

    [Fact]
    public async Task Import_Replayed_KeepsOneLedgerRowPerRefusalWithItsFirstRefusalTime()
    {
        var issuer = await SeedIssuer("HRC", "0000047518");
        await Import(issuer, Recorded("companyfacts-hill-rom-balance-sheet.json"));
        var first = await Ledger(issuer);

        await ForceReplay(issuer);
        await Import(issuer, Recorded("companyfacts-hill-rom-balance-sheet.json"));
        var second = await Ledger(issuer);

        first.Should().NotBeEmpty();
        second
            .Select(row => (row.Id, row.RefusedAt, row.Value, row.Rule, row.Evidence))
            .Should()
            .BeEquivalentTo(
                first.Select(row => (row.Id, row.RefusedAt, row.Value, row.Rule, row.Evidence))
            );
    }

    [Theory]
    [InlineData("10-KT", false)]
    [InlineData("10-KT", true)]
    [InlineData("10-QT", false)]
    [InlineData("10-QT", true)]
    public async Task Import_TransitionFormsRepaired_DebtStaysRefusedWhenJudgedAgain(
        string form,
        bool fullImport
    )
    {
        var issuer = await SeedIssuer("STUB", "0001000001");
        const decimal debt = 3_684_000_000m;
        var filed = YearEnd.AddDays(60);
        var amended = YearEnd.AddDays(90);
        Stated[] figures =
        [
            new(Debt, YearEnd, "report", debt, form, filed),
            new("Assets", YearEnd, "report", 25_940_000m, form, filed),
            new("Liabilities", YearEnd, "report", 6_137_000m, form, filed),
            new("StockholdersEquity", YearEnd, "report", 19_803_000m, form, filed),
            new("Assets", YearEnd, "amendment", 25_940_000m, form + "/A", amended),
            new("Liabilities", YearEnd, "amendment", 6_137_000m, form + "/A", amended),
            new("StockholdersEquity", YearEnd, "amendment", 19_803_000m, form + "/A", amended),
        ];

        await Import(issuer, CompanyFacts(figures.Select(f => f with { Form = "Other" })));
        var original = (await Ledger(issuer)).Single();
        original.Rule.Should().Be(AboveOwnTotal);
        original.Value.Should().Be(debt);
        var response = CompanyFacts(figures);
        await Import(issuer, response);

        // The repair updates the six surviving totals, leaving the refused line in the ledger.
        await using var db = _fixture.CreateDbContext();
        var rows = await db.Set<FinancialFact>()
            .AsNoTracking()
            .Where(f => f.EquityIssuerId == issuer.Id)
            .ToListAsync();
        rows.Should().HaveCount(6);
        rows.Select(f => (f.AccessionNumber, f.Form.DisplayName))
            .Should()
            .BeEquivalentTo(figures.Where(f => f.Tag != Debt).Select(f => (f.Accession, f.Form)));
        (await Ledger(issuer)).Single().Form.Should().Be(DocumentType.Other);

        if (fullImport)
        {
            await ForceReplay(issuer);
            await Import(issuer, response);
        }
        else
        {
            var gate = Gate();
            await using (await gate.Hold(issuer.Id, CancellationToken.None))
                await gate.JudgeFills(issuer.Id, [], CancellationToken.None);
        }

        (await Stored(issuer)).Should().NotContain(f => f.Tag == Debt);
        var replayed = (await Ledger(issuer)).Single();
        replayed.Id.Should().Be(original.Id);
        replayed.Rule.Should().Be(AboveOwnTotal);
        replayed.Form.DisplayName.Should().Be(fullImport ? form : "Other");
    }

    [Fact]
    public async Task Import_RefusedFacts_RecordTheirRuleEvidenceAndVersion()
    {
        var issuer = await SeedIssuer("BOTH", "0001000001");
        await Import(issuer, CompanyFacts(RefusedByBothRules()));

        var rows = (await Ledger(issuer)).Where(row => row.PeriodEnd == YearEnd).ToList();
        rows.Should()
            .OnlyContain(row =>
                row.AccessionNumber == "off"
                && row.Form == DocumentType.TenK
                && row.Source == FinancialFactSource.CompanyFacts
                && row.EvaluatorVersion == BalanceSheetEvaluator.Version
            );
        using var above = JsonDocument.Parse(
            rows.Single(row => row.Rule == AboveOwnTotal).Evidence
        );
        above
            .RootElement.GetProperty("refused")
            .GetProperty("value")
            .GetDecimal()
            .Should()
            .Be(5_000_000_000m);
        above
            .RootElement.GetProperty("against")
            .EnumerateArray()
            .Select(fact => fact.GetProperty("tag").GetString())
            .Should()
            .Contain("Assets");
        using var vote = JsonDocument.Parse(rows.Single(row => row.Rule == Outvoted).Evidence);
        var period = vote.RootElement.GetProperty("votes").EnumerateArray().Single();
        period.GetProperty("statedBy").GetInt32().Should().Be(1);
        period.GetProperty("outvotedBy").GetInt32().Should().Be(2);
        vote.RootElement.GetProperty("against")
            .EnumerateArray()
            .Select(fact => fact.GetProperty("accession").GetString())
            .Should()
            .Equal("right-1", "right-2");
        await using var verify = _fixture.CreateDbContext();
        (
            await verify
                .Set<BalanceSheetJudgementState>()
                .SingleAsync(state => state.EquityIssuerId == issuer.Id)
        )
            .EvaluatorVersion.Should()
            .Be(BalanceSheetEvaluator.Version);
    }

    // Each reason is a row of its own: when a later filing takes the evaluator's away, the vote's still holds.
    [Fact]
    public async Task Import_FigureBothRulesRefuseLosesOneReason_StaysRefusedForTheOther()
    {
        var issuer = await SeedIssuer("BOTH", "0001000001");
        await Import(issuer, CompanyFacts(RefusedByBothRules()));
        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(AboveOwnTotal, Outvoted);

        await Import(issuer, CompanyFacts([.. RefusedByBothRules(), .. Contradiction(YearEnd)]));

        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(Outvoted);
        (await Stored(issuer)).Should().NotContain(fact => fact.Value == 5_000_000_000m);
    }

    // The fill states the totals a thousand-fold larger, so nothing shows any more that the debt is the figure off: it
    // comes back from the ledger at once, and the replay the fill asks for reaches the same store.
    [Fact]
    public async Task FillLane_TakingAwayTheEvidence_RestoresTheRefusedFact()
    {
        var issuer = await SeedIssuer("LIFT", "0001000002");
        var facts = CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000_000m));
        await Import(issuer, facts);
        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(AboveOwnTotal);
        (await Stored(issuer)).Should().NotContain(fact => fact.Tag == Debt);

        await FillLane(issuer, Fill("6k", Contradiction(YearEnd)));

        var restored = await Stored(issuer);
        restored.Should().Contain(new StoredFact(Debt, YearEnd, "10k", 5_000_000_000m));
        (await Ledger(issuer)).Should().BeEmpty();

        await Import(issuer, facts);

        (await Stored(issuer)).Should().BeEquivalentTo(restored);
        (await Ledger(issuer)).Should().BeEmpty();
    }

    // Two 10-Qs outvote the 10-K that states the inventory right. A fill then vouches for the totals one of them cannot fit,
    // the evaluator refuses that one's inventory, and the vote counted again is a tie: the 10-K's figure comes back.
    [Fact]
    public async Task FillLane_ProvingTheMajorityWrong_RestoresTheOutvotedFigure()
    {
        var issuer = await SeedIssuer("VOTE", "0001000003");
        var facts = CompanyFacts([
            new(Inventory, YearEnd, "10k", 5_000_000m, "10-K", YearEnd.AddDays(60)),
            new(Inventory, YearEnd, "10q-1", 5_000_000_000m, "10-Q", YearEnd.AddDays(130)),
            new("Assets", YearEnd, "10q-1", 25_000_000m, "10-Q", YearEnd.AddDays(130)),
            new("StockholdersEquity", YearEnd, "10q-1", 18_000_000m, "10-Q", YearEnd.AddDays(130)),
            new(
                "LiabilitiesAndStockholdersEquity",
                YearEnd,
                "10q-1",
                25_000_000m,
                "10-Q",
                YearEnd.AddDays(130)
            ),
            new(Inventory, YearEnd, "10q-2", 5_000_000_000m, "10-Q", YearEnd.AddDays(220)),
        ]);
        await Import(issuer, facts);
        (await RulesOf(issuer, 5_000_000m)).Should().BeEquivalentTo(Outvoted);

        await FillLane(
            issuer,
            Fill(
                "6k",
                [
                    new("Assets", YearEnd, "6k", 25_000_000m, "6-K", YearEnd.AddDays(250)),
                    new(
                        "StockholdersEquity",
                        YearEnd,
                        "6k",
                        18_000_000m,
                        "6-K",
                        YearEnd.AddDays(250)
                    ),
                ]
            )
        );
        await Import(issuer, facts);

        (await Stored(issuer))
            .Where(fact => fact.Tag == Inventory)
            .Should()
            .Contain(new StoredFact(Inventory, YearEnd, "10k", 5_000_000m))
            .And.NotContain(fact => fact.Accession == "10q-1");
        (await Ledger(issuer))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFactRefusal>(row =>
                row.AccessionNumber == "10q-1" && row.Rule == AboveOwnTotal
            );
    }

    // TRX Gold's 40-F tags the current portion of its borrowings to the unit in a statement rounded to thousands:
    // rounding proves nothing, so the figure is stored and counted as a suspicion.
    [Fact]
    public async Task FillLane_FigureOffItsStatementsRounding_StoresItAndCountsTheSuspicion()
    {
        var issuer = await SeedIssuer("TRX", "0001173643");
        await FillLane(issuer, RecordedFill("filing-xbrl-trx-gold-6k-0001171843-26-004688.json"));
        await FillLane(issuer, RecordedFill("filing-xbrl-trx-gold-40f-0001171843-26-007750.json"));

        (await Stored(issuer))
            .Should()
            .Contain(
                new StoredFact(
                    "CurrentPortionOfLongtermBorrowings",
                    new DateOnly(2026, 8, 31),
                    "0001171843-26-007750",
                    416m
                )
            );
        (await Ledger(issuer)).Should().BeEmpty();
        await using var verify = _fixture.CreateDbContext();
        (
            await verify
                .Set<BalanceSheetJudgementState>()
                .SingleAsync(state => state.EquityIssuerId == issuer.Id)
        )
            .Suspected.Should()
            .BePositive();
    }

    // No lane brings an exchange disclosure back once deleted, so the rules neither judge it nor read it: its
    // impossible debt stays, and its total assets, a thousand-fold above the filings', lift no refusal.
    [Fact]
    public async Task AnyLane_ExchangeDisclosureTheRulesWouldRefuse_KeepsItAndReadsNoEvidenceInIt()
    {
        var issuer = await SeedIssuer("DISC", "0001000004");
        var earlier = YearEnd.AddYears(-1);
        List<Stated> disclosed =
        [
            .. Vouched("disclosure", earlier, debt: 5_000_000_000m),
            .. Contradiction(YearEnd),
        ];
        await Store(issuer, FinancialFactSource.ExchangeDisclosure, disclosed);
        var facts = CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000_000m));

        await FillLane(issuer, Fill("other-6k", OwnSheet("other-6k", earlier, debt: 5_000_000m)));
        await Import(issuer, facts);
        await ForceReplay(issuer);
        await Import(issuer, facts);
        await FillLane(issuer, Fill("last-6k", OwnSheet("last-6k", earlier, debt: 5_000_000m)));

        (await Stored(issuer, FinancialFactSource.ExchangeDisclosure))
            .Should()
            .BeEquivalentTo(disclosed.Select(fact => Fact(fact)));
        (await Refusals(issuer))
            .Should()
            .BeEquivalentTo([
                (new StoredFact(Debt, YearEnd, "10k", 5_000_000_000m), AboveOwnTotal),
            ]);
    }

    // A fill stored before facts carried a source is labelled Company Facts, which never states it: its refusal
    // outlives every import, and the fact comes back once the evidence goes.
    [Fact]
    public async Task Import_RefusedFactOfAFilingItLeavesOut_KeepsTheRefusalAndRestoresTheFactOnceLifted()
    {
        var issuer = await SeedIssuer("OLD", "0001000012");
        await Store(
            issuer,
            FinancialFactSource.CompanyFacts,
            OwnSheet("old-6k", YearEnd, debt: 5_000_000_000m)
        );
        var totals = Vouched("10k", YearEnd, debt: 0m).Where(fact => fact.Tag != Debt).ToList();

        await Import(issuer, CompanyFacts(totals));
        await ForceReplay(issuer);
        await Import(issuer, CompanyFacts(totals));

        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(AboveOwnTotal);
        (await Stored(issuer)).Should().NotContain(fact => fact.Tag == Debt);

        await ForceReplay(issuer);
        await Import(issuer, CompanyFacts([.. totals, .. Contradiction(YearEnd)]));

        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEmpty();
        (await Stored(issuer))
            .Should()
            .Contain(new StoredFact(Debt, YearEnd, "old-6k", 5_000_000_000m));
    }

    // The vote that refused a filing's figure is not counted again once Company Facts drops the filing.
    [Fact]
    public async Task Import_OutvotedFilingDropsOutOfCompanyFacts_StaysRefused()
    {
        var issuer = await SeedIssuer("DROP", "0001000013");
        await Import(issuer, CompanyFacts(RefusedByBothRules()));
        var refusals = await Refusals(issuer);

        await ForceReplay(issuer);
        await Import(
            issuer,
            CompanyFacts(RefusedByBothRules().Where(fact => fact.Accession != "off").ToList())
        );

        (await Refusals(issuer)).Should().BeEquivalentTo(refusals);
        (await Stored(issuer))
            .Should()
            .NotContain(fact => fact.Tag == Debt && fact.Accession == "off");
    }

    // A fact another source has stored under the key meanwhile stays, and the restored one yields to it.
    [Fact]
    public async Task FillLane_RestoringAFactWhoseKeyAnotherSourceHolds_KeepsTheStoredOne()
    {
        var issuer = await SeedIssuer("HELD", "0001000005");
        await Import(issuer, CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000_000m)));
        var printed = new Stated(Debt, YearEnd, "10k", 5_000_000m, "10-K", YearEnd.AddDays(60));
        await Store(issuer, FinancialFactSource.ReportedStatement, [printed]);

        await FillLane(issuer, Fill("6k", Contradiction(YearEnd)));

        (await Ledger(issuer)).Should().BeEmpty();
        (await Stored(issuer)).Where(fact => fact.Tag == Debt).Should().Equal(Fact(printed));
    }

    [Fact]
    public async Task FillLane_RefusalKeyHeldByAnotherSource_KeepsItsLedgerAndTheExistingFact()
    {
        var issuer = await SeedIssuer("LEDGER", "0001000018");
        var facts = Vouched("10k", YearEnd, debt: 5_000_000_000m);
        await Import(issuer, CompanyFacts(facts));
        var original = (await Ledger(issuer)).Should().ContainSingle().Subject;
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactRefusal>()
                .Where(row => row.Id == original.Id)
                .ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.Source, FinancialFactSource.ReportedStatement)
                        .SetProperty(row => row.Evidence, "{}")
                );
        var debt = facts.Single(fact => fact.Tag == Debt && fact.Accession == "10k");
        await Store(issuer, FinancialFactSource.FilingXbrl, [debt]);

        await FillLane(issuer, Fill("6k", OwnSheet("6k", YearEnd.AddYears(-1), debt: 5_000_000m)));

        var ledger = (await Ledger(issuer)).Should().ContainSingle().Subject;
        ledger.Id.Should().Be(original.Id);
        ledger.Source.Should().Be(FinancialFactSource.ReportedStatement);
        ledger.Evidence.Should().Be("{}");
        (await Stored(issuer, FinancialFactSource.FilingXbrl)).Should().Contain(Fact(debt));
    }

    [Fact]
    public async Task FillLane_RestoringAFactWhoseDocumentIsGone_RestoresItWithoutTheLink()
    {
        var issuer = await SeedIssuer("GONE", "0001000006");
        await Import(issuer, CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000_000m)));
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactRefusal>()
                .Where(row => row.EquityIssuerId == issuer.Id)
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(row => row.DocumentId, Guid.NewGuid())
                );

        await FillLane(issuer, Fill("6k", Contradiction(YearEnd)));

        await using var verify = _fixture.CreateDbContext();
        var restored = await verify
            .Set<FinancialFact>()
            .SingleAsync(fact =>
                fact.EquityIssuerId == issuer.Id && fact.FinancialConcept.Tag == Debt
            );
        restored.Value.Should().Be(5_000_000_000m);
        restored.DocumentId.Should().BeNull();
    }

    // The extraction of a 6-K keeps the debt its own totals, which another filing states alike, make impossible out
    // of the store, and stores the rest.
    [Fact]
    public async Task Extract_FillTheGateRefuses_StoresTheFilingWithoutIt()
    {
        var issuer = await SeedIssuer("WIRE", "0001000007");
        await Import(issuer, CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000m)));

        await Extract(issuer, "6k", OwnSheet("6k", YearEnd, debt: 5_000_000_000m));

        (await Stored(issuer, FinancialFactSource.FilingXbrl))
            .Select(fact => fact.Tag)
            .Should()
            .BeEquivalentTo([
                "Assets",
                "Liabilities",
                "StockholdersEquity",
                "LiabilitiesAndStockholdersEquity",
            ]);
        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(AboveOwnTotal);
    }

    // Either lane waits for the other to leave the issuer, so neither judges half-written facts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lane_IssuerHeldByTheOtherLane_WritesNothingUntilItIsReleased(bool import)
    {
        var issuer = await SeedIssuer("LOCK", "0001000008");
        var facts = Vouched("10k", YearEnd, debt: 5_000_000m);
        var gate = Gate();
        var hold = await gate.Hold(issuer.Id, CancellationToken.None);

        var lane = import
            ? Import(issuer, CompanyFacts(facts))
            : Extract(issuer, "10k", OwnSheet("10k", YearEnd, debt: 5_000_000m));
        await WaitForLockedLane(lane);
        (await Stored(issuer)).Should().BeEmpty();
        await hold.DisposeAsync();
        await lane;

        (await Stored(issuer)).Should().NotBeEmpty();
    }

    // An import that claims its attempt after the gate read the issuer, and before the gate saves, has judged without
    // the fill: it must not record itself complete.
    [Fact]
    public async Task FillLane_AttemptClaimedWhileTheGateJudges_ReopensTheImportAndClearsTheAttempt()
    {
        var issuer = await SeedIssuer("RACE", "0001000009");
        await Import(issuer, CompanyFacts(Vouched("10k", YearEnd, debt: 5_000_000_000m)));
        var claim = new ClaimBeforeSave(_fixture, issuer.Id);

        await FillLane(issuer, Fill("6k", Contradiction(YearEnd)), claim);

        claim.Claimed.Should().BeTrue();
        await using var verify = _fixture.CreateDbContext();
        var status = await verify
            .Set<FinancialFactsSyncStatus>()
            .SingleAsync(row => row.EquityIssuerId == issuer.Id);
        status.ImporterVersion.Should().Be(0);
        status.ImportAttemptId.Should().BeNull();
    }

    // Fills stored before the evaluator existed are judged by the worker's sweep, once.
    [Fact]
    public async Task Sweep_FillsNoEvaluatorHasJudged_RefusesAndLeavesNobodyDue()
    {
        var issuer = await SeedIssuer("DUE", "0001000010");
        await Store(
            issuer,
            FinancialFactSource.FilingXbrl,
            Vouched("6k", YearEnd, debt: 5_000_000_000m)
        );
        var untouched = await SeedIssuer("NONE", "0001000011");
        await Store(
            untouched,
            FinancialFactSource.CompanyFacts,
            Vouched("10k", YearEnd, debt: 5_000_000m)
        );
        var gate = Gate();
        (await gate.IssuersDue(10, [], CancellationToken.None)).Should().Equal(issuer.Id);

        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>.Instance,
            ScopeFactory(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 1 })
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;

        (await RulesOf(issuer, 5_000_000_000m)).Should().BeEquivalentTo(AboveOwnTotal);
        (await Stored(issuer)).Should().NotContain(fact => fact.Tag == Debt);
        (await gate.IssuersDue(10, [], CancellationToken.None)).Should().BeEmpty();
    }

    // A filing whose debt stands far above totals another filing states alike, and whose debt at two dates two other
    // filings outvote.
    private static List<Stated> RefusedByBothRules() =>
        [
            .. Vouched("off", YearEnd, debt: 5_000_000_000m),
            new(Debt, YearEnd.AddYears(-1), "off", 4_000_000_000m, "10-K", YearEnd.AddDays(60)),
            new(Debt, YearEnd.AddYears(-1), "right-1", 4_000_000m, "10-Q", YearEnd.AddDays(130)),
            new(Debt, YearEnd, "right-1", 5_000_000m, "10-Q", YearEnd.AddDays(130)),
            new(Debt, YearEnd.AddYears(-1), "right-2", 4_000_000m, "10-Q", YearEnd.AddDays(220)),
            new(Debt, YearEnd, "right-2", 5_000_000m, "10-Q", YearEnd.AddDays(220)),
        ];

    // A 10-K's sheet, and a later 10-Q stating its totals alike.
    private static List<Stated> Vouched(string accession, DateOnly date, decimal debt) =>
        [
            new(Debt, date, accession, debt, "10-K", date.AddDays(60)),
            .. new[] { (accession, "10-K", 60), ("totals-10q", "10-Q", 120) }.SelectMany(filing =>
                new[]
                {
                    ("Assets", 25_000_000m),
                    ("Liabilities", 7_000_000m),
                    ("StockholdersEquity", 18_000_000m),
                    ("LiabilitiesAndStockholdersEquity", 25_000_000m),
                }.Select(total => new Stated(
                    total.Item1,
                    date,
                    filing.Item1,
                    total.Item2,
                    filing.Item2,
                    date.AddDays(filing.Item3)
                ))
            ),
        ];

    // The 10-K's sheet alone.
    private static List<Stated> OwnSheet(string accession, DateOnly date, decimal debt) =>
        Vouched(accession, date, debt).Where(fact => fact.Accession == accession).ToList();

    // Total assets a thousand-fold above what the other filings state.
    private static List<Stated> Contradiction(DateOnly date) =>
        [new("Assets", date, "6k", 25_000_000_000m, "6-K", date.AddDays(250))];

    private sealed record Stated(
        string Tag,
        DateOnly Date,
        string Accession,
        decimal Value,
        string Form,
        DateOnly Filed
    );

    private sealed record StoredFact(string Tag, DateOnly Date, string Accession, decimal Value);

    private static StoredFact Fact(Stated fact) =>
        new(fact.Tag, fact.Date, fact.Accession, fact.Value);

    // Claims an import attempt from another connection just before the gate saves.
    private sealed class ClaimBeforeSave(ParadeDbFixture fixture, Guid issuerId)
        : SaveChangesInterceptor
    {
        public bool Claimed { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await using var other = fixture.CreateDbContext();
            Claimed |=
                await other
                    .Set<FinancialFactsSyncStatus>()
                    .Where(row => row.EquityIssuerId == issuerId)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.ImportAttemptId, Guid.NewGuid()),
                        cancellationToken
                    ) == 1;
            return result;
        }
    }

    private BalanceSheetRefusalGate Gate(params IInterceptor[] interceptors) =>
        new(ScopeFactory(interceptors), NullLogger<BalanceSheetRefusalGate>.Instance);

    // Stores facts as another lane would have, past the gate.
    private async Task Store(
        EquityIssuer issuer,
        FinancialFactSource source,
        IReadOnlyCollection<Stated> facts
    )
    {
        var concepts = await Concepts(facts.Select(fact => ("us-gaap", fact.Tag)).Distinct());
        await using var context = _fixture.CreateDbContext();
        context.AddRange(
            facts.Select(fact => new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = concepts[("us-gaap", fact.Tag)],
                Unit = "USD",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = fact.Date,
                PeriodEnd = fact.Date,
                Value = fact.Value,
                FiscalYear = fact.Date.Year,
                Form = DocumentType.FromDisplayName(fact.Form),
                FiledDate = fact.Filed,
                AccessionNumber = fact.Accession,
                Source = source,
            })
        );
        await context.SaveChangesAsync();
    }

    // Runs the extraction of one captured 6-K stating these balances.
    private async Task Extract(EquityIssuer issuer, string accession, IReadOnlyList<Stated> facts)
    {
        var envelope = Encoding.UTF8.GetBytes(Envelope(issuer.Cik, facts));
        var documentId = Guid.NewGuid();
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Add(
                new Document
                {
                    Id = documentId,
                    EquityIssuerId = issuer.Id,
                    Content = File("primary-doc", [0x20]),
                    DocumentType = DocumentType.SixK,
                    ReportingDate = facts[0].Filed,
                    ReportingForDate = facts[0].Date,
                    AccessionNumber = accession,
                    XbrlStatus = XbrlCaptureStatus.Captured,
                    XbrlType = XbrlType.InlineIxbrl,
                    XbrlContent = File("xbrl-envelope", GzipCompressor.Compress(envelope)),
                    XbrlUncompressedSize = envelope.Length,
                }
            );
            await seed.SaveChangesAsync();
        }
        await using var context = _fixture.CreateDbContext();
        var document = await context
            .Set<Document>()
            .Include(row => row.Issuer)
            .Include(row => row.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .SingleAsync(row => row.Id == documentId);
        await Extraction().Extract(document, CancellationToken.None);

        static Equibles.Media.Data.Models.File File(string name, byte[] bytes) =>
            new()
            {
                Name = name,
                Extension = "bin",
                ContentType = "application/octet-stream",
                Size = bytes.Length,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
            };
    }

    private XbrlFactExtractionService Extraction()
    {
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .OpenRead(Arg.Any<MediaFile>())
            .Returns(call => new MemoryStream(
                call.Arg<MediaFile>().FileContent.Bytes,
                writable: false
            ));
        return new XbrlFactExtractionService(
            ScopeFactory(),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>.Instance
        );
    }

    private static string Envelope(string cik, IReadOnlyList<Stated> facts) =>
        $"""
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
                xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:us-gaap="http://fasb.org/us-gaap/2025">
            <body><div style="display:none"><ix:header><ix:resources>
            <xbrli:context id="Now"><xbrli:entity>
            <xbrli:identifier scheme="http://www.sec.gov/CIK">{cik}</xbrli:identifier></xbrli:entity>
            <xbrli:period><xbrli:instant>{facts[
                0
            ].Date:yyyy-MM-dd}</xbrli:instant></xbrli:period></xbrli:context>
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            </ix:resources></ix:header></div>
            {string.Concat(
                facts.Select(fact =>
                    $"<ix:nonFraction name=\"us-gaap:{fact.Tag}\" contextRef=\"Now\" unitRef=\"usd\" decimals=\"0\" scale=\"0\">{fact.Value}</ix:nonFraction>"
                )
            )}
            </body></html>
            """;

    // Returns once the lane waits on the issuer's lock, and fails when it gets past it.
    private async Task WaitForLockedLane(Task lane)
    {
        await using var context = _fixture.CreateDbContext();
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (
            !await context
                .Database.SqlQuery<bool>(
                    $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted) AS \"Value\""
                )
                .SingleAsync()
        )
        {
            lane.IsCompleted.Should().BeFalse("the issuer is held");
            DateTime.UtcNow.Should().BeBefore(deadline);
            await Task.Delay(50);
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
        await using var seed = _fixture.CreateDbContext();
        seed.Add(issuer);
        await seed.SaveChangesAsync();
        return issuer;
    }

    private static CompanyFactsResponse Recorded(string fixture) =>
        JsonConvert.DeserializeObject<CompanyFactsResponse>(Read(fixture));

    private static CompanyFactsResponse CompanyFacts(IEnumerable<Stated> facts) =>
        new()
        {
            Facts = new Dictionary<string, Dictionary<string, CompanyFactConcept>>
            {
                ["us-gaap"] = facts
                    .GroupBy(fact => fact.Tag)
                    .ToDictionary(
                        concept => concept.Key,
                        concept => new CompanyFactConcept
                        {
                            Units = new Dictionary<string, List<CompanyFactValue>>
                            {
                                ["USD"] =
                                [
                                    .. concept.Select(fact => new CompanyFactValue
                                    {
                                        End = fact.Date,
                                        Val = fact.Value,
                                        Accn = fact.Accession,
                                        Fy = fact.Date.Year,
                                        Fp = "FY",
                                        Form = fact.Form,
                                        Filed = fact.Filed,
                                    }),
                                ],
                            },
                        }
                    ),
            },
        };

    private static JObject RecordedFill(string fixture) => JObject.Parse(Read(fixture));

    private static JObject Fill(string accession, IReadOnlyList<Stated> facts) =>
        new()
        {
            ["accession"] = accession,
            ["form"] = facts[0].Form,
            ["filed"] = facts[0].Filed.ToString("yyyy-MM-dd"),
            ["facts"] = new JArray(
                facts.Select(fact => new JObject
                {
                    ["taxonomy"] = "us-gaap",
                    ["tag"] = fact.Tag,
                    ["unit"] = "USD",
                    ["date"] = fact.Date.ToString("yyyy-MM-dd"),
                    ["value"] = fact.Value,
                })
            ),
        };

    // What a raised importer version does to every issuer.
    private async Task ForceReplay(EquityIssuer issuer)
    {
        await using var context = _fixture.CreateDbContext();
        await context
            .Set<FinancialFactsSyncStatus>()
            .Where(row => row.EquityIssuerId == issuer.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ImporterVersion, 0));
    }

    private async Task Import(EquityIssuer issuer, CompanyFactsResponse response)
    {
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
    private async Task FillLane(
        EquityIssuer issuer,
        JObject filing,
        params IInterceptor[] interceptors
    )
    {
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

        var gate = Gate(interceptors);
        await using (await gate.Hold(issuer.Id, CancellationToken.None))
        {
            var verdict = await gate.JudgeFills(issuer.Id, fills, CancellationToken.None);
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

    private async Task<List<StoredFact>> Stored(
        EquityIssuer issuer,
        FinancialFactSource? source = null
    )
    {
        await using var verify = _fixture.CreateDbContext();
        return await verify
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuer.Id
                && fact.PeriodType == FactPeriodType.Instant
                && fact.DimensionsKey == ""
                && (source == null || fact.Source == source)
            )
            .Select(fact => new StoredFact(
                fact.FinancialConcept.Tag,
                fact.PeriodEnd,
                fact.AccessionNumber,
                fact.Value
            ))
            .ToListAsync();
    }

    private async Task<List<(StoredFact Fact, string Rule)>> Refusals(EquityIssuer issuer) =>
        (await Ledger(issuer))
            .Select(row =>
                (
                    new StoredFact(
                        row.FinancialConcept.Tag,
                        row.PeriodEnd,
                        row.AccessionNumber,
                        row.Value
                    ),
                    row.Rule
                )
            )
            .ToList();

    private async Task<List<string>> RulesOf(EquityIssuer issuer, decimal value) =>
        (await Ledger(issuer)).Where(row => row.Value == value).Select(row => row.Rule).ToList();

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

    private IServiceScopeFactory ScopeFactory(params IInterceptor[] interceptors)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = _fixture.CreateDbContext(options =>
                    options.AddInterceptors(interceptors)
                );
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
                    .GetService(typeof(EquityListingRepository))
                    .Returns(new EquityListingRepository(context));
                provider
                    .GetService(typeof(BalanceSheetRefusalGate))
                    .Returns(_ => Gate(interceptors));
                provider.GetService(typeof(XbrlFactExtractionService)).Returns(_ => Extraction());
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }
}
