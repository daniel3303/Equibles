using System.Data.Common;
using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// European per-share figures tagged in a currency the report's money does not use, through complete extractions over
/// rows an earlier read left: which currency is stored, and that the row of the other one goes and nothing else does.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class PerShareCurrencyExtractionTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Eps = EsefPerShareReport.BasicEps;
    private const string Paid = EsefPerShareReport.Dividend;
    private const string Proposed =
        "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthorisedForIssueButNotRecognisedAsDistributionToOwnersPerShare";

    private EquityIssuer _issuer;

    public PerShareCurrencyExtractionTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // Rows stored before facts carried a source read as Company Facts, those since as filing XBRL.
    [Theory]
    [InlineData(FinancialFactSource.CompanyFacts)]
    [InlineData(FinancialFactSource.FilingXbrl)]
    public async Task Extract_RowOfAnEarlierReadInTheFiledCurrency_GoesWhateverItsSource(
        FinancialFactSource source
    )
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        await Extract(report);
        await Store(report, Eps, 2025, 0.79m, "AED/shares", source);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 EUR/shares");
    }

    // Two files of one report hold the same figure. Reading one says nothing about the rows of the other.
    [Fact]
    public async Task Extract_RowOfAnotherFile_IsLeftToItsOwnRead()
    {
        var report = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        var copy = await Seed(2025, Report().Build(Lei, "EUR", "AED"), edition: 1);
        await Extract(copy);
        await Store(copy, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.CompanyFacts);

        await Extract(report);

        (await Stored(copy))
            .Should()
            .Equal($"{Eps} 2025 0.79 AED/shares", $"{Eps} 2025 0.79 EUR/shares");
    }

    // Schouw & Co.'s interim report for the third quarter of 2024 tags its money in euros and prints "Earnings per
    // share (DKK)". No other report of the issuer is stored.
    [Fact]
    public async Task Extract_PagePrintsTheFiledCurrency_KeepsItAndWithdrawsTheEarlierRestatement()
    {
        var report = await Seed(
            2024,
            await Excerpt("schouw-2024-q3"),
            lei: "213800V2R9WMMZASKK57",
            end: new DateOnly(2024, 9, 30)
        );
        await Extract(report);
        var filed = await Stored(report);
        filed.Should().HaveCount(10).And.OnlyContain(row => row.EndsWith("DKK/shares"));
        await CopyRowsTo(report, "EUR/shares", FinancialFactSource.FilingXbrl);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal(filed);
    }

    // Atalaya Mining's 2024 report is in euros and declares its dividend in US dollars: "a final dividend of US$0.04".
    [Fact]
    public async Task Extract_DividendPrintedInAnotherCurrency_StaysInIt()
    {
        var report = await Seed(2024, await Excerpt("atalaya-2024"), lei: "549300QNQPXVRXGXOX56");
        await Extract(report);
        await CopyRowsTo(report, "EUR/shares", FinancialFactSource.FilingXbrl);

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal($"{Proposed} 2023 0.04 USD/shares", $"{Proposed} 2024 0.03 USD/shares");
    }

    // Heijmans' 2025 report prints "€ 2,37" and files it in dirhams, times a million. The scale gate withholds it, so
    // the row an earlier read stored holds a false amount in a false currency.
    [Fact]
    public async Task Extract_FigureWithheldForItsScale_LeavesNoRowInEitherCurrency()
    {
        var report = await Seed(2025, await Excerpt("heijmans-2025"), lei: "724500OUE3PCA809DZ79");
        var json = await Seed(
            2025,
            Json("724500OUE3PCA809DZ79", Proposed, 2025, "2370000.0", "AED"),
            XbrlType.JsonXbrl,
            "724500OUE3PCA809DZ79"
        );
        await StoreConcept(Proposed);
        foreach (var file in new[] { report, json })
            await Store(
                file,
                Proposed,
                2025,
                2_370_000m,
                "AED/shares",
                FinancialFactSource.CompanyFacts
            );

        await ExtractTwice(report);
        await ExtractTwice(json);

        (await Stored(report)).Should().BeEmpty();
        // The JSON copy has no page: it follows the file that has one.
        (await Stored(json))
            .Should()
            .BeEmpty();
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().ToListAsync())
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.Unit == "EUR/shares" && row.Value == 2_370_000m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_JsonCopyOfAPrintedDividend_FollowsItWhicheverIsReadFirst(
        bool jsonFirst
    )
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .Text("Dividend per share, EUR")
                .PerShare(Paid, 2025, "0,29")
                .Build(Lei, "EUR", "AED")
        );
        var json = await Seed(2025, Json(Lei, Paid, 2025, "0.29", "AED"), XbrlType.JsonXbrl);

        if (jsonFirst)
        {
            await Extract(json);
            (await Stored(json)).Should().Equal($"{Paid} 2025 0.29 AED/shares");
        }
        await Extract(report);
        await DbContext.Entry(json).ReloadAsync();
        // Only a copy that stores the currency decided against is read again.
        json.XbrlFactsVersion.Should()
            .Be(jsonFirst ? 0 : XbrlFactExtractionService.CurrentVersion - 1);
        await ExtractTwice(json);

        (await Stored(report)).Should().Equal($"{Paid} 2025 0.29 EUR/shares");
        (await Stored(json)).Should().Equal($"{Paid} 2025 0.29 EUR/shares");
    }

    // Ence's 2023 report states two dividends of that year on one line: 0.274 tagged in euros and 0.29 in dirhams. Both
    // print euros, but one line, year and currency holds one amount, so each stays as filed.
    [Fact]
    public async Task Extract_TwoAmountsOnOneLine_LeavesBothAsFiled()
    {
        var report = await Seed(2023, await Excerpt("ence-2023"), lei: "95980020140005309084");

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal($"{Paid} 2023 0.274 EUR/shares", $"{Paid} 2023 0.29 AED/shares");
    }

    // The company reported in euros for 2024 and in dollars for 2025. What another report uses never becomes the
    // currency of a figure; it only shields a filed one.
    [Theory]
    [InlineData("AED", "USD/shares")]
    [InlineData("EUR", "EUR/shares")]
    public async Task Extract_ReportingCurrencyChangedBetweenYears_OnlyShieldsTheFiledOne(
        string filed,
        string stored
    )
    {
        var earlier = await Seed(
            2024,
            new EsefPerShareReport().Money("Revenue", 2024, "5").Build(Lei)
        );
        var report = await Seed(2025, Report().Build(Lei, "USD", filed));
        await Extract(earlier);

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 {stored}");
    }

    [Fact]
    public async Task Due_StoredRowsLeaveTheCurrencyInDoubt_PicksThoseReportsOnce()
    {
        var leftover = await Seed(2025, Report().Build(Lei, "EUR", "AED"));
        await Extract(leftover);
        await Store(leftover, Eps, 2025, 0.79m, "AED/shares", FinancialFactSource.CompanyFacts);
        // This report holds only a restated row; the next year's states the same amount in kroner.
        var restated = await Seed(
            2023,
            new EsefPerShareReport()
                .Money("Revenue", 2023, "6")
                .PerShare(Eps, 2023, "20,90")
                .Build(Lei)
        );
        var kroner = await Seed(
            2024,
            new EsefPerShareReport()
                .Money("Revenue", 2024, "6")
                .PerShare(Eps, 2023, "20,90")
                .Build(Lei, "DKK")
        );
        var clean = await Seed(
            2022,
            new EsefPerShareReport()
                .Money("Revenue", 2022, "6")
                .PerShare(Eps, 2022, "1,10")
                .Build(Lei)
        );
        var reports = new[] { leftover, restated, kroner, clean };
        foreach (var report in reports.Skip(1))
            await Extract(report);
        await StoredBeforeAnyRestatement();

        // Extract stamps what it read, so nothing is due until the reports are as an earlier version left them.
        (await Due())
            .Should()
            .BeEmpty();
        foreach (var report in reports)
            report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion - 1;
        await DbContext.SaveChangesAsync();
        (await Due()).Should().BeEquivalentTo([leftover.Id, restated.Id, kroner.Id]);
    }

    // The old rule restated the dividend in euros and no other report repeats the amount, so nothing the store holds
    // contradicts it. The page prints US dollars.
    [Fact]
    public async Task Due_OnlyTraceIsTheRestatedRow_PicksTheReport()
    {
        var report = await Seed(2024, await Excerpt("atalaya-2024"), lei: "549300QNQPXVRXGXOX56");
        await Extract(report);
        await DbContext
            .Set<FinancialFact>()
            .Where(f => f.Unit == "USD/shares")
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Unit, "EUR/shares"));
        report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion - 1;
        await DbContext.SaveChangesAsync();

        (await Due()).Should().Equal(report.Id);
        await ExtractTwice(report);

        (await Stored(report)).Should().OnlyContain(row => row.EndsWith("USD/shares"));
    }

    // A filer's own line is money per share like any other: it joins the replay, and its xBRL-JSON copy follows it.
    [Fact]
    public async Task Extract_FilersOwnPerShareConcept_IsReplayedAndFollowedByTheJsonCopy()
    {
        var report = await Seed(
            2025,
            OwnConcept(
                new EsefPerShareReport()
                    .Money("Revenue", 2025, "6")
                    .Text("Dividend per share, EUR")
                    .PerShare(Paid, 2025, "0,29")
                    .Build(Lei, "EUR", "AED")
            )
        );
        var json = await Seed(
            2025,
            OwnConcept(Json(Lei, Paid, 2025, "0.29", "AED")),
            XbrlType.JsonXbrl
        );
        await Extract(json);
        (await Stored(json)).Should().Equal("abc:DividendPerShare 2025 0.29 AED/shares");
        await StoredBeforeAnyRestatement();
        (await Due()).Should().Equal(json.Id);

        await Extract(report);
        await Extract(json);

        (await Stored(report)).Should().Equal("abc:DividendPerShare 2025 0.29 EUR/shares");
        (await Stored(json)).Should().Equal("abc:DividendPerShare 2025 0.29 EUR/shares");
    }

    // Two currencies filed for one line, both printed in a third. Restating both would leave one figure of two.
    [Theory]
    [InlineData("0,29", "0,29")]
    [InlineData("0,29", "0,31")]
    public async Task Extract_TwoFiledCurrenciesWithOnePrint_KeepsBoth(string first, string second)
    {
        const string unit =
            "<xbrli:unit id=\"usd\"><xbrli:divide><xbrli:unitNumerator><xbrli:measure>iso4217:USD</xbrli:measure>"
            + "</xbrli:unitNumerator><xbrli:unitDenominator><xbrli:measure>xbrli:shares</xbrli:measure>"
            + "</xbrli:unitDenominator></xbrli:divide></xbrli:unit></ix:resources>";
        var envelope = new EsefPerShareReport()
            .Money("Revenue", 2025, "6")
            .Text("Dividend per share, £")
            .PerShare(Paid, 2025, first)
            .Text("Dividend per share, £")
            .PerShare(Paid, 2025, second)
            .Build(Lei, "EUR", "AED")
            .Replace("</ix:resources>", unit);
        var last = envelope.LastIndexOf("unitRef=\"eps\"", StringComparison.Ordinal);
        envelope = envelope[..last] + "unitRef=\"usd\"" + envelope[(last + 13)..];
        var report = await Seed(2025, envelope);

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal(
                $"{Paid} 2025 {first.Replace(',', '.')} AED/shares",
                $"{Paid} 2025 {second.Replace(',', '.')} USD/shares"
            );
    }

    // "12p" tagged as 12: a hundred times too large in pounds. The scale gate keeps it back until the amount is settled.
    [Theory]
    [InlineData(null, false, "")]
    [InlineData(-2, false, "0.12 GBP/shares")]
    [InlineData(null, true, "0.12 GBP/shares")]
    public async Task Extract_RestatedFigurePrintedInPence_IsStoredOnlyOnceItsAmountIsSettled(
        int? scale,
        bool witness,
        string stored
    )
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .Text("Dividend per share, pence")
                .PerShare(Paid, 2025, "12", scale)
                .Build(Lei, "GBP", "AED")
        );
        if (witness)
            await Extract(
                await Seed(
                    2026,
                    new EsefPerShareReport()
                        .Money("Revenue", 2026, "6")
                        .PerShare(Paid, 2025, "0,12")
                        .Build(Lei, "GBP")
                )
            );

        await ExtractTwice(report);

        (await Stored(report))
            .Should()
            .Equal(stored == "" ? [] : new[] { $"{Paid} 2025 {stored}" });
        (
            await DbContext
                .Set<FinancialFactRefusal>()
                .AsNoTracking()
                .Where(row => row.DocumentId == report.Id)
                .Select(row => row.Value)
                .ToListAsync()
        )
            .Should()
            .Equal(scale == null ? [12m] : Array.Empty<decimal>());
    }

    // The earlier report states its money in kroner and, translated, in euros. Its kroner still shield the filed one.
    [Fact]
    public async Task Extract_AnotherReportStatesMoneyInTwoCurrencies_EachShieldsTheFiledOne()
    {
        var earlier = await Seed(
            2024,
            new EsefPerShareReport().Money("Revenue", 2024, "5").Build(Lei)
        );
        await Extract(earlier);
        await Store(earlier, "Revenue", 2024, 37m, "DKK", FinancialFactSource.FilingXbrl);
        var report = await Seed(2025, Report().Build(Lei, "EUR", "DKK"));

        await ExtractTwice(report);

        (await Stored(report)).Should().Equal($"{Eps} 2025 0.79 DKK/shares");
    }

    // The worker stops right after this file's old row went. The copy that still holds the wrong currency has nothing
    // left to be found by, so it must have been sent back before.
    [Fact]
    public async Task Extract_StoppedAfterTheOldRowWent_HasAlreadySentTheJsonCopyBack()
    {
        var report = await Seed(2025, await Excerpt("heijmans-2025"), lei: "724500OUE3PCA809DZ79");
        var json = await Seed(
            2025,
            Json("724500OUE3PCA809DZ79", Proposed, 2025, "2370000.0", "AED"),
            XbrlType.JsonXbrl,
            "724500OUE3PCA809DZ79"
        );
        await StoreConcept(Proposed);
        foreach (var file in new[] { report, json })
            await Store(
                file,
                Proposed,
                2025,
                2_370_000m,
                "AED/shares",
                FinancialFactSource.CompanyFacts
            );
        json.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await DbContext.SaveChangesAsync();

        try
        {
            await Extract(report, new StopAfterDeleting("AED/shares"));
        }
        catch (IOException)
        {
            // The stop itself.
        }
        await DbContext.Entry(json).ReloadAsync();

        (await Stored(report)).Should().BeEmpty();
        json.XbrlFactsVersion.Should().Be(0);
    }

    // The inline file is still being written when the copy is read. What the copy knew before it waited is out of date.
    [Fact]
    public async Task Extract_JsonCopyReadWhileTheInlineFileIsWritten_TakesWhatThatFileCameTo()
    {
        var report = await Seed(2025, Report().Build(Lei));
        report.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        await StoreConcept(Paid);
        var json = await Seed(2025, Json(Lei, Paid, 2025, "0.29", "AED"), XbrlType.JsonXbrl);
        await using var context = Fixture.CreateDbContext();
        var gate = new BalanceSheetRefusalGate(
            ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), context)),
            NullLogger<BalanceSheetRefusalGate>()
        );
        Task read;
        await using (await gate.HoldEsef(report, null, CancellationToken.None))
        {
            read = Task.Run(() => ExtractAlone(json));
            await WaitForIssuerLock();
            await Store(report, Paid, 2025, 0.29m, "EUR/shares", FinancialFactSource.FilingXbrl);
        }
        await read;

        (await Stored(json)).Should().Equal($"{Paid} 2025 0.29 EUR/shares");
    }

    // A host reconciles in the transaction that settles the currency. It sees the old row gone and the JSON copy sent
    // back at once, and nobody else sees either before the commit.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extract_WithAPolicy_CommitsTheCurrencyAndTheJsonRequestTogether(bool fails)
    {
        var report = await Seed(2025, await Excerpt("heijmans-2025"), lei: "724500OUE3PCA809DZ79");
        var json = await Seed(
            2025,
            Json("724500OUE3PCA809DZ79", Proposed, 2025, "2370000.0", "AED"),
            XbrlType.JsonXbrl,
            "724500OUE3PCA809DZ79"
        );
        await StoreConcept(Proposed);
        foreach (var file in new[] { report, json })
            await Store(
                file,
                Proposed,
                2025,
                2_370_000m,
                "AED/shares",
                FinancialFactSource.CompanyFacts
            );
        json.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        json.XbrlFactsAttempts = 2;
        await DbContext.SaveChangesAsync();
        (int, string, int, int) before = (1, null, XbrlFactExtractionService.CurrentVersion, 2);
        (int, string, int, int) settled = (0, "EUR/shares", 0, 0);
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                (await State(db, token)).Should().Be(settled);
                await using var outside = Fixture.CreateDbContext();
                (await State(outside, token)).Should().Be(before);
                if (fails)
                    throw new InvalidOperationException("Reconciliation failed");
            }
        );
        await using var services = Services(observer);

        var extract = () => ExtractIn(services, report);

        if (fails)
            await extract.Should().ThrowAsync<InvalidOperationException>();
        else
            await extract();
        observer.Publications.Should().Be(1);
        (await State(DbContext, CancellationToken.None)).Should().Be(fails ? before : settled);

        async Task<(int Rows, string Withheld, int Version, int Attempts)> State(
            EquiblesFinancialDbContext db,
            CancellationToken token
        )
        {
            var copy = await db.Set<Document>()
                .Where(d => d.Id == json.Id)
                .Select(d => new { d.XbrlFactsVersion, d.XbrlFactsAttempts })
                .SingleAsync(token);
            return (
                await db.Set<FinancialFact>()
                    .CountAsync(f => f.DocumentId == report.Id && f.Unit == "AED/shares", token),
                await db.Set<FinancialFactRefusal>()
                    .Where(f => f.DocumentId == report.Id)
                    .Select(f => f.Unit)
                    .SingleOrDefaultAsync(token),
                copy.XbrlFactsVersion,
                copy.XbrlFactsAttempts
            );
        }
    }

    // The inline file is given another period while the first attempt fails. The second finds no file to follow, so what
    // the first took from it no longer counts.
    [Fact]
    public async Task Extract_RetriedJsonCopyWhoseInlineFileIsGone_TakesNoCurrencyFromTheFailedAttempt()
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .Text("Dividend per share, EUR")
                .PerShare(Paid, 2025, "0,29")
                .Build(Lei, "EUR", "AED")
        );
        await Extract(report);
        var json = await Seed(
            2025,
            Json(Lei, Paid, 2025, "0.29", "AED").Replace(":Revenue", ":ProfitLoss"),
            XbrlType.JsonXbrl
        );
        var attempts = new List<string>();
        var observer = new FactWriteObserver(
            async (db, token) =>
            {
                attempts.Add(
                    await db.Set<FinancialFact>()
                        .Where(f => f.DocumentId == json.Id && f.FinancialConcept.Tag == Paid)
                        .Select(f => f.Unit)
                        .SingleAsync(token)
                );
                if (attempts.Count > 1)
                    return;
                await using var other = Fixture.CreateDbContext();
                await other
                    .Set<Document>()
                    .Where(d => d.Id == report.Id)
                    .ExecuteUpdateAsync(
                        set => set.SetProperty(d => d.ReportingForDate, new DateOnly(2024, 12, 31)),
                        token
                    );
                throw new TimeoutException();
            }
        );
        await using var services = Services(observer);

        await ExtractIn(services, json);

        attempts.Should().Equal("EUR/shares", "AED/shares");
        (await Stored(json)).Should().Equal($"{Paid} 2025 0.29 AED/shares");
    }

    // One place of a dividend cannot be read. As filed, the readable places state the same currency, so the old row
    // seems safe; they take euros under the lock, and it has to go. They contradict each other and store nothing, so
    // only the unreadable place makes the host take part.
    [Fact]
    public async Task Extract_UnreadablePlaceOnceStatedInTheFiledCurrency_WithdrawsTheOldRowWithThePolicy()
    {
        var report = await Seed(
            2025,
            new EsefPerShareReport()
                .Money("Revenue", 2025, "6")
                .Text("Dividend per share, EUR")
                .PerShare(Paid, 2025, "0,29")
                .Text("Dividend per share, EUR")
                .PerShare(Paid, 2025, "0,31")
                .Text("Dividend per share, EUR")
                .PerShare(Paid, 2025, "1.234.56")
                .Build(Lei, "EUR", "AED")
        );
        await StoreConcept(Paid);
        await Store(report, Paid, 2025, 123_456m, "AED/shares", FinancialFactSource.FilingXbrl);
        var rows = new List<int>();
        var observer = new FactWriteObserver(
            async (db, token) =>
                rows.Add(
                    await db.Set<FinancialFact>()
                        .CountAsync(f => f.FinancialConcept.Tag == Paid, token)
                ),
            Paid
        );
        await using var services = Services(observer);

        await ExtractIn(services, report);

        rows.Should().Equal(0);
        (await Stored(report)).Should().BeEmpty();
        (await DbContext.Set<FinancialFactRefusal>().AsNoTracking().SingleAsync())
            .Rule.Should()
            .Be(nameof(UnreadableFigureRule.UnreadableFigure));
    }

    // Basic earnings of 0.79 per share, printed without a currency.
    private static EsefPerShareReport Report() =>
        new EsefPerShareReport()
            .Money("Revenue", 2025, "6")
            .Text("Basic")
            .PerShare(Eps, 2025, "0,79");

    // The filer's own dividend line instead of the standard one.
    private static string OwnConcept(string envelope) =>
        envelope
            .Replace($"ifrs-full:{Paid}", "abc:DividendPerShare")
            .Replace("<html ", "<html xmlns:abc=\"http://www.example.com/2025\" ")
            .Replace(
                "\"namespaces\": {",
                "\"namespaces\": { \"abc\": \"http://www.example.com/2025\","
            );

    // Rows this old were never restated, so only their currency can bring a report back.
    private Task StoredBeforeAnyRestatement() =>
        DbContext
            .Set<FinancialFact>()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(
                    f => f.CreationTime,
                    new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
                )
            );

    private async Task WaitForIssuerLock()
    {
        await using var watcher = Fixture.CreateDbContext();
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var waiting = await watcher
                .Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted"
                )
                .SingleAsync();
            if (waiting > 0)
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The copy never waited for the issuer.");
    }

    // A context of its own: the test's own one is writing meanwhile.
    private async Task ExtractAlone(Document document)
    {
        await using var own = Fixture.CreateDbContext();
        await Service(own)
            .Extract(
                await own.Set<Document>()
                    .Include(d => d.Issuer)
                    .Include(d => d.XbrlContent)
                        .ThenInclude(f => f.FileContent)
                    .SingleAsync(d => d.Id == document.Id),
                CancellationToken.None
            );
    }

    // Fails the first command after the one that deleted a fact stored in this unit.
    private sealed class StopAfterDeleting(string unit) : DbCommandInterceptor
    {
        private bool _deleted;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (_deleted)
                throw new IOException("stopped");
            _deleted =
                command.CommandText.Contains(
                    "DELETE FROM \"FinancialFact\"",
                    StringComparison.Ordinal
                ) && command.Parameters.Cast<DbParameter>().Any(p => unit.Equals(p.Value));
        }
    }

    private Task<List<Guid>> Due() =>
        PerShareCurrencyReplay.Due(
            DbContext,
            new DocumentRepository(DbContext).GetLiveDocuments(),
            CancellationToken.None
        );

    private static Task<string> Excerpt(string name) =>
        System.IO.File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Esef",
                $"{name}-per-share-excerpt.xhtml"
            )
        );

    private async Task ExtractTwice(Document document)
    {
        await Extract(document);
        var once = await Rows(document);
        await Extract(document);
        (await Rows(document)).Should().Equal(once);
    }

    private async Task Extract(Document document, IInterceptor interceptor = null)
    {
        await DbContext.Entry(document).ReloadAsync();
        await using var context = Fixture.CreateDbContext(options =>
        {
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        await Service(context).Extract(document, CancellationToken.None);
        if (document.XbrlType != XbrlType.JsonXbrl)
        {
            document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
            await DbContext.SaveChangesAsync();
        }
    }

    // Every scope has a context of its own, so a read or write outside the publication shows.
    private ServiceProvider Services(IFinancialFactWritePolicy policy) =>
        new ServiceCollection()
            .AddSingleton(policy)
            .AddScoped(_ =>
                Fixture.CreateDbContext(
                    null,
                    npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.Zero, null)
                )
            )
            .AddScoped<FinancialConceptRepository>()
            .BuildServiceProvider(validateScopes: true);

    private async Task ExtractIn(ServiceProvider services, Document document)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await DbContext.Entry(document).ReloadAsync(limit.Token);
        await Service(services.GetRequiredService<IServiceScopeFactory>())
            .Extract(document, limit.Token);
    }

    private static XbrlFactExtractionService Service(EquiblesFinancialDbContext context) =>
        Service(
            ServiceScopeSubstitute.Create(
                (typeof(EquiblesFinancialDbContext), context),
                (typeof(FinancialConceptRepository), new FinancialConceptRepository(context))
            )
        );

    private static XbrlFactExtractionService Service(IServiceScopeFactory scopes)
    {
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(ci => ((File)ci[0]).FileContent.Bytes);
        return new XbrlFactExtractionService(
            scopes,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>()
        );
    }

    private async Task<Document> Seed(
        int year,
        string envelope,
        XbrlType type = XbrlType.InlineIxbrl,
        string lei = Lei,
        int edition = 0,
        DateOnly? end = null
    )
    {
        _issuer ??= new EquityIssuer
        {
            Name = "Example Industries",
            LegalEntityIdentifier = lei,
            FiscalYearEndMonth = 12,
            FiscalYearEndDay = 31,
        };
        var compressed = GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            Issuer = _issuer,
            Content = StoredFile([0x20]),
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = end ?? new DateOnly(year, 12, 31),
            ReportingDate = new DateOnly(year + 1, 3, 31),
            AccessionNumber = $"{lei}-{year}1231-{(int)type}{edition}",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = type,
            XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1,
            XbrlContent = StoredFile(compressed),
            XbrlUncompressedSize = envelope.Length,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static File StoredFile(byte[] bytes) =>
        new()
        {
            Name = "report",
            Extension = "gz",
            ContentType = "application/gzip",
            Size = bytes.Length,
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = bytes },
        };

    private static string Json(string lei, string tag, int year, string value, string currency) =>
        $$"""
            {
              "documentInfo": {
                "documentType": "https://xbrl.org/2021/xbrl-json",
                "taxonomy": ["https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs_entry_point.xsd"],
                "namespaces": {
                  "ifrs-full": "https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full",
                  "iso4217": "http://www.xbrl.org/2003/iso4217",
                  "scheme": "http://standards.iso.org/iso/17442",
                  "xbrl": "https://xbrl.org/2021",
                  "xbrli": "http://www.xbrl.org/2003/instance"
                }
              },
              "facts": {
                "f1": {
                  "value": "6",
                  "decimals": 0,
                  "dimensions": {
                    "concept": "ifrs-full:Revenue",
                    "entity": "scheme:{{lei}}",
                    "period": "{{year}}-01-01T00:00:00/{{year + 1}}-01-01T00:00:00",
                    "unit": "iso4217:EUR"
                  }
                },
                "f2": {
                  "value": "{{value}}",
                  "decimals": 2,
                  "dimensions": {
                    "concept": "ifrs-full:{{tag}}",
                    "entity": "scheme:{{lei}}",
                    "period": "{{year}}-01-01T00:00:00/{{year + 1}}-01-01T00:00:00",
                    "unit": "iso4217:{{currency}}/xbrli:shares"
                  }
                }
              }
            }
            """;

    private async Task StoreConcept(string tag)
    {
        DbContext.Add(new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = tag });
        await DbContext.SaveChangesAsync();
    }

    private async Task Store(
        Document document,
        string tag,
        int year,
        decimal value,
        string unit,
        FinancialFactSource source
    )
    {
        var concept = await DbContext.Set<FinancialConcept>().SingleAsync(c => c.Tag == tag);
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = document.EquityIssuerId,
                FinancialConceptId = concept.Id,
                DocumentId = document.Id,
                Unit = unit,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                Value = value,
                FiscalYear = year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = document.DocumentType,
                FiledDate = document.ReportingDate,
                AccessionNumber = document.AccessionNumber,
                DimensionsKey = "",
                Source = source,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    // What the earlier rule stored for these figures: the same amounts under the report's own currency.
    private async Task CopyRowsTo(Document document, string unit, FinancialFactSource source)
    {
        foreach (var fact in await Facts(document).ToListAsync())
        {
            fact.Id = Guid.NewGuid();
            fact.Unit = unit;
            fact.Source = source;
            DbContext.Add(fact);
        }
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private IQueryable<FinancialFact> Facts(Document document) =>
        DbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact => fact.DocumentId == document.Id && fact.Unit.EndsWith("/shares"));

    private async Task<List<string>> Stored(Document document) => (
            await Facts(document)
                .Select(fact => new
                {
                    fact.FinancialConcept.Tag,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    fact.Value,
                    fact.Unit,
                })
                .ToListAsync()
        ).Select(fact => string.Create(CultureInfo.InvariantCulture, $"{fact.Tag} {fact.PeriodEnd:yyyy} {fact.Value:0.######} {fact.Unit}")).Order(StringComparer.Ordinal).ToList();

    private async Task<List<(Guid, decimal, string)>> Rows(Document document) =>
        (
            await DbContext
                .Set<FinancialFact>()
                .AsNoTracking()
                .Where(fact => fact.DocumentId == document.Id)
                .OrderBy(fact => fact.Id)
                .ToListAsync()
        )
            .Select(fact => (fact.Id, fact.Value, fact.Unit))
            .ToList();
}
