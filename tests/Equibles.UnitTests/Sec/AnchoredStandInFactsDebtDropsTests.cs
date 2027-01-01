using System.Text.Json;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The debt aliases as a reader folds them (every loadable stand-in, then the per-date pick), over filers recorded
/// from production: each filer's debt facts on one date and the balance sheets of the filings that state them. Exelon's
/// balance sheets are left out, as the rule it shows reads none.
/// </summary>
public class AnchoredStandInFactsDebtDropsTests
{
    private const string LongTerm = "long-term-debt";
    private const string ShortTerm = "short-term-debt";
    private const string Marked = "(incl. finance leases)";

    [Theory]
    // Chevron's balance sheet holds the 7,759M it reclassifies from short-term debt in its one non-current line.
    [InlineData("cvx-2021-12-31", LongTerm, 31_113_000_000, "USD", true)]
    // The "Other" row of Marriott's debt schedule (23M), tagged as its LongTermDebt.
    [InlineData("mar-2025-12-31", LongTerm, 14_995_000_000, "USD", true)]
    // Its current maturities are tagged only in the line combined with its finance leases.
    [InlineData("mar-2025-12-31", ShortTerm, 1_209_000_000, "USD", true)]
    // Domino's 2025 10-K tags the 0.1M maturing on its other borrowings beside a line of 1,149.7M.
    [InlineData("dpz-2024-12-29", ShortTerm, 1_149_679_000, "USD", true)]
    // Seneca Foods' 28.6M line is its 4.0M of maturities plus its finance and operating leases.
    [InlineData("senea-2021-07-03", ShortTerm, 4_000_000, "USD", false)]
    // BorgWarner's 49M of notes payable equals its 47M of operating and 2M of finance leases only by chance.
    [InlineData("bwa-2020-12-31", ShortTerm, 49_000_000, "USD", true)]
    // JELD-WEN tags no long-term debt beside a line of 1,152.4M.
    [InlineData("jeld-2024-12-31", LongTerm, 1_152_449_000, "USD", true)]
    // Enbridge's 460M CAD and 316M EUR of LongTermDebtNoncurrent leave; its LongTermDebt reads the date.
    [InlineData("enb-2023-12-31", LongTerm, 80_438_000_000, "CAD", false)]
    // DuPont's -15,618M.
    [InlineData("dd-2019-12-31", LongTerm, 13_617_000_000, "USD", true)]
    // Exelon's 2020 10-K restates its current debt as -4,710M.
    [InlineData("exc-2019-12-31", ShortTerm, 4_710_000_000, "USD", false)]
    // United Airlines' 17,170M is 85% of its combined line, which holds other financing.
    [InlineData("ual-2025-12-31", LongTerm, 17_170_000_000, "USD", false)]
    // Saia's combined line holds only its finance leases, so its stated zero stays.
    [InlineData("saia-2022-12-31", LongTerm, 0, "USD", false)]
    // Utah Medical's lease line (225 thousand) is its operating lease liability (226 thousand), never debt.
    [InlineData("utmd-2025-12-31", LongTerm, 0, "USD", false)]
    // Unisys prints millions to one decimal, so its 47.3M line is no rounding of its 47.9M of operating leases.
    [InlineData("uis-2020-06-30", LongTerm, 47_300_000, "USD", true)]
    // Brunswick tags a refinanced amount, but its current debt holds none of it, so its long-term debt stays.
    [InlineData("bc-2023-12-31", LongTerm, 1_975_700_000, "USD", false)]
    public async Task PickPerDate_RecordedFiler_ReadsTheDebtItsBalanceSheetPresents(
        string fixture,
        string alias,
        long expected,
        string unit,
        bool marked
    )
    {
        foreach (var asOriginallyReported in new[] { false, true })
        {
            var (pick, _) = await Read(fixture, alias, asOriginallyReported);

            pick.Should().NotBeNull(fixture);
            (pick.Value, pick.Unit, AnchoredStandIns.MarkerFor(pick))
                .Should()
                .Be(((decimal)expected, unit, marked ? Marked : null), fixture);
        }
    }

    [Theory]
    // Kraft tags its current maturities at -636M and its whole debt schedule (29,739M) as LongTermDebtCurrent; its
    // current debt is two lines, so nothing proves one figure for the date.
    [InlineData("mdlz-2010-06-30", ShortTerm, null, null)]
    // AtriCure's 2.533M of "current maturities of debt and leases" is 1.447M of operating and 1.086M of finance leases.
    [InlineData("atrc-2023-12-31", ShortTerm, null, null)]
    // DuPont's 2019 10-K restates the date for its separation and tags -12,635M beside a line of 12,624M. Its 2018 10-K
    // states 38,299M before it, which is the original figure and never the latest.
    [InlineData("dd-2018-12-31", LongTerm, 12_624_000_000, 38_299_000_000)]
    // DuPont's 2020 10-K tags -21,811M beside a line of 21,806M; the 15,612M its later filings state follows a sale.
    [InlineData("dd-2020-12-31", LongTerm, 15_612_000_000, 21_806_000_000)]
    // Carriage Services' 5.6M of acquisition debt leaves; only the next year's 10-Qs state its 528.3M of LongTermDebt.
    [InlineData("csv-2025-12-31", LongTerm, 528_335_000L, null)]
    // Chevron's 2018 10-K has no stored balance sheet; its 2019 10-K's comparative column shows the pair.
    [InlineData("cvx-2018-12-31", ShortTerm, 5_726_000_000, 15_626_000_000)]
    [InlineData("cvx-2018-12-31", LongTerm, 28_733_000_000, 23_730_000_000)]
    public async Task PickPerDate_AFigureLeaves_ReadsOnlyAProvenOneOfItsVintage(
        string fixture,
        string alias,
        long? latest,
        long? original
    )
    {
        var latestPick = await Read(fixture, alias, asOriginallyReported: false);
        var originalPick = await Read(fixture, alias, asOriginallyReported: true);

        (latestPick.Pick?.Value, originalPick.Pick?.Value).Should().Be((latest, original), fixture);
    }

    // A filer with current maturities states a non-current figure just below its total, which is never a part of it, so
    // a reader of many issuers opens none of their balance sheets. The payload here cannot be read.
    [Fact]
    public async Task Load_AFigureOverHalfTheLargest_ReadsNoBalanceSheet()
    {
        var (pick, dropped) = await Read(
            "ual-2025-12-31",
            LongTerm,
            asOriginallyReported: false,
            balanceSheet: "unreadable"
        );

        pick.Value.Should().Be(17_170_000_000m);
        dropped.Should().BeEmpty();
    }

    // Ingersoll Rand tags a euro term loan (590.6M EUR) under the LongTermDebt and date of its 2,778.1M USD figure,
    // which is 82% of its line: each currency is judged only against a line in its own.
    [Fact]
    public async Task Load_AFigureInAnotherCurrencyThanTheLine_DropsNothing()
    {
        var (_, dropped) = await Read("ir-2021-12-31", LongTerm, asOriginallyReported: false);

        dropped.Should().BeEmpty();
    }

    [Fact]
    public async Task Load_TwoAttestedOwnersOfOneAccession_MatchesSeparateDebtReads()
    {
        await using var db = NewDb();
        var (parent, _) = await Seed(db, "mar-2025-12-31", balanceSheet: null);
        var (subsidiary, _) = await Seed(db, "mar-2025-12-31", balanceSheet: null);
        var repository = new ReportedFinancialStatementRepository(db);
        foreach (var statement in await db.Set<ReportedFinancialStatement>().ToListAsync())
        {
            var filer = statement.EquityIssuerId == parent;
            var document = new Document
            {
                Id = statement.DocumentId,
                EquityIssuerId = statement.EquityIssuerId,
                AccessionNumber = statement.AccessionNumber,
                DocumentType = statement.Form,
                XbrlContentId = Guid.NewGuid(),
                ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion,
            };
            db.AddRange(
                document,
                new IssuerCoverStatement
                {
                    DocumentId = document.Id,
                    EquityIssuerId = document.EquityIssuerId,
                    Form = document.DocumentType,
                    AccessionNumber = document.AccessionNumber,
                    RegistrantRole = filer
                        ? FilingRegistrantRole.Filer
                        : FilingRegistrantRole.CoRegistrant,
                    RegistrantMember = filer ? null : "filer:SubsidiaryMember",
                }
            );
            if (!filer)
            {
                var payload = JsonSerializer.Deserialize<ReportedStatementPayload>(
                    statement.Payload
                );
                payload.Rows.RemoveAll(row =>
                    row.Concept == "LongTermDebtAndCapitalLeaseObligationsCurrent"
                );
                statement.Payload = JsonSerializer.Serialize(payload);
            }
        }
        await db.SaveChangesAsync();
        foreach (var ownership in await repository.GetOwnership(db.Set<Document>()).ToListAsync())
        {
            ownership.Document.ReportedStatementsOwnershipKey = ownership.Key;
            foreach (var row in repository.GetStoredByDocument(ownership.Document))
                row.OwnershipKey = ownership.Key;
        }
        await db.SaveChangesAsync();
        (await repository.GetAll().CountAsync())
            .Should()
            .Be(await db.Set<ReportedFinancialStatement>().CountAsync());

        FinancialConceptAliases.TryResolve(ShortTerm, out var references);
        var standIn = AnchoredStandIns
            .ForAll(references)
            .Single(rule => AnchoredStandInFacts.CanLoad(rule, null, []));
        Task<AnchoredStandInFacts.History> Read(params Guid[] owners) =>
            AnchoredStandInFacts.Load(
                standIn,
                new FinancialFactRepository(db),
                new FinancialConceptRepository(db),
                null,
                owners
            );
        var parentOnly = await Read(parent);
        var subsidiaryOnly = await Read(subsidiary);
        var batch = await Read(parent, subsidiary);
        parentOnly.StandIns.Should().Contain(fact => fact.Value == 1_209_000_000m);
        subsidiaryOnly.StandIns.Should().NotContain(fact => fact.Value == 1_209_000_000m);
        batch
            .StandIns.Select(AnchoredStandIn.FactKey.Of)
            .Should()
            .BeEquivalentTo(
                parentOnly
                    .StandIns.Concat(subsidiaryOnly.StandIns)
                    .Select(AnchoredStandIn.FactKey.Of)
            );
        batch
            .DroppedFacts.Should()
            .BeEquivalentTo(parentOnly.DroppedFacts.Concat(subsidiaryOnly.DroppedFacts));
    }

    // The comparison loads one fiscal year, and Ingersoll Rand tags LongTermDebt for no other date, so the filing's
    // other rows tell its currency: "EUR" sorts before "USD".
    [Fact]
    public async Task Compare_OneFilingInTwoCurrencies_ReadsTheFilingsOwn()
    {
        await using var db = NewDb();
        var (issuer, _) = await Seed(db, "ir-2021-12-31", balanceSheet: null);
        FinancialConceptAliases.TryResolve(LongTerm, out var refs);

        var comparison = await new FinancialFactComparisonReader(
            new StatementFactRepository(db),
            new FinancialConceptRepository(db)
        ).Compare(
            refs,
            [new EquityIssuer { Id = issuer }],
            2021,
            SecFiscalPeriod.FullYear,
            calendar: false
        );

        var pick = comparison.BestByIssuer[issuer];
        (pick.Value, pick.Unit).Should().Be((2_778_100_000m, "USD"));
    }

    [Theory]
    // Carriage Services' 5.6M of acquisition debt, tagged as the whole.
    [InlineData("csv-2025-12-31", "LongTermDebtNoncurrent 5.581")]
    // Chevron's figures before it reclassified 7,759M; its balance sheet presents the ones after.
    [InlineData("cvx-2021-12-31", "DebtCurrent 8015, LongTermDebt 25676, LongTermDebtCurrent 4946")]
    // Its 2018 10-K tags LongTermDebt at 23,730M and 4,999M of maturities: no balance sheet of that filing is stored,
    // and a later filing's does not judge them here.
    [InlineData("cvx-2018-12-31", "DebtCurrent 15626, LongTermDebtCurrent 5000")]
    // Kraft's -636M. The 29,739M it tags as LongTermDebtCurrent is refused only as all of its short-term debt.
    [InlineData("mdlz-2010-06-30", "DebtCurrent -636")]
    // Domino's 14.7M of other borrowings, tagged as its LongTermDebt. The 0.1M of them that matures within a year is no
    // whole either, yet it is a current portion.
    [InlineData("dpz-2024-12-29", "LongTermDebt 14.7")]
    // United Airlines' figures all stand.
    [InlineData("ual-2025-12-31", "")]
    public async Task LoadDisprovedDebt_RecordedFiler_ReadsOnlyTheFiguresThatStateNoDebt(
        string fixture,
        string disproved
    )
    {
        await using var db = NewDb();
        var (issuer, _) = await Seed(db, fixture, balanceSheet: null);

        var ids = await AnchoredStandInFacts.LoadDisprovedDebt(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            [issuer]
        );

        var figures = (await db.Set<FinancialFact>().Where(f => ids.Contains(f.Id)).ToListAsync())
            .Select(f =>
                FormattableString.Invariant(
                    $"{f.FinancialConcept.Tag} {f.Value / 1_000_000m:0.###}"
                )
            )
            .Distinct()
            .Order(StringComparer.Ordinal);
        string.Join(", ", figures).Should().Be(disproved);
    }

    // A caller of recent dates gives the oldest one it reads: its own dates are judged as before (Carriage Services'
    // acquisition debt in four filings), and no older balance sheet is opened. The last case's cannot be parsed.
    [Theory]
    [InlineData("2025-12-31", null, 4)]
    [InlineData("2026-01-01", "unreadable", 0)]
    public async Task LoadDisprovedDebt_SinceAPeriodEnd_JudgesOnlyTheDatesFromIt(
        string since,
        string balanceSheet,
        int disproved
    )
    {
        await using var db = NewDb();
        var (issuer, _) = await Seed(db, "csv-2025-12-31", balanceSheet);

        var ids = await AnchoredStandInFacts.LoadDisprovedDebt(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            [issuer],
            DateOnly.Parse(since)
        );

        ids.Should().HaveCount(disproved);
    }

    // A reader of a past day hands its repository to every loader, so each of their reads holds what a store without the
    // later filings holds: Chevron's reclassification date, Carriage Services' acquisition debt and JELD-WEN's presented
    // line are all stated again by filings of the year after.
    [Theory]
    [InlineData("cvx-2021-12-31", LongTerm)]
    [InlineData("cvx-2021-12-31", ShortTerm)]
    [InlineData("csv-2025-12-31", LongTerm)]
    [InlineData("jeld-2024-12-31", LongTerm)]
    public async Task Load_AsOfTheFirstFilingsDay_ReadsNoLaterFiling(string fixture, string alias)
    {
        await using var db = NewDb();
        var (issuer, _) = await Seed(db, fixture, balanceSheet: null);
        var day = await db.Set<FinancialFact>().MinAsync(f => f.FiledDate);
        FinancialConceptAliases.TryResolve(alias, out var refs);
        async Task<List<string>> Loaded(FinancialFactRepository facts)
        {
            var loaded = new List<string>();
            foreach (
                var standIn in AnchoredStandIns
                    .ForAll(refs)
                    .Where(s => AnchoredStandInFacts.CanLoad(s, null, []))
            )
            {
                var history = await AnchoredStandInFacts.Load(
                    standIn,
                    facts,
                    new FinancialConceptRepository(db),
                    null,
                    [issuer]
                );
                loaded.AddRange(
                    history.DroppedFacts.Select(f => $"{f.AccessionNumber} leaves {f.ConceptId}")
                );
                loaded.AddRange(
                    history.StandIns.Select(f =>
                        $"{f.AccessionNumber} gives {f.FinancialConceptId} {f.Value}"
                    )
                );
            }
            return loaded.Order(StringComparer.Ordinal).ToList();
        }

        var whole = await Loaded(new FinancialFactRepository(db));
        var asOf = await Loaded(new FinancialFactRepository(db).KnownOn(day));
        db.RemoveRange(await db.Set<FinancialFact>().Where(f => f.FiledDate > day).ToListAsync());
        db.RemoveRange(
            await db.Set<ReportedFinancialStatement>().Where(s => s.FiledDate > day).ToListAsync()
        );
        await db.SaveChangesAsync();

        asOf.Should().NotEqual(whole);
        asOf.Should().Equal(await Loaded(new FinancialFactRepository(db)));
    }

    // One filing stored under a company and its subsidiary, which tags the same figures. JELD-WEN's balance sheet gives it
    // the line of 1,152.4M and says nothing about the subsidiary, whose own sheet was not captured.
    [Fact]
    public async Task Load_IssuersSharingAFiling_AreEachJudgedOnTheirOwnBalanceSheet()
    {
        await using var db = NewDb();
        var (issuer, _) = await Seed(db, "jeld-2024-12-31", balanceSheet: null);
        var subsidiary = Guid.NewGuid();
        foreach (var fact in await db.Set<FinancialFact>().ToListAsync())
        {
            var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
            copy.EquityIssuerId = subsidiary;
            db.Add(copy);
        }
        await db.SaveChangesAsync();
        FinancialConceptAliases.TryResolve(LongTerm, out var refs);

        var given = new List<Guid>();
        foreach (
            var standIn in AnchoredStandIns
                .ForAll(refs)
                .Where(s => AnchoredStandInFacts.CanLoad(s, null, []))
        )
        {
            var history = await AnchoredStandInFacts.Load(
                standIn,
                new FinancialFactRepository(db),
                new FinancialConceptRepository(db),
                null,
                [issuer, subsidiary]
            );
            given.AddRange(history.StandIns.Select(f => f.EquityIssuerId));
        }

        given.Should().NotBeEmpty().And.OnlyContain(id => id == issuer);
    }

    private static async Task<(FinancialFact Pick, List<AnchoredStandIn.FactKey> Dropped)> Read(
        string fixture,
        string alias,
        bool asOriginallyReported,
        string balanceSheet = null
    )
    {
        await using var db = NewDb();
        var (issuer, date) = await Seed(db, fixture, balanceSheet);
        var facts = new FinancialFactRepository(db);
        var concepts = new FinancialConceptRepository(db);
        FinancialConceptAliases.TryResolve(alias, out var refs);
        var priority = (await db.Set<FinancialConcept>().ToListAsync())
            .Select(c =>
                (
                    c.Id,
                    Rank: refs.ToList().FindIndex(r => r.Taxonomy == c.Taxonomy && r.Tag == c.Tag)
                )
            )
            .Where(c => c.Rank >= 0)
            .ToDictionary(c => c.Id, c => c.Rank);
        var family = await facts
            .GetConsolidatedByIssuerIds([issuer])
            .Where(f => priority.Keys.Contains(f.FinancialConceptId))
            .ToListAsync();
        IReadOnlyDictionary<Guid, int> folded = priority;
        var dropped = new List<AnchoredStandIn.FactKey>();
        foreach (
            var standIn in AnchoredStandIns
                .ForAll(refs)
                .Where(s => AnchoredStandInFacts.CanLoad(s, null, []))
        )
        {
            var history = await AnchoredStandInFacts.Load(
                standIn,
                facts,
                concepts,
                null,
                [issuer],
                asOriginallyReported: asOriginallyReported
            );
            dropped.AddRange(history.DroppedFacts);
            (family, folded) = history.Fold(family, folded);
        }
        var pick = FinancialFactSeriesShaper
            .PickPerDate(family, folded, asOriginallyReported)
            .SingleOrDefault(f => f.PeriodEnd == date);
        return (pick, dropped);
    }

    private static async Task<(Guid Issuer, DateOnly Date)> Seed(
        EquiblesFinancialDbContext db,
        string fixture,
        string balanceSheet
    )
    {
        using var recorded = JsonDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "ReportedStatements",
                    "DebtDrops",
                    fixture + ".json"
                )
            )
        );
        var issuer = Guid.NewGuid();
        var concepts = await db.Set<FinancialConcept>().ToDictionaryAsync(concept => concept.Tag);
        DateOnly date = default;
        foreach (var fact in recorded.RootElement.GetProperty("facts").EnumerateArray())
        {
            var tag = fact.GetProperty("tag").GetString();
            if (!concepts.TryGetValue(tag, out var concept))
                concepts[tag] = concept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                };
            var start = DateOnly.Parse(fact.GetProperty("start").GetString());
            var end = DateOnly.Parse(fact.GetProperty("end").GetString());
            date = end;
            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuer,
                    FinancialConcept = concept,
                    Unit = fact.GetProperty("unit").GetString(),
                    PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = decimal.Parse(fact.GetProperty("value").GetString()),
                    FiscalYear = fact.GetProperty("fiscalYear").GetInt32(),
                    FiscalPeriod = (SecFiscalPeriod)fact.GetProperty("fiscalPeriod").GetInt32(),
                    Form = DocumentType.FromValue(fact.GetProperty("form").GetString()),
                    FiledDate = DateOnly.Parse(fact.GetProperty("filed").GetString()),
                    AccessionNumber = fact.GetProperty("accession").GetString(),
                    DimensionsKey = "",
                }
            );
        }
        foreach (var sheet in recorded.RootElement.GetProperty("balanceSheets").EnumerateArray())
        {
            var accession = sheet.GetProperty("accession").GetString();
            db.Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer,
                    DocumentId = Guid.NewGuid(),
                    AccessionNumber = accession,
                    Kind = ReportedStatementKind.BalanceSheet,
                    RoleUri = "balance-sheet/" + accession,
                    FiscalYear = sheet.GetProperty("fiscalYear").GetInt32(),
                    FiscalPeriod = (SecFiscalPeriod)sheet.GetProperty("fiscalPeriod").GetInt32(),
                    PrimaryPeriodEnd = DateOnly.Parse(
                        sheet.GetProperty("primaryPeriodEnd").GetString()
                    ),
                    Form = DocumentType.FromValue(sheet.GetProperty("form").GetString()),
                    FiledDate = DateOnly.Parse(sheet.GetProperty("filed").GetString()),
                    Scale = sheet.GetProperty("scale").GetInt64(),
                    Payload = balanceSheet ?? sheet.GetProperty("payload").GetRawText(),
                }
            );
        }
        await db.SaveChangesAsync();
        return (issuer, date);
    }

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new ReportedStatementsModule(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private sealed class ReportedStatementsModule : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) =>
            builder
                .Entity<ReportedFinancialStatement>()
                .Property(e => e.Form)
                .HasConversion(
                    new ValueConverter<DocumentType, string>(
                        v => v.Value,
                        v => DocumentType.FromValue(v) ?? new DocumentType(v)
                    )
                );
    }
}
