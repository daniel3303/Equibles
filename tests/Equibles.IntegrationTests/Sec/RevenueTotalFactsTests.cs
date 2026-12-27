using System.Data.Common;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.Mcp.Server;
using Equibles.Mcp;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The revenue totals a filer's own statements prove (RevenueTotalProof), on real Postgres so the
/// loader's queries are what runs. Figures are Lands' End's for fiscal 2024, in thousands: its Revenues
/// tag holds one part of the net revenue its statements show.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RevenueTotalFactsTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string FirstAnnual = "0000950170-25-046044";
    private const string SecondAnnual = "0001193125-26-126210";
    private static readonly DateOnly Start = new(2024, 2, 3);
    private static readonly DateOnly YearEnd = new(2025, 1, 31);
    private static readonly RevenueTotalsOptIn OptIn = new();

    /// <summary>
    /// What a host registers beside the tools. An annual facts reader states no year of its own while the
    /// host's switch for it is off, and the year while it is on.
    /// </summary>
    public enum Host
    {
        Bare,
        SilentAnnualReader,
        AnnualReader,
        OptedIn,
        OptedInWithSilentAnnualReader,
        OptedInWithAnnualReader,
    }

    [Theory]
    [InlineData(false, "36,376,000")]
    [InlineData(true, "13,215,000")]
    public async Task Tools_ProductTaggedAsRevenue_OnlyAConsolidatedBreakdownProvesTheTotal(
        bool limitedScope,
        string expected
    )
    {
        const string accession = "0001007587-20-000011";
        const string tag = "RevenueFromContractWithCustomerIncludingAssessedTax";
        var issuer = AddIssuer("KVHI");
        var filed = new DateOnly(2020, 5, 1);
        var second = AddIssuer("OTHER");
        foreach (var company in new[] { issuer, second })
            Figures(
                company,
                (accession, filed, SecFiscalPeriod.Q1),
                new(2019, 1, 1),
                new(2019, 3, 31),
                ("RevenueFromContractWithCustomerExcludingAssessedTax", 13_215),
                (tag, 36_376),
                ("CostsAndExpenses", 42_610),
                ("OperatingIncomeLoss", -6_234)
            );
        AddStatement(
            issuer,
            accession,
            filed,
            new(2020, 3, 31),
            tag,
            36_568,
            36_376,
            quarter: true,
            members:
            [
                Member(tag, "ProductOrService", "Product", 13_094, 13_215),
                Member(tag, "ProductOrService", "Service", 23_474, 23_161),
            ]
        );
        DbContext.Set<ReportedFinancialStatement>().Local.Single().IsLimitedScope = limitedScope;
        await DbContext.SaveChangesAsync();

        var fact = await Sut(Host.Bare).GetFinancialFact("KVHI", "revenue");
        var statement = await Statements(Host.Bare)
            .GetFinancialStatement("KVHI", year: 2019, period: "Q1");

        var compared = await Sut(Host.Bare)
            .CompareFinancialFact(["KVHI", "OTHER"], "revenue", 2019, "Q1");
        compared
            .Should()
            .Contain($"| KVHI | Test issuer | ${expected} |")
            .And.Contain("| OTHER | Test issuer | $13,215,000 |");
        fact.Should().Contain($"| 2019 | Q1 | ${expected} |");
        statement.Should().Contain($"| Revenue | ${expected} |");
    }

    // The filer tags its years before interest expense (Revenues 184,821 = 141,407 + 27,281 + 16,133) and tags no
    // total for the quarter. Net interest plus noninterest income, 39,490, is after interest expense, so beside those
    // years the series leaves the quarter empty. Without them the series is on the sum's basis and both tools agree.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tools_InterchangeBesideBankIncome_SeriesTakesTheQuarterOnlyOnItsOwnBasis(
        bool yearBeforeInterestExpense
    )
    {
        var issuer = AddIssuer("WBHC");
        const string interest = "InterestIncomeExpenseNet";
        const string fees = "NoninterestIncome";
        const string line = "RevenueFromContractWithCustomerIncludingAssessedTax";
        Figures(
            issuer,
            ("0001437749-22-011419", new(2022, 5, 9), SecFiscalPeriod.Q1),
            new(2022, 1, 1),
            new(2022, 3, 31),
            (interest, 31_355),
            (fees, 9_218),
            (line, 2_877)
        );
        Figures(
            issuer,
            ("0001437749-23-013153", new(2023, 5, 9), SecFiscalPeriod.Q1),
            new(2022, 1, 1),
            new(2022, 3, 31),
            (interest, 31_355),
            (fees, 8_135),
            (line, 1_794)
        );
        Figures(
            issuer,
            ("0000950170-25-029576", new(2025, 2, 28), SecFiscalPeriod.FullYear),
            new(2022, 1, 1),
            new(2022, 12, 31),
            (interest, 141_407),
            (fees, 27_281),
            ("InterestExpenseOperating", 16_133)
        );
        if (yearBeforeInterestExpense)
            Figures(
                issuer,
                ("0000950170-25-029576", new(2025, 2, 28), SecFiscalPeriod.FullYear),
                new(2022, 1, 1),
                new(2022, 12, 31),
                ("Revenues", 184_821)
            );
        Figures(
            issuer,
            ("0000950170-25-029576", new(2025, 2, 28), SecFiscalPeriod.Q1),
            new(2022, 1, 1),
            new(2022, 3, 31),
            (interest, 31_355)
        );
        DbContext
            .Set<FinancialFact>()
            .Local.Single(f =>
                f.FiscalPeriod == SecFiscalPeriod.Q1 && f.AccessionNumber == "0000950170-25-029576"
            )
            .Form = DocumentType.TenK;
        await DbContext.SaveChangesAsync();

        var report = FactDocumentSeed.Filing(
            issuer,
            DocumentType.TenQ,
            "Net interest and noninterest income"
        );
        report.AccessionNumber = "0001437749-23-013153";
        report.ReportingDate = new(2023, 5, 9);
        DbContext.Add(report);
        foreach (
            var factRow in DbContext
                .Set<FinancialFact>()
                .Local.Where(f =>
                    f.AccessionNumber == report.AccessionNumber && f.FinancialConcept.Tag != line
                )
        )
            factRow.Document = report;
        await DbContext.SaveChangesAsync();

        var fact = await Sut(Host.Bare).GetFinancialFact("WBHC", "revenue");
        var statement = await Statements(Host.Bare)
            .GetFinancialStatement("WBHC", year: 2022, period: "Q1");

        if (yearBeforeInterestExpense)
        {
            const string reason =
                "No revenue is shown for FY2022 Q1: the year and this quarter are reported on different bases.";
            fact.Should()
                .Contain("| FY | $184,821,000 |")
                .And.NotContain("| 2022 | Q1 |")
                .And.Contain(reason);
            (await Sut(Host.Bare).GetFinancialFact("WBHC", "revenue", fiscalPeriod: "Q1"))
                .Should()
                .Contain("No 'revenue' data found")
                .And.Contain(reason);
        }
        else
            fact.Should()
                .Contain("| FY | $168,688,000 |")
                .And.Contain(
                    $"| 2022 | Q1 | $39,490,000 | USD | 10-Q | 2023-05-09 | {report.AccessionNumber} | {report.Id} |"
                );
        statement
            .Should()
            .Contain(
                $"| Revenue | $39,490,000 | USD | Reported | 2022-01-01 | 2022-03-31 | 10-Q | 2023-05-09 | {report.Id} |"
            );
    }

    // The later report reverses the two tags. Its total includes related-party sales,
    // and matches the original annual report and the three quarters' own revenue basis.
    [Fact]
    public async Task Tools_RelatedPartySalesInTheTotal_KeepTheFullYearAndItsFourthQuarter()
    {
        await SeedRelatedPartySales();

        var series = await Sut(Host.Bare).GetFinancialFact("ORGS", "revenue");
        var fourth = await Statements(Host.Bare)
            .GetFinancialStatement("ORGS", year: 2022, period: "Q4");

        series
            .Should()
            .Contain("| 2022 | FY | $36,025,000 |")
            .And.Contain("| 2022 | Q4 | $13,624,000");
        fourth.Should().Contain("| Revenue | $13,624,000 |");
    }

    // The same filer with the sharing invented: another company's proven statement sits in the filing and
    // says nothing for this one, whose sums or unchanged amendment count only with its own statement.
    [Theory]
    [InlineData(null, OwnStatement.Unproven, false, "36,025", true)]
    [InlineData(null, OwnStatement.Unproven, true, "36,025", true)]
    [InlineData(RelatedAnnual, OwnStatement.Proven, false, "36,025", true)]
    [InlineData(RelatedAnnual, OwnStatement.Unproven, false, "34,741", false)]
    [InlineData(RelatedAnnual, OwnStatement.LeftOut, false, "34,741", false)]
    [InlineData(RelatedAmendment, OwnStatement.Proven, false, "36,025", true)]
    [InlineData(RelatedAmendment, OwnStatement.Unproven, false, "36,025", false)]
    [InlineData(RelatedAmendment, OwnStatement.LeftOut, false, "36,025", false)]
    [InlineData(RelatedAmendment, OwnStatement.Proven, true, "36,025", false)]
    public async Task LoadAlias_ASharedFiling_ProvesNothingWithoutTheIssuersOwnStatement(
        string sharedFiling,
        OwnStatement own,
        bool conflictingFilingDates,
        string year,
        bool thirdQuarterCompares
    )
    {
        var issuer = await SeedRelatedPartySales();
        if (sharedFiling != null)
            await Share(issuer, sharedFiling, own);
        if (conflictingFilingDates)
            foreach (
                var fact in DbContext
                    .Set<FinancialFact>()
                    .Local.Where(f =>
                        f.AccessionNumber == RelatedAmendment
                        && f.PeriodStart == new DateOnly(2022, 1, 1)
                    )
            )
                fact.FiledDate = RelatedFiled.AddDays(1);
        await DbContext.SaveChangesAsync();

        var totals = await RevenueTotalFacts.LoadAlias(
            null,
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            [issuer.Id]
        );

        var series = await Sut(Host.Bare).GetFinancialFact("ORGS", "revenue");
        series.Should().Contain($"| 2022 | FY | ${year},000 |");
        var proven = year == "36,025";
        totals.Claims.Should().HaveCount(proven ? 1 : 0);
        if (!proven)
            return;
        var facts = await DbContext.Set<FinancialFact>().ToListAsync();
        // The other tag held 7,841 before, so only this one repeats an unchanged amount.
        var repeated = facts.Single(f =>
            f.AccessionNumber == RelatedAmendment
            && f.Value == 7_988_000
            && f.FinancialConcept.Tag == "Revenues"
        );
        totals
            .Comparable(
                facts.Single(f => f.AccessionNumber == RelatedAnnual && f.Value == 36_025_000),
                repeated
            )
            .Should()
            .Be(thirdQuarterCompares);
    }

    // The gross profit and its cost add up to the total, which is all an opted-in host needs of a filing
    // that is not shared. A day reads the ownership of the filings known by then.
    [Theory]
    [InlineData(false, OwnStatement.Proven, 0, 1)]
    [InlineData(false, OwnStatement.Unproven, 0, 0)]
    [InlineData(false, OwnStatement.Proven, -1, 0)]
    [InlineData(true, OwnStatement.Proven, 0, 1)]
    [InlineData(true, OwnStatement.Unproven, 0, 0)]
    [InlineData(true, OwnStatement.LeftOut, 0, 0)]
    [InlineData(true, OwnStatement.Proven, -1, 0)]
    public async Task LoadAlias_ASharedFilingAsOfADay_NeedsTheStatementKnownThen(
        bool optedIn,
        OwnStatement own,
        int days,
        int claims
    )
    {
        var issuer = await SeedRelatedPartySales();
        await Share(issuer, RelatedAnnual, own);

        var totals = await RevenueTotalFacts.LoadAlias(
            optedIn ? OptIn : null,
            new FinancialFactRepository(DbContext).KnownOn(RelatedFiled.AddDays(days)),
            new FinancialConceptRepository(DbContext),
            [issuer.Id]
        );

        totals.Claims.Should().HaveCount(claims);
    }

    /// <summary>What a shared filing holds of the issuer's own statement.</summary>
    public enum OwnStatement
    {
        Unproven,
        Proven,

        // Proven to be the issuer's own, but a parenthetical one, which states no total.
        LeftOut,
    }

    // Files the report for a second company too, whose statement is proven to be its own.
    private async Task Share(EquityIssuer issuer, string accession, OwnStatement own)
    {
        var other = AddIssuer("OTHR");
        var quarter = accession == RelatedAmendment;
        ReportedFinancialStatement[] StoredFor(EquityIssuer company) =>
            [
                .. DbContext
                    .Set<ReportedFinancialStatement>()
                    .Local.Where(s =>
                        s.EquityIssuerId == company.Id && s.AccessionNumber == accession
                    ),
            ];
        void AddOwn(EquityIssuer company) =>
            AddStatement(
                company,
                accession,
                RelatedFiled,
                quarter ? new(2023, 9, 30) : new(2023, 12, 31),
                RelatedTotalTag,
                530,
                quarter ? 7_988 : 36_025,
                quarter
            );
        if (StoredFor(issuer) is [])
            AddOwn(issuer);
        AddOwn(other);
        foreach (var company in new[] { issuer, other })
        {
            var statement = StoredFor(company).Single();
            var document = statement.Document;
            if (quarter)
                document.DocumentType = statement.Form = DocumentType.TenQa;
            document.XbrlContent = document.Content;
            DbContext.Add(
                new IssuerCoverStatement
                {
                    Document = document,
                    EquityIssuerId = company.Id,
                    AccessionNumber = accession,
                    Form = statement.Form,
                    RegistrantRole = FilingRegistrantRole.CoRegistrant,
                    RegistrantMember = $"filer:{company.Id:N}Member",
                }
            );
            await DbContext.SaveChangesAsync();
            if (company == issuer && own == OwnStatement.Unproven)
                continue;
            var ownership = await new ReportedFinancialStatementRepository(DbContext)
                .GetOwnership(document)
                .SingleAsync();
            document.ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion;
            document.ReportedStatementsOwnershipKey = ownership.Key;
            statement.OwnershipKey = ownership.Key;
            statement.IsParenthetical = company == issuer && own == OwnStatement.LeftOut;
        }
        await DbContext.SaveChangesAsync();
    }

    private const string RelatedAnnual = "0001493152-24-014652";
    private const string RelatedAmendment = "0001493152-24-014651";
    private const string RelatedTotalTag = "RevenueFromContractWithCustomerExcludingAssessedTax";
    private static readonly DateOnly RelatedFiled = new(2024, 4, 15);

    private async Task<EquityIssuer> SeedRelatedPartySales()
    {
        const string axis = "RelatedPartyTransactionsByRelatedParty";
        var issuer = AddIssuer("ORGS");
        Figures(
            issuer,
            ("0001493152-23-008574", new(2023, 3, 22), SecFiscalPeriod.FullYear),
            new(2022, 1, 1),
            new(2022, 12, 31),
            ("Revenues", 36_025),
            (RelatedTotalTag, 34_741)
        );
        Figures(
            issuer,
            (RelatedAnnual, RelatedFiled, SecFiscalPeriod.FullYear),
            new(2022, 1, 1),
            new(2022, 12, 31),
            ("Revenues", 34_741),
            (RelatedTotalTag, 36_025),
            ("GrossProfit", 30_892),
            ("CostOfRevenue", 5_133)
        );
        AddStatement(
            issuer,
            RelatedAnnual,
            RelatedFiled,
            new(2023, 12, 31),
            RelatedTotalTag,
            530,
            36_025,
            members:
            [
                Member(RelatedTotalTag, axis, "NonrelatedParty", 530, 34_741),
                Member(RelatedTotalTag, axis, "RelatedParty", null, 1_284),
            ]
        );
        DbContext.Set<ReportedFinancialStatement>().Local.Single().Kind =
            ReportedStatementKind.ComprehensiveIncome;
        Figures(
            issuer,
            ("0001493152-24-014649", RelatedFiled, SecFiscalPeriod.Q1),
            new(2022, 1, 1),
            new(2022, 3, 31),
            ("Revenues", 7_212),
            (RelatedTotalTag, 6_577),
            ("GrossProfit", 6_498),
            ("CostOfRevenue", 714)
        );
        Figures(
            issuer,
            ("0001493152-24-014650", RelatedFiled, SecFiscalPeriod.Q2),
            new(2022, 4, 1),
            new(2022, 6, 30),
            ("Revenues", 7_201),
            (RelatedTotalTag, 6_699),
            ("GrossProfit", 6_138),
            ("CostOfRevenue", 1_063)
        );
        Figures(
            issuer,
            ("0001493152-23-040518", new(2023, 11, 13), SecFiscalPeriod.Q3),
            new(2022, 7, 1),
            new(2022, 9, 30),
            ("Revenues", 7_988),
            (RelatedTotalTag, 7_841),
            ("GrossProfit", 7_005),
            ("CostOfRevenue", 983)
        );
        Figures(
            issuer,
            (RelatedAmendment, RelatedFiled, SecFiscalPeriod.Q3),
            new(2022, 7, 1),
            new(2022, 9, 30),
            ("Revenues", 7_988),
            (RelatedTotalTag, 7_988)
        );
        Figures(
            issuer,
            (RelatedAmendment, RelatedFiled, SecFiscalPeriod.Q3),
            new(2022, 1, 1),
            new(2022, 9, 30),
            ("Revenues", 22_401),
            (RelatedTotalTag, 22_401)
        );
        foreach (
            var row in DbContext
                .Set<FinancialFact>()
                .Local.Where(f =>
                    f.FiledDate == RelatedFiled && f.FiscalPeriod != SecFiscalPeriod.FullYear
                )
        )
            row.Form = DocumentType.TenQa;
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    [Fact]
    public async Task Load_EveryPeriodOfTheYearIsProven_ProvesEachFiling()
    {
        var issuer = await Seed();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Claims.Should().HaveCount(7);
        totals
            .Claims.Where(claim => claim.Filing.End == YearEnd)
            .Select(claim => (claim.Filing.AccessionNumber, claim.Total))
            .Should()
            .BeEquivalentTo([(FirstAnnual, 1_362_935_000m), (SecondAnnual, 1_362_935_000m)]);
    }

    // The annual report's costs leave out the cost of sales, so without its statement nothing settles the
    // year. The quarters its later reports prove stand by themselves.
    [Fact]
    public async Task Load_TheAnnualStatementIsNotStored_ProvesTheQuartersAlone()
    {
        var issuer = await Seed(withStatements: false);

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Claims.Should().HaveCount(5);
        totals.Claims.Should().NotContain(claim => claim.Filing.End == YearEnd);
    }

    [Fact]
    public async Task Load_KnownOnADay_ReadsOnlyTheFilingsKnownThen()
    {
        var issuer = await Seed();
        var repository = new FinancialFactRepository(DbContext).KnownOn(new DateOnly(2025, 4, 1));

        var totals = await Load(repository, issuer);

        totals
            .Claims.Should()
            .ContainSingle()
            .Which.Filing.AccessionNumber.Should()
            .Be(FirstAnnual);
    }

    [Fact]
    public async Task GetFinancialFact_ProvenYear_ShowsTheTotalAndItsFourthQuarter()
    {
        await Seed();

        var latest = await Sut().GetFinancialFact("LE", "revenue");
        var original = await Sut().GetFinancialFact("LE", "revenue", asOriginallyReported: true);
        var compared = await Sut().CompareFinancialFact("LE", "revenue", 2024);

        latest.Should().Contain("1,362,935").And.NotContain("1,154,442");
        // The year less the nine months, both on the total.
        latest.Should().Contain("441,663");
        original.Should().Contain("1,362,935").And.NotContain("1,154,442");
        compared.Should().Contain("1,362,935").And.NotContain("1,154,442");
    }

    [Fact]
    public async Task GetFinancialStatement_ProvenYear_ShowsTheTotal()
    {
        await Seed();
        var sut = Statements();

        var year = await sut.GetFinancialStatement("LE", year: 2024, period: "FY");
        var fourth = await sut.GetFinancialStatement("LE", year: 2024, period: "Q4");

        year.Should().Contain("1,362,935").And.NotContain("1,154,442");
        fourth.Should().Contain("441,663").And.NotContain("381,853");
    }

    // A host that has not opted in keeps the tagged part, and the fourth quarter worked out from it, whatever
    // its annual facts reader says. The year such a reader states is its own either way.
    [Theory]
    [InlineData(Host.Bare, "1,154,442", "381,853")]
    [InlineData(Host.SilentAnnualReader, "1,154,442", "381,853")]
    [InlineData(Host.AnnualReader, "1,200,000", "381,853")]
    [InlineData(Host.OptedIn, "1,362,935", "441,663")]
    [InlineData(Host.OptedInWithSilentAnnualReader, "1,362,935", "441,663")]
    [InlineData(Host.OptedInWithAnnualReader, "1,200,000", "441,663")]
    public async Task Tools_ReadTheTotalOnlyWhereTheHostOptedIn(
        Host host,
        string year,
        string fourth
    )
    {
        var issuer = await Seed();
        Member(issuer, SecondAnnual, new(2026, 3, 26), "le:DomesticMember", 1_000_000);
        Member(issuer, SecondAnnual, new(2026, 3, 26), "le:OverseasMember", 154_442);
        await DbContext.SaveChangesAsync();
        string[] others =
        [
            .. new[] { "1,154,442", "1,200,000", "1,362,935", "381,853", "441,663" }.Except([
                year,
                fourth,
            ]),
        ];

        using var captured = McpResultCapture.Begin();
        var fact = await Sut(host).GetFinancialFact("LE", "revenue");
        var compared = await Sut(host).CompareFinancialFact("LE", "revenue", 2024);
        var annual = await Statements(host).GetFinancialStatement("LE", year: 2024, period: "FY");
        var quarter = await Statements(host).GetFinancialStatement("LE", year: 2024, period: "Q4");
        var breakdown = await Breakdown(host).GetRevenueBreakdown("LE");

        fact.Should().Contain(year).And.Contain(fourth).And.NotContainAny(others);
        compared.Should().Contain(year).And.NotContainAny(others);
        annual.Should().Contain(year).And.NotContainAny(others);
        quarter.Should().Contain(fourth).And.NotContainAny(others);
        breakdown.Should().Contain(year).And.NotContainAny(others);
        captured
            .Results.OfType<FinancialFactHistoryCapture>()
            .Single()
            .Rows.Where(row => row.PeriodEnd == YearEnd)
            .Select(row => (row.Value / 1_000).ToString("N0"))
            .Should()
            .BeEquivalentTo([year, fourth]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetRevenueBreakdown_AnotherFigureWinsTheYear_TakesTheProvenTotalOfItsExactSpanOnly(
        bool sameFiling
    )
    {
        var issuer = await Seed();
        var filed = new DateOnly(2026, 3, 26);
        Member(issuer, SecondAnnual, filed, "le:DomesticMember", 1_000_000);
        Member(issuer, SecondAnnual, filed, "le:OverseasMember", 154_442);
        await DbContext.SaveChangesAsync();

        var breakdown = Breakdown();
        (await breakdown.GetRevenueBreakdown("LE")).Should().Contain("1,362,935");

        // The new fact wins the display pick. A different span cannot borrow the proven total; another
        // filing of the same span, which proves nothing itself, gives way to it.
        var documents = await DbContext
            .Set<ReportedFinancialStatement>()
            .ToDictionaryAsync(s => s.AccessionNumber, s => s.DocumentId);
        foreach (
            var fact in await DbContext
                .Set<FinancialFact>()
                .Where(f => f.AccessionNumber == SecondAnnual)
                .ToListAsync()
        )
            fact.DocumentId = documents[SecondAnnual];
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                // Any other report stands for the filing whose figure gives way.
                DocumentId = documents[FirstAnnual],
                FinancialConcept = Concept("Revenues"),
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = sameFiling ? Start.AddDays(1) : Start,
                PeriodEnd = YearEnd,
                Value = 1_175_000_000m,
                FiscalYear = 2024,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = sameFiling ? filed : filed.AddDays(1),
                AccessionNumber = sameFiling ? SecondAnnual : "0001193125-26-126211",
                DimensionsKey = "",
            }
        );
        await DbContext.SaveChangesAsync();

        var (shown, hidden) = sameFiling ? ("1,175,000", "1,362,935") : ("1,362,935", "1,175,000");
        var answer = await breakdown.GetRevenueBreakdown("LE");
        answer.Should().Contain(shown).And.NotContain(hidden);
        // The figure is cited to the filing it is read from.
        var (cited, other) = sameFiling
            ? (documents[FirstAnnual], documents[SecondAnnual])
            : (documents[SecondAnnual], documents[FirstAnnual]);
        answer
            .Split('\n')
            .SkipWhile(line => !line.Contains(shown))
            .Skip(1)
            .First()
            .Should()
            .Contain(cited.ToString())
            .And.NotContain(other.ToString());
    }

    // A host that builds the comparison itself passes the opt-in too, so leaving it out keeps the part.
    [Theory]
    [InlineData(Host.Bare, 1_154_442)]
    [InlineData(Host.SilentAnnualReader, 1_154_442)]
    [InlineData(Host.AnnualReader, 1_200_000)]
    [InlineData(Host.OptedIn, 1_362_935)]
    [InlineData(Host.OptedInWithSilentAnnualReader, 1_362_935)]
    [InlineData(Host.OptedInWithAnnualReader, 1_200_000)]
    public async Task Compare_ReadsTheTotalOnlyWhereTheHostOptedIn(Host host, decimal thousands)
    {
        var issuer = await Seed();
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var concepts);

        var comparison = await new FinancialFactComparisonReader(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            annualFactsReader: AnnualReader(host),
            revenueTotalsOptIn: OptInOf(host)
        ).Compare(concepts, [issuer], 2024, SecFiscalPeriod.FullYear, calendar: false);

        comparison.BestByIssuer[issuer.Id].Value.Should().Be(thousands * 1_000);
    }

    [Fact]
    public async Task McpServer_AsItsHostRegistersTheTools_ReadsTheTotal()
    {
        await Seed();
        await using var server = new McpServerFixture(Fixture);
        await using var scope = server.Services.CreateAsyncScope();

        var shown = await ActivatorUtilities
            .CreateInstance<FinancialFactsTools>(scope.ServiceProvider)
            .GetFinancialFact("LE", "revenue");

        shown.Should().Contain("1,362,935").And.NotContain("1,154,442");
    }

    [Fact]
    public async Task WebFinancialsTab_AsItsHostRegistersTheService_ReadsTheTotal()
    {
        var issuer = await Seed();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:DefaultConnection"] = Fixture.ConnectionString;
        Equibles.Web.Program.ConfigureServices(builder);
        await using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();

        var tab = await scope
            .ServiceProvider.GetRequiredService<StockTabService>()
            .LoadFinancialsTab(
                issuer,
                FinancialStatementType.IncomeStatement,
                2024,
                SecFiscalPeriod.FullYear
            );

        tab.Lines.Should().Contain(line => line.Value == 1_362_935_000m);
        tab.Lines.Should().NotContain(line => line.Value == 1_154_442_000m);
    }

    // The year keeps today's tag, and no fourth quarter is worked out from a part and three totals.
    [Fact]
    public async Task GetFinancialFact_OnlyTheQuartersAreProven_WorksOutNoFourthQuarter()
    {
        await Seed(withStatements: false);

        var latest = await Sut().GetFinancialFact("LE", "revenue");

        latest.Should().Contain("1,154,442").And.Contain("318,628");
        latest.Should().NotContain("381,853");
    }

    // CannaPowder's shape, invented figures: the year's own report states the total without proving it, and
    // the next report proves it. Every surface shows that total, the year's statement included.
    [Fact]
    public async Task Load_OnlyALaterReportProvesTheYear_ShowsItsTotalOnEverySurface()
    {
        const string contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var issuer = AddIssuer();
        Annual(issuer, "0000000001-25-000001", 2024, ("Revenues", 20_000));
        Figures(
            issuer,
            ("0000000001-26-000001", new(2026, 3, 1), SecFiscalPeriod.FullYear),
            new(2024, 1, 1),
            new(2024, 12, 31),
            ("Revenues", 20_000),
            (contract, 100_000),
            ("GrossProfit", 40_000),
            ("CostOfRevenue", 60_000)
        );
        await DbContext.SaveChangesAsync();
        // The later report stamps its comparative into its own year.
        foreach (
            var fact in DbContext
                .Set<FinancialFact>()
                .Local.Where(f => f.AccessionNumber == "0000000001-26-000001")
        )
            fact.FiscalYear = 2025;
        await DbContext.SaveChangesAsync();

        var series = await Sut().GetFinancialFact("LE", "revenue");
        var statement = await Statements().GetFinancialStatement("LE", year: 2024, period: "FY");
        var compared = await Sut().CompareFinancialFact("LE", "revenue", 2024);
        var original = await Sut().GetFinancialFact("LE", "revenue", asOriginallyReported: true);

        series.Should().Contain("100,000");
        statement.Should().Contain("100,000").And.NotContain("20,000,000");
        compared.Should().Contain("100,000");
        original.Should().Contain("20,000");
    }

    // Renmin Tianli: the report on 2015 restates 2014 without a business it left (38.5 million, from 43.8),
    // while the 2015 quarters beside it still hold that business. The year less them is no quarter, and the
    // restatement shows only in the figures of 2014 the proven total takes the place of.
    [Theory]
    [InlineData(Host.Bare)]
    [InlineData(Host.OptedIn)]
    public async Task Tools_TheYearBeforeIsRestated_WorkOutNoFourthQuarter(Host host)
    {
        const string annual = "0001193805-16-002823";
        var issuer = AddIssuer();
        Annual(
            issuer,
            "0001193805-15-000391",
            2014,
            ("Revenues", 42_265.741m),
            ("SalesRevenueNet", 43_752.242m),
            ("GrossProfit", 8_108.298m),
            ("CostOfGoodsSold", 35_643.944m),
            ("OperatingExpenses", 4_605.091m),
            ("OperatingIncomeLoss", 3_503.207m)
        );
        Figures(
            issuer,
            (annual, new(2016, 3, 1), SecFiscalPeriod.FullYear),
            new(2014, 1, 1),
            new(2014, 12, 31),
            ("Revenues", 38_533.474m),
            ("GrossProfit", 5_607.015m),
            ("CostOfGoodsSold", 32_926.459m),
            ("OperatingExpenses", 3_764.095m),
            ("OperatingIncomeLoss", 1_842.920m)
        );
        Annual(
            issuer,
            annual,
            2015,
            ("Revenues", 37_367.956m),
            ("GrossProfit", 8_696.988m),
            ("CostOfGoodsSold", 28_670.968m)
        );
        (string Accession, SecFiscalPeriod Period, DateOnly End, decimal Thousands)[] quarters =
        [
            ("0001193805-15-000732", SecFiscalPeriod.Q1, new(2015, 3, 31), 11_349.836m),
            ("0001193805-15-001362", SecFiscalPeriod.Q2, new(2015, 6, 30), 10_635.970m),
            ("0001193805-15-001884", SecFiscalPeriod.Q3, new(2015, 9, 30), 9_456.786m),
        ];
        foreach (var (accession, period, end, thousands) in quarters)
            Figures(
                issuer,
                (accession, end.AddDays(45), period),
                new(2015, end.Month - 2, 1),
                end,
                ("Revenues", thousands)
            );
        await DbContext.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        var series = await Sut(host).GetFinancialFact("LE", "revenue");
        await Statements(host).GetFinancialStatement("LE", year: 2015, period: "Q4");

        series.Should().Contain("38,533").And.Contain("37,367");
        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Should()
            .NotContain(row => row.PeriodStart == new DateOnly(2015, 10, 1));
        captured
            .Results.OfType<FinancialStatementCapture>()
            .SelectMany(statement => statement.Lines)
            .Should()
            .NotContain(line => line.Concept == "Revenues");
    }

    // Materion's first quarters: 2018 states the total beside a part, 2017 only the part, which its own
    // cost and gross profit contradict. Both figures stay shown.
    [Fact]
    public async Task Load_AnotherFilingStatesOnlyThePart_RefusesTheComparison()
    {
        var issuer = await SeedMaterion();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);
        var shown = await Sut().GetFinancialFact("LE", "revenue");

        totals.Comparable(await Read(totals, issuer)).Should().BeFalse();
        shown.Should().Contain("303,467").And.Contain("16,502");
    }

    // The answer names the reason beside each figure it may not be set against, one and five years back. The
    // years between are Materion's part figures too, so 2018 is refused against each of them. As originally
    // reported, 2017's first quarter is the part as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFinancialFact_APartInAnEarlierYear_NamesTheReasonOnTheRow(
        bool asOriginallyReported
    )
    {
        var issuer = await SeedMaterion();
        Figures(
            issuer,
            ("0001104657-14-000032", new(2014, 5, 1), SecFiscalPeriod.Q1),
            new(2013, 1, 1),
            new(2013, 3, 29),
            ("Revenues", 15_000)
        );
        await DbContext.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        await Sut().GetFinancialFact("LE", "revenue", asOriginallyReported: asOriginallyReported);
        using var optedOut = McpResultCapture.Begin();
        await Sut(Host.Bare)
            .GetFinancialFact("LE", "revenue", asOriginallyReported: asOriginallyReported);

        Refusals(captured)
            .Should()
            .Equal(
                (
                    2018,
                    ChangeRefusal.RevenuePartBesideProvenTotal,
                    ChangeRefusal.RevenuePartBesideProvenTotal
                ),
                (2017, null, null),
                (2013, null, null)
            );
        Refusals(optedOut).Should().OnlyContain(row => row.Year == null && row.FiveYears == null);

        static IEnumerable<(
            int FiscalYear,
            ChangeRefusal? Year,
            ChangeRefusal? FiveYears
        )> Refusals(McpResultCapture.Scope scope) =>
            scope
                .Get<FinancialFactHistoryCapture>()
                .Rows.Select(row =>
                    (row.FiscalYear, row.YearChangeRefusal, row.FiveYearChangeRefusal)
                );
    }

    // A host may read later annual reports and prove no totals. Naming why the change into a year such a
    // report restates is not shown costs it nothing: the figures are the ones already read.
    [Fact]
    public async Task GetFinancialFact_ARestatedYearWithoutProvenTotals_RunsNoQueryForTheReason()
    {
        const string contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
        const string later = "0000000001-25-000001";
        var issuer = AddIssuer();
        Annual(issuer, "0000000001-23-000001", 2022, ("Revenues", 110_000));
        Annual(issuer, "0000000001-24-000001", 2023, ("Revenues", 120_000));
        Annual(issuer, later, 2024, (contract, 80_000));
        Figures(
            issuer,
            (later, new(2025, 3, 1), SecFiscalPeriod.FullYear),
            new(2023, 1, 1),
            new(2023, 12, 31),
            (contract, 70_000)
        );
        AddStatement(issuer, later, new(2025, 3, 1), new(2024, 12, 31), contract, 80_000, 70_000);
        await DbContext.SaveChangesAsync();
        var queries = new QueryCounter();
        await using var db = Fixture.CreateDbContext(options => options.AddInterceptors(queries));

        using var captured = McpResultCapture.Begin();
        await new FinancialFactsTools(
            new StatementFactRepository(db),
            new FinancialConceptRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(db),
            annualFactsReader: AnnualReader(Host.SilentAnnualReader),
            reportedStatementRepository: new ReportedFinancialStatementRepository(db)
        ).GetFinancialFact("LE", "revenue");

        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Select(row => (row.FiscalYear, row.Value, row.YearChangeRefusal))
            .Should()
            .Equal(
                (2024, 80_000_000m, null),
                (2023, 70_000_000m, ChangeRefusal.YearRestatedByLaterReport),
                (2022, 110_000_000m, null)
            );
        // As many as the same answer took before it named the reason. One of them, the concepts, is the check for a
        // filing's own total that every read of the revenue alias makes on the rows it already holds.
        queries.Count.Should().Be(11);
    }

    // Lichen's 2024 report adds up to the same tag that names a part a year later.
    [Fact]
    public async Task Load_TheOtherFilingAddsUpToItsFigure_AllowsTheComparison()
    {
        var issuer = AddIssuer();
        Annual(
            issuer,
            "0001185185-26-001520",
            2025,
            ("Revenues", 809),
            ("RevenueFromContractWithCustomerIncludingAssessedTax", 24_518),
            ("GrossProfit", 9_137),
            ("CostOfRevenue", 15_381)
        );
        Annual(
            issuer,
            "0001213900-25-036244",
            2024,
            ("Revenues", 41_477),
            ("GrossProfit", 25_674),
            ("CostOfRevenue", 15_803)
        );
        await DbContext.SaveChangesAsync();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);
        var figures = await Read(totals, issuer);

        figures.Select(f => f.Value).Should().BeEquivalentTo([24_518_000m, 41_477_000m]);
        totals.Comparable(figures).Should().BeTrue();
    }

    // Sonendo's 2023 report states two cost tags that differ, so only its income statement can show the
    // figure is the total. Its second revenue tag, which states the same figure, is left out here.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Load_OnlyTheStatementNamesTheOtherFigure_FollowsTheStatement(bool stored)
    {
        const string before = "0000950170-24-029257";
        var issuer = AddIssuer();
        Annual(
            issuer,
            "0000950170-25-045214",
            2024,
            ("Revenues", 33_200),
            ("RevenueFromContractWithCustomerExcludingAssessedTax", 31_702),
            ("GrossProfit", 11_842),
            ("CostOfRevenue", 19_860),
            ("OperatingExpenses", 41_208),
            ("OperatingIncomeLoss", -29_366)
        );
        Annual(
            issuer,
            before,
            2023,
            ("Revenues", 43_865),
            ("GrossProfit", 10_722),
            ("CostOfRevenue", 33_143),
            ("CostOfGoodsAndServicesSold", 31_559),
            ("OperatingExpenses", 68_465),
            ("OperatingIncomeLoss", -57_743)
        );
        if (stored)
            AddStatement(issuer, before, new(2024, 3, 13), new(2023, 12, 31), "Revenues", 43_865);
        await DbContext.SaveChangesAsync();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Claims.Should().ContainSingle().Which.Total.Should().Be(31_702_000);
        totals.Comparable(await Read(totals, issuer)).Should().Be(stored);
    }

    // Invented figures. The other company's nine months would make the first one's 20M a slice of its
    // contract revenue, had the two histories been judged as one.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Load_AnotherCompanyInTheBatch_LeavesTheVerdict(bool batched, bool reversed)
    {
        var issuer = AddIssuer();
        var other = AddIssuer("OTHR");
        void Own() =>
            Annual(
                issuer,
                "0000000001-26-000001",
                2025,
                ("Revenues", 20_000),
                ("RevenueFromContractWithCustomerExcludingAssessedTax", 100_000),
                ("GrossProfit", 40_000),
                ("CostOfRevenue", 60_000)
            );
        void Others() =>
            Figures(
                other,
                ("0000000002-25-000003", new(2025, 11, 1), SecFiscalPeriod.Q3),
                new(2025, 1, 1),
                new(2025, 9, 30),
                ("RevenueFromContractWithCustomerExcludingAssessedTax", 70_000)
            );
        foreach (var write in reversed ? new[] { Others, Own } : [Own, Others])
        {
            write();
            await DbContext.SaveChangesAsync();
        }
        Guid[] batch = batched ? [issuer.Id, other.Id] : [issuer.Id];

        var totals = await RevenueTotalFacts.Load(
            OptIn,
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            reversed ? [.. batch.Reverse()] : batch
        );

        var claim = totals.Claims.Should().ContainSingle().Subject;
        (claim.Filing.IssuerId, claim.Part, claim.Total)
            .Should()
            .Be((issuer.Id, 20_000_000m, 100_000_000m));
    }

    // Two companies can file one report, and each states its own income statement in it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Load_AJointFiling_ReadsEachCompanysOwnStatement(bool attested)
    {
        const string joint = "0000000001-26-000001";
        const string contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var parent = AddIssuer();
        var subsidiary = AddIssuer("OTHR");
        foreach (var issuer in new[] { parent, subsidiary })
            Annual(
                issuer,
                joint,
                2025,
                ("Revenues", 20_000),
                (contract, 100_000),
                ("GrossProfit", 40_000),
                ("CostOfRevenue", 60_000)
            );
        AddStatement(parent, joint, new(2026, 3, 1), new(2025, 12, 31), contract, 100_000);
        AddStatement(subsidiary, joint, new(2026, 3, 1), new(2025, 12, 31), "Revenues", 20_000);
        var jointStatements = DbContext.Set<ReportedFinancialStatement>().Local.ToList();
        foreach (var statement in jointStatements)
        {
            var filer = statement.EquityIssuerId == parent.Id;
            statement.Document.XbrlContent = statement.Document.Content;
            DbContext.Add(
                new IssuerCoverStatement
                {
                    Document = statement.Document,
                    EquityIssuerId = statement.EquityIssuerId,
                    AccessionNumber = joint,
                    Form = statement.Form,
                    RegistrantRole = filer
                        ? FilingRegistrantRole.Filer
                        : FilingRegistrantRole.CoRegistrant,
                    RegistrantMember = filer ? null : "filer:SubsidiaryMember",
                }
            );
        }
        await DbContext.SaveChangesAsync();
        var statements = new ReportedFinancialStatementRepository(DbContext);
        if (attested)
        {
            foreach (var statement in jointStatements)
            {
                var ownership = await statements.GetOwnership(statement.Document).SingleAsync();
                statement.Document.ReportedStatementsParseVersion =
                    Document.ReportedStatementsParserVersion;
                statement.Document.ReportedStatementsOwnershipKey = ownership.Key;
                statement.OwnershipKey = ownership.Key;
            }
            await DbContext.SaveChangesAsync();
        }
        (await statements.GetAll().CountAsync()).Should().Be(attested ? 2 : 0);

        var totals = await RevenueTotalFacts.Load(
            OptIn,
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            [parent.Id, subsidiary.Id]
        );

        if (attested)
            totals.Claims.Should().ContainSingle().Which.Filing.IssuerId.Should().Be(parent.Id);
        else
            totals.Claims.Should().BeEmpty();
    }

    // A filing after the day is no evidence on that day's reading, and another filing's tag is none at all.
    // Andersons' figures, with the filings of 2017's first quarter in an invented order.
    [Fact]
    public async Task Load_AnotherFilingStatesTheFigureUnderTheTotalsTag_IsNoEvidence()
    {
        var issuer = AddIssuer();
        Figures(
            issuer,
            ("0000821026-16-000079", new(2016, 5, 6), SecFiscalPeriod.Q1),
            new(2016, 1, 1),
            new(2016, 3, 31),
            ("Revenues", 2_077),
            ("SalesRevenueNet", 887_879),
            ("GrossProfit", 67_755),
            ("CostOfGoodsAndServicesSold", 820_124)
        );
        Figures(
            issuer,
            ("0000821026-18-000026", new(2018, 5, 8), SecFiscalPeriod.Q1),
            new(2017, 1, 1),
            new(2017, 3, 31),
            ("Revenues", 852_016)
        );
        Figures(
            issuer,
            ("0000821026-19-000026", new(2019, 5, 8), SecFiscalPeriod.Q1),
            new(2017, 1, 1),
            new(2017, 3, 31),
            ("SalesRevenueNet", 852_016)
        );
        await DbContext.SaveChangesAsync();

        var totals = await Load(new FinancialFactRepository(DbContext), issuer);

        totals.Comparable(await Read(totals, issuer)).Should().BeFalse();
    }

    // The members belong to the part's tag. The later report names every one of them, which only the
    // part's own figure for the year shows, so the member it dropped does not come back.
    [Fact]
    public async Task GetRevenueBreakdown_ProvenYear_StillReconcilesThePartsMembers()
    {
        var issuer = await Seed();
        Member(issuer, FirstAnnual, new(2025, 3, 27), "le:OldRegionMember", 300_000);
        Member(issuer, SecondAnnual, new(2026, 3, 26), "le:DomesticMember", 1_000_000);
        Member(issuer, SecondAnnual, new(2026, 3, 26), "le:OverseasMember", 154_442);
        await DbContext.SaveChangesAsync();

        var result = await Breakdown().GetRevenueBreakdown("LE");

        result.Should().Contain("1,362,935,000").And.Contain("1,000,000,000");
        result.Should().Contain("154,442,000").And.NotContain("Old Region");
    }

    // Invented: the figure tagged as gross profit is the operating income. The warning reads the revenue
    // and cost history as filed, and the statement works the line out from the proven total.
    [Fact]
    public async Task GrossProfit_ProvenYear_StillShowsTheMistaggedFigure()
    {
        const string accession = "0000000001-26-000001";
        const string contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
        var issuer = AddIssuer();
        Annual(
            issuer,
            accession,
            2025,
            ("Revenues", 20_000),
            (contract, 100_000),
            ("CostOfRevenue", 60_000),
            ("CostsAndExpenses", 81_000),
            ("OperatingIncomeLoss", 19_000),
            ("GrossProfit", 19_000)
        );
        AddStatement(issuer, accession, new(2026, 3, 1), new(2025, 12, 31), contract, 100_000);
        await DbContext.SaveChangesAsync();

        var revenue = await Sut().GetFinancialFact("LE", "revenue");
        var grossProfit = await Sut().GetFinancialFact("LE", "gross-profit");
        var statement = await Statements().GetFinancialStatement("LE", year: 2025, period: "FY");

        revenue.Should().Contain("100,000,000").And.NotContain("20,000,000");
        grossProfit.Should().Contain("19,000,000").And.Contain("Tag warning");
        statement.Should().Contain("40,000,000").And.Contain("tagged as gross profit");
    }

    // The figure of each period as a reader picks it, the alias's first tag first.
    private async Task<List<FinancialFact>> Read(RevenueTotals totals, EquityIssuer issuer)
    {
        var concepts = await DbContext
            .Set<FinancialConcept>()
            .ToDictionaryAsync(c => c.Id, c => c.Tag);
        var ranks = RevenueTotalProof
            .RevenueConcepts.Select((c, rank) => (c.Tag, Rank: rank))
            .ToDictionary(c => c.Tag, c => c.Rank);
        var priority = concepts
            .Where(c => ranks.ContainsKey(c.Value))
            .ToDictionary(c => c.Key, c => ranks[c.Value]);
        var revenue = await new FinancialFactRepository(DbContext)
            .GetConsolidatedByIssuerIds([issuer.Id])
            .Where(f => priority.Keys.Contains(f.FinancialConceptId))
            .ToListAsync();
        return totals
            .Read(revenue)
            .GroupBy(f => (f.PeriodStart, f.PeriodEnd))
            .Select(period => FinancialFactSeriesShaper.PickBestFact(period, priority))
            .ToList();
    }

    private EquityIssuer AddIssuer(string ticker = "LE")
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: "Test issuer"
        );
        DbContext.Add(issuer);
        return issuer;
    }

    private async Task<EquityIssuer> SeedMaterion()
    {
        var issuer = AddIssuer();
        Figures(
            issuer,
            ("0001104657-19-000039", new(2019, 4, 25), SecFiscalPeriod.Q1),
            new(2018, 1, 1),
            new(2018, 3, 30),
            ("Revenues", 11_680),
            ("RevenueFromContractWithCustomerExcludingAssessedTax", 303_467),
            ("GrossProfit", 58_280),
            ("CostOfGoodsAndServicesSold", 245_187)
        );
        Figures(
            issuer,
            ("0001104657-18-000032", new(2018, 4, 26), SecFiscalPeriod.Q1),
            new(2017, 1, 1),
            new(2017, 3, 31),
            ("Revenues", 16_502),
            ("GrossProfit", 43_156),
            ("CostOfGoodsSold", 197_513)
        );
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private void Annual(
        EquityIssuer issuer,
        string accession,
        int year,
        params (string Tag, decimal Thousands)[] figures
    ) =>
        Figures(
            issuer,
            (accession, new(year + 1, 3, 1), SecFiscalPeriod.FullYear),
            new(year, 1, 1),
            new(year, 12, 31),
            figures
        );

    private void Figures(
        EquityIssuer issuer,
        (string Accession, DateOnly Filed, SecFiscalPeriod Period) filing,
        DateOnly start,
        DateOnly end,
        params (string Tag, decimal Thousands)[] figures
    ) =>
        DbContext.AddRange(
            figures.Select(figure => new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConcept = Concept(figure.Tag),
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                Value = figure.Thousands * 1_000,
                FiscalYear = start.Year,
                FiscalPeriod = filing.Period,
                Form =
                    filing.Period == SecFiscalPeriod.FullYear
                        ? DocumentType.TenK
                        : DocumentType.TenQ,
                FiledDate = filing.Filed,
                AccessionNumber = filing.Accession,
                DimensionsKey = "",
            })
        );

    private FinancialConcept Concept(string tag)
    {
        var concept = DbContext.Set<FinancialConcept>().Local.FirstOrDefault(c => c.Tag == tag);
        if (concept != null)
            return concept;
        concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Add(concept);
        return concept;
    }

    private static RevenueTotalsOptIn OptInOf(Host host) => host >= Host.OptedIn ? OptIn : null;

    private static IAnnualFinancialFactsReader AnnualReader(Host host) =>
        host switch
        {
            Host.SilentAnnualReader or Host.OptedInWithSilentAnnualReader => new LaterReportsReader(
                null
            ),
            Host.AnnualReader or Host.OptedInWithAnnualReader => new LaterReportsReader(
                new(
                    new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                    {
                        [AnnualFactsMetric.Revenue] =
                        [
                            FakeAnnualFactsReader.Figure(2024, 1_200_000_000) with
                            {
                                PeriodStart = Start,
                                PeriodEnd = YearEnd,
                            },
                        ],
                    }
                )
            ),
            _ => null,
        };

    // Opting in to later reports is another choice than opting in to proven totals.
    private sealed class LaterReportsReader(AnnualFactsReading reading)
        : IAnnualFinancialFactsReader
    {
        public bool ReadsLaterReports => true;

        public Task<AnnualFactsReading> Read(
            EquityIssuer issuer,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(reading);
    }

    private async Task<ComparableRevenueTotals> Load(
        FinancialFactRepository repository,
        EquityIssuer issuer
    )
    {
        return await RevenueTotalFacts.LoadComparable(
            OptIn,
            repository,
            new FinancialConceptRepository(DbContext),
            [issuer.Id]
        );
    }

    private void Member(
        EquityIssuer issuer,
        string accession,
        DateOnly filed,
        string member,
        decimal thousands
    ) =>
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConcept = Concept("Revenues"),
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = Start,
                PeriodEnd = YearEnd,
                Value = thousands * 1_000,
                FiscalYear = 2024,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = filed,
                AccessionNumber = accession,
                DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(
                    DbContext,
                    ("srt:StatementGeographicalAxis", member)
                ),
            }
        );

    private RevenueBreakdownTools Breakdown(Host host = Host.OptedIn) =>
        new(
            new FinancialFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<RevenueBreakdownTools>(),
            documents: new DocumentRepository(DbContext),
            annualFactsReader: AnnualReader(host),
            revenueTotalsOptIn: OptInOf(host)
        );

    private FinancialStatementTools Statements(Host host = Host.OptedIn) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext),
            annualFactsReader: AnnualReader(host),
            revenueTotalsOptIn: OptInOf(host)
        );

    private FinancialFactsTools Sut(Host host = Host.OptedIn) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(DbContext),
            annualFactsReader: AnnualReader(host),
            revenueTotalsOptIn: OptInOf(host)
        );

    private async Task<EquityIssuer> Seed(bool withStatements = true)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "LE",
            Name: "Lands' End, Inc."
        );
        DbContext.Add(issuer);
        var concepts = new[]
        {
            "Revenues",
            "RevenueFromContractWithCustomerExcludingAssessedTax",
            "GrossProfit",
            "CostOfGoodsAndServicesSold",
            "CostsAndExpenses",
            "OperatingIncomeLoss",
        }
            .Select(tag => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            })
            .ToList();
        DbContext.AddRange(concepts);

        DateOnly may = new(2024, 5, 3);
        DateOnly august = new(2024, 8, 2);
        DateOnly november = new(2024, 11, 1);
        // Each quarterly report states the total alone; a year later the comparative adds the part.
        var first = ("0000950170-24-069354", new DateOnly(2024, 6, 5), SecFiscalPeriod.Q1);
        var second = ("0000950170-24-104054", new DateOnly(2024, 9, 5), SecFiscalPeriod.Q2);
        var third = ("0000950170-24-133682", new DateOnly(2024, 12, 5), SecFiscalPeriod.Q3);
        var firstComparative = (
            "0000950170-25-082338",
            new DateOnly(2025, 6, 5),
            SecFiscalPeriod.Q1
        );
        var secondComparative = (
            "0000950170-25-113837",
            new DateOnly(2025, 9, 9),
            SecFiscalPeriod.Q2
        );
        var thirdComparative = (
            "0001193125-25-312757",
            new DateOnly(2025, 12, 9),
            SecFiscalPeriod.Q3
        );
        Period(first, Start, may, null, 285_471);
        Period(second, Start, august, null, 602_644);
        Period(second, new(2024, 5, 4), august, null, 317_173);
        Period(third, Start, november, null, 921_272);
        Period(third, new(2024, 8, 3), november, null, 318_628);
        Period(firstComparative, Start, may, 228_727, 285_471, 138_980, 146_491, null, 2_233);
        Period(secondComparative, Start, august, 499_089, 602_644, 290_865, 311_779, null, 4_719);
        Period(
            secondComparative,
            new(2024, 5, 4),
            august,
            270_361,
            317_173,
            151_885,
            165_288,
            null,
            2_486
        );
        Period(thirdComparative, Start, november, 772_589, 921_272, 452_010, 469_262, null, 14_006);
        Period(
            thirdComparative,
            new(2024, 8, 3),
            november,
            273_501,
            318_628,
            161_145,
            157_483,
            null,
            9_287
        );
        foreach (
            var (accession, filed) in new[]
            {
                (FirstAnnual, new DateOnly(2025, 3, 27)),
                (SecondAnnual, new DateOnly(2026, 3, 26)),
            }
        )
        {
            Period(
                (accession, filed, SecFiscalPeriod.FullYear),
                Start,
                YearEnd,
                1_154_442,
                1_362_935,
                653_345,
                709_590,
                602_388,
                50_957
            );
            if (withStatements)
                AddStatement(
                    issuer,
                    accession,
                    filed,
                    YearEnd,
                    "RevenueFromContractWithCustomerExcludingAssessedTax",
                    1_362_935
                );
        }
        await DbContext.SaveChangesAsync();
        return issuer;

        // In the order of the concepts above, a figure the filing does not state left out.
        void Period(
            (string Accession, DateOnly Filed, SecFiscalPeriod Period) filing,
            DateOnly start,
            DateOnly end,
            params decimal?[] thousands
        ) =>
            DbContext.AddRange(
                thousands
                    .Zip(concepts)
                    .Where(figure => figure.First != null)
                    .Select(figure => new FinancialFact
                    {
                        EquityIssuerId = issuer.Id,
                        FinancialConcept = figure.Second,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = start,
                        PeriodEnd = end,
                        Value = figure.First.Value * 1_000,
                        FiscalYear = 2024,
                        FiscalPeriod = filing.Period,
                        Form =
                            filing.Period == SecFiscalPeriod.FullYear
                                ? DocumentType.TenK
                                : DocumentType.TenQ,
                        FiledDate = filing.Filed,
                        AccessionNumber = filing.Accession,
                        DimensionsKey = "",
                    })
            );
    }

    // The report's headline, prior-year comparative and any breakdown in the same columns.
    private void AddStatement(
        EquityIssuer issuer,
        string accession,
        DateOnly filed,
        DateOnly yearEnd,
        string tag,
        decimal thousands,
        decimal? yearBefore = null,
        bool quarter = false,
        ReportedStatementRow[] members = null
    )
    {
        var form = quarter ? DocumentType.TenQ : DocumentType.TenK;
        var years = yearBefore == null ? new[] { yearEnd } : [yearEnd, yearEnd.AddYears(-1)];
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes(form.DisplayName) };
        DbContext.Add(
            new ReportedFinancialStatement
            {
                EquityIssuerId = issuer.Id,
                Document = new Document
                {
                    Issuer = issuer,
                    Content = new File
                    {
                        Name = accession,
                        Extension = "txt",
                        ContentType = "text/plain",
                        Size = content.Bytes.Length,
                        FileContent = content,
                    },
                    DocumentType = form,
                    AccessionNumber = accession,
                    ReportingDate = filed,
                    ReportingForDate = yearEnd,
                    LineCount = 1,
                },
                AccessionNumber = accession,
                Kind = ReportedStatementKind.Income,
                RoleUri = "http://www.example.com/role/income",
                FiscalYear = yearEnd.AddDays(-60).Year,
                FiscalPeriod = quarter ? SecFiscalPeriod.Q1 : SecFiscalPeriod.FullYear,
                PrimaryPeriodEnd = yearEnd,
                Form = form,
                FiledDate = filed,
                Scale = 1_000,
                Payload = JsonSerializer.Serialize(
                    new ReportedStatementPayload
                    {
                        Columns =
                        [
                            .. years.Select(end => new ReportedStatementColumn
                            {
                                Label = "Year",
                                PeriodEnd = end,
                                Duration = quarter ? "3 Months Ended" : "12 Months Ended",
                                Currency = "USD",
                                Scale = 1_000,
                            }),
                        ],
                        Rows =
                        [
                            new()
                            {
                                Label = "Net revenue",
                                Taxonomy = "us-gaap",
                                Concept = tag,
                                Values = yearBefore == null ? [thousands] : [thousands, yearBefore],
                            },
                            .. members ?? [],
                        ],
                    }
                ),
            }
        );
    }

    private static ReportedStatementRow Member(
        string tag,
        string axis,
        string member,
        decimal? current,
        decimal previous
    ) =>
        new()
        {
            Label = "Revenue",
            Taxonomy = "us-gaap",
            Concept = tag,
            PresentationContext = $"defref_srt_{axis}Axis=us-gaap_{member}Member",
            Values = [current, previous],
        };

    private sealed class QueryCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
