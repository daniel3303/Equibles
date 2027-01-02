using System.Xml.Linq;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.HostedService.Services.Signals;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;
using FileContent = Equibles.Media.Data.Models.FileContent;

namespace Equibles.IntegrationTests.InsiderTrading;

/// <summary>
/// Recorded ownership filings with their amendments, through ingest in both arrival orders and
/// through the re-read of what the old rules had left stored: every trade the amendment does not
/// restate is there, each once.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class InsiderFilingFamilyTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Sales = "0000899140-26-000825";
    private const string SalesAmended = "0000899140-26-001169";
    private const string Exercise = "0001610717-26-000316";
    private const string ExerciseAmended = "0001610717-26-000402";

    // Seven trusts' 1,152,070, of which two equal lines "By Family Trust" read as one balance.
    private const long TrustShares = 1_152_070 - 265_769;

    private const string ZonedSale = "0001477932-26-005466";
    private const string ZonedAmendment = "0001477932-26-005514";
    private const string ZonedTradesAndHoldings = "0001477932-26-005516";

    // Original, amendment, and the positions each ends with.
    public static TheoryData<string, string, string, string> Pairs =>
        new()
        {
            { Sales, SalesAmended, "1 2 3 4 5 6 7 8 9 10 11 12 13 14", "0" },
            { "0001886518-26-000008", "0001886518-26-000009", "0 2 3 4 5 6 7", "0" },
            { Exercise, ExerciseAmended, "1 2 3 4 5 6 7 8 9 10 11 12 13 14", "0 1" },
            {
                "0000914190-26-000122",
                "0000914190-26-000169",
                "10 11 12 13 14 15 16 17 18 19",
                "0 1 2 3 4 5 6 7 8 9"
            },
            { "0001403412-26-000012", "0001403412-26-000019", "0 1 6 7", "0" },
            { "0000899751-26-000077", "0000899751-26-000098", "1", "0" },
            { "0001859690-26-000166", "0001859690-26-000198", "0 1 2 3 4 6 7 8 9 10", "0" },
            { "0001734563-26-000024", "0001734563-26-000026", "0 2 3 4 5 6 7", "0" },
            { ZonedSale, ZonedAmendment, "marker", "0 1 2" },
        };

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task Ingest_EndsTheSameInEitherArrivalOrder(
        string original,
        string amendment,
        string originalPositions,
        string amendmentPositions
    )
    {
        foreach (var order in new[] { new[] { original, amendment }, [amendment, original] })
        {
            await Fixture.ResetAsync();
            foreach (var accession in order)
                await Ingest(accession);

            (await Positions(original)).Should().Be(originalPositions, string.Join(", ", order));
            (await Positions(amendment)).Should().Be(amendmentPositions);
            (await Rows(amendment))
                .Should()
                .OnlyContain(row => row.SupersededAccessionNumber == original);
            (await AllRows())
                .Should()
                .OnlyContain(row => row.RepeatOfAccessionNumber == null, "no trade repeats");
        }
    }

    // The original of the date the amendment names, the one its trades restate, the amendment, and
    // the positions each ends with.
    public static TheoryData<string, string, string, string> Misnamed =>
        new()
        {
            {
                "0001214659-26-014038",
                "0001214659-26-014168",
                "0001214659-26-014514",
                "0|marker|0"
            },
            {
                "0002117905-26-000019",
                "0002117905-26-000020",
                "0002117905-26-000023",
                "0 1|marker|0 1 2 3 4"
            },
            {
                "0000939057-26-000260",
                "0000939057-26-000254",
                "0000939057-26-000261",
                "0 1|marker|0 1"
            },
        };

    [Theory]
    [MemberData(nameof(Misnamed))]
    public async Task Ingest_AmendmentNamingTheWrongOriginal_ReplacesTheOneItRestates(
        string named,
        string right,
        string amendment,
        string positions
    )
    {
        foreach (
            var order in new[]
            {
                new[] { named, right, amendment },
                [right, named, amendment],
                [named, amendment, right],
                [right, amendment, named],
                [amendment, named, right],
                [amendment, right, named],
            }
        )
        {
            await Fixture.ResetAsync();
            foreach (var accession in order)
                await Ingest(accession);

            string.Join(
                    '|',
                    await Positions(named),
                    await Positions(right),
                    await Positions(amendment)
                )
                .Should()
                .Be(positions, string.Join(", ", order));
            (await Rows(amendment))
                .Should()
                .OnlyContain(row =>
                    row.SupersededAccessionNumber == right && row.RepeatOfAccessionNumber == null
                );
        }
    }

    [Theory]
    [MemberData(nameof(Misnamed))]
    public async Task Reread_AmendmentNamingTheWrongOriginal_RestoresThatOne(
        string named,
        string right,
        string amendment,
        string positions
    )
    {
        foreach (var accession in new[] { named, right, amendment })
            await Ingest(accession);
        var expected = await Snapshot();
        // The section rule had emptied the original of the named date and left the other one whole.
        await Write(async context =>
        {
            context.RemoveRange(context.Set<InsiderTransaction>());
            await context.SaveChangesAsync();
            var (owner, issuer) = (
                await context.Set<InsiderOwner>().SingleAsync(),
                await context.Set<EquityIssuer>().SingleAsync()
            );
            foreach (var accession in new[] { named, right, amendment })
            {
                var rows = RecordedOwnershipFilings
                    .FamilyFiling(accession, owner, issuer.Id)
                    .Rows.ToList();
                foreach (var row in rows)
                {
                    row.ParserVersion = InsiderTransaction.CurrentParserVersion - 1;
                    if (accession == amendment)
                        row.SupersededAccessionNumber = named;
                }
                if (accession == named)
                {
                    rows.RemoveAll(IsHolding);
                    rows.RemoveRange(1, rows.Count - 1);
                    ToMarker(rows[0]);
                }
                context.AddRange(rows);
            }
        });

        var (report, plan) = await DryRun();
        report.Redirects.Should().Be(1);
        report.FamiliesChanged.Should().Be(1, "both originals change together");
        var result = await Run(plan);

        (result.Failed + result.FamiliesHeld).Should().Be(0);
        string.Join('|', await Positions(named), await Positions(right), await Positions(amendment))
            .Should()
            .Be(positions);
        (await Snapshot()).Select(WithoutDate).Should().Equal(expected.Select(WithoutDate));

        await SetVersion(InsiderTransaction.CurrentParserVersion - 1);
        var again = await Run(null);
        (again.RowsAdded + again.RowsRemoved + again.FamiliesHeld + again.Failed).Should().Be(0);

        // A marker made from another row of the filing may carry that row's day.
        static string WithoutDate(string row) =>
            row.Contains("|Marker|")
                ? row[..row.IndexOf("|Marker|", StringComparison.Ordinal)]
                : row;
    }

    [Fact]
    public async Task Ingest_MisnamedAmendmentWithATradeTheOtherOriginalLacks_KeepsTheNamedOne()
    {
        const string named = "0002117905-26-000019";
        const string right = "0002117905-26-000020";
        const string amendment = "0002117905-26-000023";
        await Ingest(named);
        await Ingest(right);
        await Ingest(
            amendment,
            // One of its five trades is of another day and amount than any the other original reports.
            xml =>
            {
                var root = XElement.Parse(xml);
                var trade = root.Descendants("nonDerivativeTransaction").First();
                trade.Element("transactionDate").Element("value").Value = "2026-08-21";
                trade.Descendants("transactionShares").Single().Element("value").Value = "125001";
                return root.ToString();
            }
        );

        (await Rows(amendment)).Should().OnlyContain(row => row.SupersededAccessionNumber == named);
        (await Positions(named)).Should().Be("0 1");
        (await Positions(right)).Should().Be("0 1 2 3 4");
    }

    [Theory]
    [InlineData(ZonedTradesAndHoldings, "0 1 2 3")]
    [InlineData("0001477932-26-007309", "0 1 2 3 4 5 6 7")]
    [InlineData("0001654954-26-010547", "0 1 2")]
    [InlineData(ZonedSale, "0")]
    public async Task Ingest_StoresEveryRowOfAFilingWithZonedDates(
        string accession,
        string positions
    )
    {
        await Ingest(accession);

        (await Positions(accession)).Should().Be(positions);
        var source = RecordedOwnershipFilings.FamilyFiling(accession).Rows;
        (await Rows(accession))
            .Select(row => row.TransactionDate)
            .Should()
            .Equal(source.Select(row => row.TransactionDate));
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task Reread_RestoresWhatTheOldRulesLeft(
        string original,
        string amendment,
        string originalPositions,
        string amendmentPositions
    )
    {
        await Ingest(original);
        await Ingest(amendment);
        var expected = await Snapshot();
        await ReturnToOldState(original, amendment);
        var old = await Snapshot();

        // The dry run shows the change and writes nothing.
        var (report, plan) = await DryRun();
        (await Snapshot()).Should().Equal(old);
        report.Failed.Should().Be(0);
        report.UnmatchedFilings.Should().Be(0);
        (report.RowsAdded - report.RowsRemoved)
            .Should()
            .Be(expected.Count(IsReported) - old.Count(IsReported));

        // Without its plan the writing pass holds the family.
        if (report.FamiliesChanged > 0)
        {
            var held = await Run(null);
            held.FamiliesHeld.Should().Be(1);
            (await Snapshot()).Should().Equal(old);
        }

        var result = await Run(plan);
        result.Failed.Should().Be(0);
        result.FamiliesHeld.Should().Be(0);
        result.RowsAdded.Should().Be(report.RowsAdded);
        result.RowsRemoved.Should().Be(report.RowsRemoved);
        (await Positions(original)).Should().Be(originalPositions);
        (await Positions(amendment)).Should().Be(amendmentPositions);
        (await Snapshot()).Should().Equal(expected);
        (await AllRows())
            .Should()
            .NotContain(row =>
                row.TransactionCode == TransactionCode.IngestMarker
                && (row.FiledShares != null || row.FiledSharesAfter != null)
            );

        // Nothing is due, and reading everything again changes nothing, with no plan to allow it.
        (await Run(null))
            .Total.Should()
            .Be(0);
        await SetVersion(InsiderTransaction.CurrentParserVersion - 1);
        var again = await Run(null);
        (again.RowsAdded + again.RowsRemoved + again.FamiliesHeld + again.Failed).Should().Be(0);
        (await Snapshot()).Should().Equal(expected);

        static bool IsReported(string row) => !row.Contains("|Marker|");
    }

    [Fact]
    public async Task Reread_FamilyWithoutAPlan_KeepsEveryStoredValue()
    {
        // Rows of an older version, a day read wrongly among them, beside a family that needs no plan.
        await Ingest(Sales);
        await Ingest(SalesAmended);
        await Ingest(ZonedTradesAndHoldings);
        await ReturnToOldState(Sales, SalesAmended);
        await Write(async context =>
        {
            foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
            {
                row.ParserVersion = 12;
                if (row.AccessionNumber == SalesAmended)
                    row.TransactionDate = row.TransactionDate.AddDays(-1);
            }
            foreach (var filing in await context.Set<InsiderFiling>().ToListAsync())
                filing.ReportingOwners = null;
        });
        var rows = (await AllRows()).Where(IsHeld).ToList();

        var result = await Run(null);

        result.FamiliesHeld.Should().Be(1);
        result.DatesCorrected.Should().Be(0);
        (await AllRows())
            .Where(IsHeld)
            .Should()
            .BeEquivalentTo(
                rows,
                options => options.Excluding(row => row.Issuer).Excluding(row => row.InsiderOwner)
            );
        await using var context = Fixture.CreateDbContext();
        (await context.Set<InsiderFiling>().AsNoTracking().ToListAsync())
            .Should()
            .OnlyContain(filing =>
                (filing.ReportingOwners == null)
                == (filing.AccessionNumber == Sales || filing.AccessionNumber == SalesAmended)
            );
        (await Rows(ZonedTradesAndHoldings))
            .Should()
            .OnlyContain(row => row.ParserVersion == InsiderTransaction.CurrentParserVersion);

        static bool IsHeld(InsiderTransaction row) =>
            row.AccessionNumber == Sales || row.AccessionNumber == SalesAmended;
    }

    private const string DirectTrades = "0001886518-26-000008";
    private const string DirectTradesAmended = "0001886518-26-000009";

    // The plan restores a sale of 1,000 shares. Another filing that reported it first makes the
    // restored row a repeat, which counts for nothing though the rows to add are the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reread_RepeatedReportComesOrGoesAfterThePlan_HoldsTheFamily(bool comes)
    {
        await Ingest(DirectTrades);
        await Ingest(DirectTradesAmended);
        await ReturnToOldState(DirectTrades, DirectTradesAmended);
        if (!comes)
            await Write(AddEarlierReport);
        var (_, plan) = await DryRun();
        await Write(context =>
        {
            if (comes)
                return AddEarlierReport(context);
            context.RemoveRange(
                context.Set<InsiderTransaction>().Where(row => row.AccessionNumber == EarlierReport)
            );
            return Task.CompletedTask;
        });
        var before = await Snapshot();

        (await Run(plan)).FamiliesHeld.Should().Be(1);

        (await Snapshot()).Should().Equal(before);
        // Shown again as it is now, it goes through, and a second run changes nothing.
        var (report, second) = await DryRun();
        report.RowsAdded.Should().Be(6);
        (await Run(second)).FamiliesHeld.Should().Be(0);
        (await Rows(DirectTrades))
            .Count(row => row.RepeatOfAccessionNumber == EarlierReport)
            .Should()
            .Be(comes ? 1 : 0);
        (await Run(null)).Total.Should().Be(0);
    }

    [Fact]
    public async Task Reread_RepeatedReportArrivesWhileTheFamilyIsSaved_RollsItBack()
    {
        await Ingest(DirectTrades);
        await Ingest(DirectTradesAmended);
        await ReturnToOldState(DirectTrades, DirectTradesAmended);
        var (_, plan) = await DryRun();
        var conflict = new ConflictOnce(() => Write(AddEarlierReport));

        var result = await Run(plan, conflict);

        conflict.Happened.Should().BeTrue();
        result.Failed.Should().Be(0);
        result.FamiliesHeld.Should().Be(1, "read again, the change is no longer the plan's");
        (await Rows(DirectTrades)).Should().ContainSingle();
    }

    private const string EarlierReport = "0001886518-26-000007";

    private static async Task AddEarlierReport(EquiblesFinancialDbContext context)
    {
        var stored = await context.Set<InsiderTransaction>().FirstAsync();
        var sale = RecordedOwnershipFilings
            .FamilyFiling(DirectTrades)
            .Rows.Single(row => row.TransactionCode == TransactionCode.Sale);
        sale.AccessionNumber = EarlierReport;
        sale.TransactionOrder = 0;
        sale.FilingDate = new DateOnly(2026, 12, 1);
        sale.InsiderOwnerId = stored.InsiderOwnerId;
        sale.EquityIssuerId = stored.EquityIssuerId;
        context.Add(sale);
    }

    public enum Changed
    {
        Class,
        Ownership,
        Holder,
        HolderNote,
        BalanceNote,
        NoteText,
        Signers,
        Owner,
    }

    // The plan restores a gift of 113 shares to one holder. Its filing then names another class, holder
    // or owner for it under the same accession, position, day and numbers.
    [Theory]
    [InlineData(Changed.Class)]
    [InlineData(Changed.Ownership)]
    [InlineData(Changed.Holder)]
    [InlineData(Changed.HolderNote)]
    [InlineData(Changed.BalanceNote)]
    [InlineData(Changed.NoteText)]
    [InlineData(Changed.Signers)]
    [InlineData(Changed.Owner)]
    public async Task Reread_RestoredTradeOfAnotherHoldingThanPlanned_HoldsTheFamily(
        Changed changed
    )
    {
        await Ingest(DirectTrades);
        await Ingest(DirectTradesAmended);
        await ReturnToOldState(DirectTrades, DirectTradesAmended);
        var (_, plan) = await DryRun();
        if (changed == Changed.Owner)
            await Write(async context =>
            {
                var other = new InsiderOwner { OwnerCik = "99", Name = "Another Owner" };
                context.Add(other);
                foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
                    row.InsiderOwnerId = other.Id;
            });
        else
            await EditDocument(DirectTrades, root => Change(root, changed));
        var before = await AllRows();

        (await Run(plan)).FamiliesHeld.Should().Be(1);

        Same(await AllRows(), before);
        // Shown again as it is now, it goes through.
        var (report, second) = await DryRun();
        report.RowsAdded.Should().Be(6);
        var result = await Run(second);
        (result.FamiliesHeld, result.Failed, result.RowsAdded).Should().Be((0, 0, 6));
        (await Run(null)).Total.Should().Be(0);

        static void Change(XElement root, Changed changed)
        {
            var gift = root.Element("nonDerivativeTable").Elements().ElementAt(4);
            var nature = gift.Element("ownershipNature");
            var note = new XElement("footnoteId", new XAttribute("id", "F2"));
            if (changed == Changed.Class)
                gift.Element("securityTitle").Element("value").Value = "Class B Common Stock";
            else if (changed == Changed.Ownership)
                nature.Element("directOrIndirectOwnership").Element("value").Value = "D";
            else if (changed == Changed.Holder)
                nature.Element("natureOfOwnership").Element("value").Value = "By Spouse";
            else if (changed == Changed.HolderNote)
                nature.Element("natureOfOwnership").Add(note);
            else if (changed == Changed.BalanceNote)
                gift.Element("postTransactionAmounts")
                    .Element("sharesOwnedFollowingTransaction")
                    .Add(note);
            else if (changed == Changed.NoteText)
                root.Element("footnotes").Elements().First().Value = "Held by another trust.";
            else
                root.Elements("reportingOwner")
                    .Last()
                    .AddAfterSelf(
                        new XElement(
                            "reportingOwner",
                            new XElement(
                                "reportingOwnerId",
                                new XElement("rptOwnerCik", "0000000099"),
                                new XElement("rptOwnerName", "Another Owner")
                            )
                        )
                    );
        }
    }

    private const string AspenDefinition = "Bought by Aspen Capital Fund, L.P. (\"AC\").";
    private const string AlpineDefinition = "Bought by Alpine Capital Fund, L.P. (\"AC\").";
    private const string PriceNote = "Sold at several prices.";

    // The restored gift's own note says "held by AC" and defines it. A note no row cites can give AC to
    // another fund, which leaves the holder unnamed though every row reads the same.
    [Theory]
    [InlineData(PriceNote, AspenDefinition, true)]
    [InlineData(AspenDefinition, AlpineDefinition, true)]
    [InlineData(AspenDefinition, PriceNote, true)]
    [InlineData(PriceNote, "Sold at one price.", false)]
    public async Task Reread_AnUncitedNoteChangesAfterThePlan_HoldsTheFamilyOnlyIfItDefinesAHolder(
        string planned,
        string found,
        bool isHeld
    )
    {
        await Ingest(DirectTrades);
        await Ingest(DirectTradesAmended);
        await ReturnToOldState(DirectTrades, DirectTradesAmended);
        await EditDocument(
            DirectTrades,
            root =>
            {
                root.Descendants("footnoteId").Remove();
                var nature = root.Element("nonDerivativeTable")
                    .Elements()
                    .ElementAt(4)
                    .Element("ownershipNature")
                    .Element("natureOfOwnership");
                nature.Element("value").Value = "See footnote";
                nature.Add(new XElement("footnoteId", new XAttribute("id", "F2")));
                Note(root, "F1").Value = planned;
                Note(root, "F2").Value =
                    "Bought by Alder Capital Fund, L.P. (\"AC\"). The shares are held by AC.";
            }
        );
        var (_, plan) = await DryRun();
        await EditDocument(DirectTrades, root => Note(root, "F1").Value = found);
        var rows = await AllRows();
        var notes = await HoldingNotes();

        var result = await Run(plan);

        (result.FamiliesHeld, result.Failed, result.RowsAdded)
            .Should()
            .Be(isHeld ? (1, 0, 0) : (0, 0, 6));
        if (!isHeld)
            return;
        Same(await AllRows(), rows);
        (await HoldingNotes()).Should().BeEquivalentTo(notes, "nothing of a held family is saved");
        // Shown again as it is now, it goes through.
        var (_, second) = await DryRun();
        result = await Run(second);
        (result.FamiliesHeld, result.Failed, result.RowsAdded).Should().Be((0, 0, 6));
        (await HoldingNotes()).ContainsKey("F1").Should().Be(found != PriceNote);

        static XElement Note(XElement root, string id) =>
            root.Element("footnotes").Elements().Single(note => note.Attribute("id").Value == id);

        async Task<Dictionary<string, string>> HoldingNotes()
        {
            await using var context = Fixture.CreateDbContext();
            return (
                    await context
                        .Set<InsiderFiling>()
                        .AsNoTracking()
                        .SingleAsync(filing => filing.AccessionNumber == DirectTrades)
                ).HoldingNotes
                ?? [];
        }
    }

    // Another writer changes whose shares a row counts between the reading and the commit.
    [Theory]
    [InlineData(DirectTrades, Changed.Class)]
    [InlineData(DirectTrades, Changed.Holder)]
    [InlineData(DirectTrades, Changed.HolderNote)]
    [InlineData(DirectTrades, Changed.BalanceNote)]
    [InlineData(EarlierReport, Changed.HolderNote)]
    [InlineData(EarlierReport, Changed.BalanceNote)]
    [InlineData(EarlierReport, Changed.NoteText)]
    public async Task Reread_HoldingChangedWhileTheFamilyIsSaved_RollsItBack(
        string accession,
        Changed changed
    )
    {
        await Ingest(DirectTrades);
        await Ingest(DirectTradesAmended);
        await ReturnToOldState(DirectTrades, DirectTradesAmended);
        await Write(AddEarlierReport);
        var (_, plan) = await DryRun();
        var conflict = new ConflictOnce(() =>
            Write(async context =>
            {
                var row = await context
                    .Set<InsiderTransaction>()
                    .SingleAsync(row => row.AccessionNumber == accession);
                if (changed == Changed.Class)
                    row.SecurityTitle = "Class B Common Stock";
                else if (changed == Changed.Holder)
                    row.NatureOfOwnership = "By Spouse";
                else if (changed == Changed.HolderNote)
                    row.OwnershipNatureFootnoteIds = ["F2"];
                else if (changed == Changed.BalanceNote)
                    row.BalanceFootnoteIds = ["F2"];
                else
                    row.Notes = ["Held by another trust."];
            })
        );

        var result = await Run(plan, conflict);

        conflict.Happened.Should().BeTrue();
        // Each of the two filings due can have its own turn at the family.
        (result.FamiliesHeld + result.Failed)
            .Should()
            .BePositive();
        result.RowsAdded.Should().Be(0);
        (await Rows(DirectTrades)).Should().ContainSingle("nothing of the plan was kept");
        (await Run(plan)).RowsAdded.Should().Be(0, "the plan was made for another holding");
    }

    [Fact]
    public async Task Reread_FillsAnUnreadHolderWithoutAPlanAndReplacesAKnownOneWithOne()
    {
        await Ingest(Sales);
        var filed = await AllRows();
        await ForgetFiledAmounts();
        await Write(async context =>
        {
            foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
            {
                row.NatureOfOwnership = null;
                row.OwnershipNatureFootnoteIds = [];
                row.BalanceFootnoteIds = [];
                row.Notes = [];
            }
        });

        var (report, plan) = await DryRun();
        (report.FamiliesChanged, plan.Count).Should().Be((0, 0));
        (await Run(null)).FamiliesHeld.Should().Be(0);
        Same(await AllRows(), filed);

        await SetVersion(InsiderTransaction.CurrentParserVersion - 1);
        await Write(async context =>
        {
            var row = await context
                .Set<InsiderTransaction>()
                .FirstAsync(row => row.NatureOfOwnership != null);
            row.NatureOfOwnership = "By Spouse";
        });
        (report, plan) = await DryRun();
        (report.RowsCorrected, plan.Count).Should().Be((1, 1));
        (await Run(null)).FamiliesHeld.Should().Be(1);
        (await Run(plan)).FamiliesHeld.Should().Be(0);
        Same(await AllRows(), filed);
    }

    private Task EditDocument(string accession, Action<XElement> edit) =>
        Write(async context =>
        {
            var filing = await context
                .Set<InsiderFiling>()
                .Include(filing => filing.Content)
                    .ThenInclude(content => content.FileContent)
                .SingleAsync(filing => filing.AccessionNumber == accession);
            var stored = filing.Content.FileContent;
            var root = XElement.Parse(
                System.Text.Encoding.UTF8.GetString(GzipCompressor.Decompress(stored.Bytes))
            );
            edit(root);
            stored.Bytes = GzipCompressor.Compress(
                System.Text.Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting))
            );
        });

    private static void Same(List<InsiderTransaction> rows, List<InsiderTransaction> expected) =>
        rows.Should()
            .BeEquivalentTo(
                expected,
                options => options.Excluding(row => row.Issuer).Excluding(row => row.InsiderOwner)
            );

    private const string Named = "0001214659-26-014038";
    private const string Right = "0001214659-26-014168";
    private const string Misnaming = "0001214659-26-014514";
    private const string EquallyRight = "0001214659-26-014169";

    // The amendment restates the one trade of a filing of another date. A second filing with that
    // trade leaves two to choose from, so the date the amendment names decides, whichever came first.
    [Theory]
    [InlineData(Named, Right, Misnaming, EquallyRight)]
    [InlineData(Misnaming, Right, Named, EquallyRight)]
    [InlineData(EquallyRight, Named, Right, Misnaming)]
    [InlineData(Right, Misnaming, EquallyRight, Named)]
    public async Task Ingest_SecondOriginalWithTheSameTrade_EndsTheRedirect(params string[] order)
    {
        foreach (var accession in order)
            await IngestWithCopy(accession);

        (await Positions(Misnaming)).Should().Be("0");
        (await Rows(Misnaming)).Single().SupersededAccessionNumber.Should().Be(Named);
        foreach (var original in new[] { Named, Right, EquallyRight })
            (await Positions(original)).Should().Be("0", original);
        (await AllRows()).Should().HaveCount(4);
    }

    [Fact]
    public async Task Reread_StaleRedirect_IsDroppedWithAPlan()
    {
        foreach (var accession in new[] { Named, Right, Misnaming })
            await Ingest(accession);
        (await Rows(Misnaming)).Single().SupersededAccessionNumber.Should().Be(Right);
        // The second original was stored by a version that did not look at the redirect.
        await Write(async context =>
        {
            var stored = await context.Set<InsiderTransaction>().FirstAsync();
            var copy = RecordedOwnershipFilings.FamilyFiling(Right).Rows.Single();
            copy.AccessionNumber = EquallyRight;
            copy.SharesOwnedAfter = 2_032_974;
            copy.InsiderOwnerId = stored.InsiderOwnerId;
            copy.EquityIssuerId = stored.EquityIssuerId;
            context.Add(copy);
        });
        await SetVersion(InsiderTransaction.CurrentParserVersion - 1);

        (await Run(null)).FamiliesHeld.Should().Be(1);
        var (report, plan) = await DryRun();
        report.RowsAdded.Should().Be(1);
        (await Run(plan)).FamiliesHeld.Should().Be(0);

        (await Rows(Misnaming)).Single().SupersededAccessionNumber.Should().Be(Named);
        (await Positions(Right)).Should().Be("0");
        (await Positions(Named)).Should().Be("0");
    }

    private Task IngestWithCopy(string accession)
    {
        if (accession != EquallyRight)
            return Ingest(accession);
        // The same trade, its balance stated right, in a filing of the next number.
        var filing = RecordedOwnershipFilings.Filing(Right);
        filing.AccessionNumber = EquallyRight;
        return Ingest(
            filing,
            RecordedOwnershipFilings
                .Xml(Right)
                .Replace("20322974", "2032974", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(SalesAmended)]
    [InlineData(Sales)]
    [InlineData(SalesAmended, Sales)]
    [InlineData(Sales, SalesAmended)]
    public async Task DryRun_OfChosenFilings_ShowsEachFamilyWholeAndOnce(params string[] chosen)
    {
        await Ingest(Sales);
        await Ingest(SalesAmended);
        await ReturnToOldState(Sales, SalesAmended);

        var (report, plan) = await DryRun(chosen);

        report.RowsAdded.Should().Be(11);
        report.FamiliesChanged.Should().Be(1);
        plan.Count.Should().Be(1);
        (await Run(plan)).FamiliesHeld.Should().Be(0);
        (await Positions(Sales)).Should().Be("1 2 3 4 5 6 7 8 9 10 11 12 13 14");
    }

    [Fact]
    public async Task Reread_RenumbersRowsStoredBeforeSourcePositions()
    {
        // Seven trades with zoned dates were dropped and the one holding stored first; then two
        // holdings of another filing moved up over its two dropped trades.
        foreach (var accession in new[] { "0001477932-26-007309", ZonedTradesAndHoldings })
        {
            await Ingest(accession);
            await Write(async context =>
            {
                var rows = await context
                    .Set<InsiderTransaction>()
                    .Where(row => row.AccessionNumber == accession)
                    .OrderBy(row => row.TransactionOrder)
                    .ToListAsync();
                context.RemoveRange(rows.Where(row => !IsHolding(row)));
                await context.SaveChangesAsync();
                var position = 0;
                foreach (var row in rows.Where(IsHolding))
                {
                    row.TransactionOrder = position++;
                    row.ParserVersion = InsiderFilingRowMatches.SourcePositionVersion - 1;
                }
            });
        }

        var (report, plan) = await DryRun();
        report.RowsAdded.Should().Be(9);
        var result = await Run(plan);

        result.Failed.Should().Be(0);
        (await Positions("0001477932-26-007309")).Should().Be("0 1 2 3 4 5 6 7");
        (await Positions(ZonedTradesAndHoldings)).Should().Be("0 1 2 3");
        (await Rows(ZonedTradesAndHoldings))
            .Select(row => IsHolding(row))
            .Should()
            .Equal(false, false, true, true);
    }

    [Fact]
    public async Task Reread_MarkerOfARefusedDate_IsReadFromItsStoredXml()
    {
        await Ingest("0001477932-26-005466");
        await Write(async context =>
        {
            var row = await context.Set<InsiderTransaction>().SingleAsync();
            ToMarker(row);
        });

        var (report, plan) = await DryRun();
        report.ToString().Should().Contain("2026 | ZonedDate | 1 | 0 | 0 | 0");
        await Run(plan);

        (await AllRows())
            .Should()
            .ContainSingle(row => row.TransactionCode == TransactionCode.Sale);
        // Ingest leaves a stale marker to the re-read instead of downloading the filing again.
        await SetVersion(0);
        (await Processor().FilterKnownAccessions([ZonedSale])).Should().Equal(ZonedSale);
    }

    [Fact]
    public async Task Reread_WriteConflict_ReadsTheFamilyAgainAndKeepsTheRestoredTrades()
    {
        await Ingest(Sales);
        await Ingest(SalesAmended);
        await ReturnToOldState(Sales, SalesAmended);
        var (_, plan) = await DryRun();

        // Another writer restores one of the rows between the read and the save. Dropping the refused
        // inserts, as the re-read once did, would have stamped the filing done without its trades.
        var conflict = new ConflictOnce(async () =>
        {
            await Write(context =>
            {
                var row = RecordedOwnershipFilings.FamilyFiling(Sales).Rows[3];
                var stored = context.Set<InsiderTransaction>().First();
                row.InsiderOwnerId = stored.InsiderOwnerId;
                row.EquityIssuerId = stored.EquityIssuerId;
                context.Add(row);
                return Task.CompletedTask;
            });
        });
        var result = await Run(plan, conflict);

        conflict.Happened.Should().BeTrue();
        result.Failed.Should().Be(0);
        // The other writer's row stands, so the change is one row smaller than the plan's.
        result.FamiliesHeld.Should().Be(1);
        (await Rows(Sales)).Count(row => !IsHolding(row)).Should().Be(1);

        var (report, second) = await DryRun();
        report.RowsAdded.Should().Be(10);
        (await Run(second)).FamiliesHeld.Should().Be(0);
        (await Positions(Sales)).Should().Be("1 2 3 4 5 6 7 8 9 10 11 12 13 14");
    }

    [Fact]
    public async Task DryRun_CountsAFilingWithXmlAndNoRow()
    {
        await Ingest(Sales);
        await Write(context =>
        {
            context.RemoveRange(context.Set<InsiderTransaction>());
            return Task.CompletedTask;
        });

        var (report, _) = await DryRun();

        report.RowlessFilings.Should().Be(1);
        report.RowlessSourceRows.Should().Be(15);
        (await Processor().FilterKnownAccessions([Sales])).Should().BeEmpty("ingest restores it");
    }

    [Fact]
    public async Task PositionReaders_ReadTheOriginalWithItsAmendment()
    {
        await Ingest(Exercise);
        await Ingest(ExerciseAmended);

        await using var context = Fixture.CreateDbContext();
        var issuer = await context.Set<EquityIssuer>().SingleAsync();
        var calculator = new InsiderOwnershipPositionCalculator(
            new InsiderTransactionRepository(context)
        );
        var position = (await calculator.GetCurrentPositions(issuer, [])).Should().ContainSingle();
        position.Which.DirectShares.Should().Be(110_496);
        position.Which.SharesInDoubt.Should().Be(20_836);
        position.Which.IndirectShares.Should().Be(TrustShares, "the amendment names no trust");
        (await calculator.GetPreviousPositions(issuer, [position.Which], []))
            .Should()
            .BeEmpty("the original is part of the current position, not the one before it");

        var shares = await InsiderSharesAsOfLoader.Load(
            context,
            new DateOnly(2026, 9, 30),
            [issuer.Id],
            new Dictionary<string, string>(),
            new Dictionary<Guid, List<Equibles.CorporateActions.Data.Models.StockSplit>>(),
            CancellationToken.None
        );
        shares[issuer.Id].Shares.Should().Be(110_496 + TrustShares);
    }

    [Fact]
    public async Task UnresolvedAmendedTrade_CountsInNoTradeListAndNoPosition()
    {
        // The amendment's exercise now equals none of two exercises the original would report.
        await Ingest(Exercise);
        await Write(async context =>
        {
            var exercise = await context
                .Set<InsiderTransaction>()
                .SingleAsync(row =>
                    row.TransactionCode == TransactionCode.Conversion
                    && row.SecurityKind == InsiderSecurityKind.NonDerivative
                );
            var second = RecordedOwnershipFilings.FamilyFiling(Exercise).Rows[0];
            second.InsiderOwnerId = exercise.InsiderOwnerId;
            second.EquityIssuerId = exercise.EquityIssuerId;
            second.TransactionOrder = 20;
            second.Shares = 1_000;
            context.Add(second);
            // Not every row matches the document, so the filing takes part as it is stored.
        });
        await Ingest(ExerciseAmended);

        var unresolved = (await Rows(ExerciseAmended)).Single(row =>
            row.SecurityKind == InsiderSecurityKind.NonDerivative
        );
        unresolved.RepeatOfAccessionNumber.Should().Be(Exercise);
        (await Rows(Exercise))
            .Count(row => row.SecurityKind == InsiderSecurityKind.NonDerivative)
            .Should()
            .Be(16, "both exercises stay as filed");

        await using var context = Fixture.CreateDbContext();
        var issuer = await context.Set<EquityIssuer>().SingleAsync();
        var rows = await new InsiderOwnershipPositionCalculator(
            new InsiderTransactionRepository(context)
        ).GetCurrentPositionRows(issuer);
        rows.Should().NotContain(row => row.Id == unresolved.Id).And.HaveCount(16);
    }

    // Indirect sales of 5, 8 and 5 December listed in that order, of 500,000, 29,999 and 75,000 shares;
    // the last moved into the direct balance, which closes at 364,355.
    private const string ListedOutOfDayOrder = "0001628280-25-055938";
    private const long DirectClosing = 364_355;

    // The recorded document, then the same one with its three indirect balances changed.
    [Theory]
    [InlineData("2153272", "2123273", "2048273", 2_048_273)]
    [InlineData("2153272", "2123273", "", 2_123_273)]
    [InlineData("2153272", "2123273.6", "2048273.1", 2_123_273)]
    [InlineData("104999", "75000", "0", 0)]
    public async Task FiledAmounts_AreStoredExactlyAndOrderBothPositionReads(
        string first,
        string second,
        string third,
        long closing
    )
    {
        await Ingest(
            ListedOutOfDayOrder,
            xml =>
                xml.Replace("<value>2153272</value>", $"<value>{first}</value>")
                    .Replace("<value>2123273</value>", $"<value>{second}</value>")
                    .Replace("<value>2048273</value>", $"<value>{third}</value>")
        );

        var rows = await AllRows();
        rows.Should().HaveCount(17).And.OnlyContain(row => row.FiledShares == row.Shares);
        rows.Take(3)
            .Select(row => row.FiledSharesAfter)
            .Should()
            .Equal(Amount(first), Amount(second), Amount(third));
        rows.Skip(3).Should().OnlyContain(row => row.FiledSharesAfter == row.SharesOwnedAfter);
        (await PositionsRead()).Should().Be((DirectClosing + closing, DirectClosing + closing));

        static decimal? Amount(string text) =>
            text.Length == 0
                ? null
                : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Reread_AmountsThatProveAnotherOrder_NeedThePlan()
    {
        await Ingest(ListedOutOfDayOrder);
        var filed = await AllRows();
        await ForgetFiledAmounts();
        var legacy = await AllRows();
        (await PositionsRead()).Should().Be((2_487_628, 2_487_628), "the days decide unproven");

        var (report, plan) = await DryRun();

        report.RowsGainingFiledAmounts.Should().Be(17);
        report.HoldingsReordered.Should().Be(1);
        (report.FamiliesChanged, report.FilingsChanged).Should().Be((1, 1));
        (report.RowsAdded + report.RowsRemoved + report.RowsCorrected).Should().Be(0);
        plan.Count.Should().Be(1);
        (await Run(null)).FamiliesHeld.Should().Be(1);
        Same(await AllRows(), legacy);

        var result = await Run(plan);

        (result.FamiliesHeld, result.Failed).Should().Be((0, 0));
        Same(await AllRows(), filed);
        (await PositionsRead()).Should().Be((2_412_628, 2_412_628));
        // Once it is done nothing is due, and reading it again needs no plan.
        (await Run(null))
            .Total.Should()
            .Be(0);
        await SetVersion(InsiderTransaction.CurrentParserVersion - 1);
        result = await Run(null);
        (result.Processed, result.FamiliesHeld, result.Failed).Should().Be((1, 0, 0));
        Same(await AllRows(), filed);
    }

    [Fact]
    public async Task Reread_FillsFiledAmountsWithoutAPlanAndReplacesKnownOnesWithOne()
    {
        await Ingest(DirectTrades);
        var filed = await Snapshot();
        await ForgetFiledAmounts();

        var (report, plan) = await DryRun();
        report.RowsGainingFiledAmounts.Should().BePositive();
        (report.FamiliesChanged, plan.Count).Should().Be((0, 0));
        (await Run(null)).FamiliesHeld.Should().Be(0);
        (await Snapshot()).Should().Equal(filed);

        // An amount that was known and is another one now is a correction like any other.
        await Write(async context =>
        {
            foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
                row.ParserVersion--;
            (
                await context.Set<InsiderTransaction>().FirstAsync(row => row.FiledShares != null)
            ).FiledShares += 0.4m;
        });
        (report, plan) = await DryRun();
        (report.RowsCorrected, plan.Count).Should().Be((1, 1));
        (await Run(null)).FamiliesHeld.Should().Be(1);
        (await Snapshot()).Should().NotEqual(filed);
        (await Run(plan)).FamiliesHeld.Should().Be(0);
        (await Snapshot()).Should().Equal(filed);
    }

    [Fact]
    public async Task Ingest_LeavesTheAmountsOfAStaleOriginalToItsOwnReread()
    {
        await Ingest(Sales);
        await ForgetFiledAmounts();

        await Ingest(SalesAmended);

        (await Rows(Sales))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row =>
                row.ParserVersion == InsiderTransaction.CurrentParserVersion - 1
                && row.FiledShares == null
                && row.FiledSharesAfter == null
            );
    }

    // As stored before the exact amounts were kept.
    private Task ForgetFiledAmounts() =>
        Write(async context =>
        {
            foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
            {
                row.FiledShares = row.FiledSharesAfter = null;
                row.ParserVersion = InsiderTransaction.CurrentParserVersion - 1;
            }
        });

    // The one insider's shares as the current position read and the quarter-end count have them.
    private async Task<(long Current, long QuarterEnd)> PositionsRead()
    {
        await using var context = Fixture.CreateDbContext();
        var issuer = await context.Set<EquityIssuer>().SingleAsync();
        var positions = await new InsiderOwnershipPositionCalculator(
            new InsiderTransactionRepository(context)
        ).GetCurrentPositions(issuer, []);
        var shares = await InsiderSharesAsOfLoader.Load(
            context,
            new DateOnly(2025, 12, 31),
            [issuer.Id],
            new Dictionary<string, string>(),
            new Dictionary<Guid, List<Equibles.CorporateActions.Data.Models.StockSplit>>(),
            CancellationToken.None
        );
        return (positions.Single().TotalShares, shares[issuer.Id].Shares);
    }

    private static bool IsHolding(InsiderTransaction row) =>
        row.TransactionCode == TransactionCode.Holding;

    private Task Ingest(string accession, Func<string, string> edit = null)
    {
        var xml = RecordedOwnershipFilings.Xml(accession);
        return Ingest(RecordedOwnershipFilings.Filing(accession), edit == null ? xml : edit(xml));
    }

    private async Task Ingest(FilingData filing, string xml)
    {
        await using var context = Fixture.CreateDbContext();
        var issuer = await context
            .Set<EquityIssuer>()
            .FirstOrDefaultAsync(issuer => issuer.Cik == filing.Cik);
        if (issuer == null)
        {
            issuer = EquityIssuerSeed.Create(
                Ticker: "T" + filing.Cik,
                Name: "Issuer " + filing.Cik,
                Cik: filing.Cik
            );
            context.Add(issuer);
            await context.SaveChangesAsync();
        }
        await Processor(context, xml).Process(filing, issuer);
    }

    // What the section rule and the refused zone stored: every trade gone once the amendment holds
    // one, every holding gone once it holds one, and no trade with a zoned date at all.
    private Task ReturnToOldState(string original, string amendment) =>
        Write(async context =>
        {
            var root = RecordedOwnershipFilings.Root(amendment);
            var zoned = root.Element("periodOfReport").Value.Length > 10;
            var rows = await context.Set<InsiderTransaction>().ToListAsync();
            var amended = rows.Where(row => row.AccessionNumber == amendment).ToList();
            bool Gone(InsiderTransaction row) =>
                zoned
                    ? !IsHolding(row)
                    : row.AccessionNumber == original
                        && amended.Any(other => IsHolding(other) == IsHolding(row));
            foreach (var filing in rows.GroupBy(row => row.AccessionNumber))
            {
                var gone = filing
                    .Where(row => row.TransactionCode != TransactionCode.IngestMarker && Gone(row))
                    .ToList();
                if (gone.Count == filing.Count())
                {
                    ToMarker(gone[0]);
                    gone.RemoveAt(0);
                }
                context.RemoveRange(gone);
            }
            foreach (var row in rows)
            {
                row.ParserVersion = InsiderTransaction.CurrentParserVersion - 1;
                row.FiledShares = row.FiledSharesAfter = null;
                if (!zoned)
                    continue;
                row.OriginalFilingDate = null;
                row.SupersededAccessionNumber = null;
            }
        });

    private static void ToMarker(InsiderTransaction row)
    {
        row.TransactionCode = TransactionCode.IngestMarker;
        row.TransactionOrder = 0;
        row.Shares = 0;
        row.PricePerShare = row.ReportedPricePerShare = 0;
        row.SharesOwnedAfter = 0;
        row.FiledShares = row.FiledSharesAfter = null;
        row.SecurityTitle = null;
        row.SecurityKind = InsiderSecurityKind.Unknown;
        row.ParserVersion = InsiderTransaction.CurrentParserVersion - 1;
    }

    private Task SetVersion(int version) =>
        Write(async context =>
        {
            foreach (var row in await context.Set<InsiderTransaction>().ToListAsync())
                row.ParserVersion = version;
        });

    private async Task Write(Func<EquiblesFinancialDbContext, Task> change)
    {
        await using var context = Fixture.CreateDbContext();
        await change(context);
        await context.SaveChangesAsync();
    }

    private async Task<List<InsiderTransaction>> AllRows()
    {
        await using var context = Fixture.CreateDbContext();
        return await context
            .Set<InsiderTransaction>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .OrderBy(row => row.AccessionNumber)
            .ThenBy(row => row.TransactionOrder)
            .ToListAsync();
    }

    private async Task<List<InsiderTransaction>> Rows(string accession) =>
        (await AllRows()).Where(row => row.AccessionNumber == accession).ToList();

    private async Task<string> Positions(string accession) =>
        string.Join(
            ' ',
            (await Rows(accession)).Select(row =>
                row.TransactionCode == TransactionCode.IngestMarker
                    ? "marker"
                    : row.TransactionOrder.ToString()
            )
        );

    private async Task<List<string>> Snapshot() =>
        (await AllRows())
            .Select(row =>
                string.Join(
                    '|',
                    row.AccessionNumber,
                    row.TransactionOrder,
                    row.TransactionCode == TransactionCode.IngestMarker
                        ? "Marker"
                        : row.TransactionCode,
                    row.TransactionDate,
                    row.SecurityKind,
                    row.SecurityTitle,
                    row.Shares,
                    row.ReportedPricePerShare,
                    row.SharesOwnedAfter,
                    Exact(row.FiledShares),
                    Exact(row.FiledSharesAfter),
                    row.NatureOfOwnership,
                    row.SupersededAccessionNumber,
                    row.RepeatOfAccessionNumber
                )
            )
            .ToList();

    private static string Exact(decimal? amount) =>
        amount?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? "none";

    private async Task<(InsiderRepairReport Report, InsiderRepairPlan Plan)> DryRun(
        params string[] chosen
    )
    {
        await using var context = Fixture.CreateDbContext();
        var path = Path.GetTempFileName();
        try
        {
            var report = await Manager(context)
                .DryRun(
                    repair =>
                        System.IO.File.AppendAllTextAsync(
                            path,
                            InsiderRepairPlan.ToLine(repair) + Environment.NewLine
                        ),
                    accessions: chosen.Length > 0 ? chosen : null
                );
            return (report, await InsiderRepairPlan.Load(path));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private async Task<InsiderFilingReprocessResult> Run(
        InsiderRepairPlan plan,
        IInterceptor interceptor = null
    )
    {
        await using var context = Fixture.CreateDbContext(options =>
        {
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        return await Manager(context).Run(plan: plan);
    }

    private static InsiderFilingReprocessManager Manager(EquiblesFinancialDbContext context) =>
        new(
            new InsiderTransactionRepository(context),
            new InsiderFilingRepository(context),
            new EquityDailyStockPriceRepository(context),
            new StockSplitRepository(context),
            new EquityIssuerRepository(context),
            new InsiderTransactionPriceValidator(),
            Substitute.For<ISecEdgarClient>(),
            InsiderReprocessTestSupport.NewFileManager(),
            context,
            NullLogger<InsiderFilingReprocessManager>()
        );

    private InsiderTradingFilingProcessor Processor() => Processor(DbContext);

    private static InsiderTradingFilingProcessor Processor(
        EquiblesFinancialDbContext context,
        string xml = null
    )
    {
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.GetDocumentContent(Arg.Any<FilingData>()).Returns(xml);
        var files = InsiderReprocessTestSupport.NewFileManager();
        files
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(call =>
            {
                var file = new File
                {
                    Name = call.ArgAt<string>(1),
                    Extension = "gz",
                    ContentType = "application/gzip",
                    FileContent = new FileContent { Bytes = call.ArgAt<byte[]>(0) },
                };
                context.Add(file);
                return file;
            });
        return new InsiderTradingFilingProcessor(
            ServiceScopeSubstitute.Create(
                (typeof(ISecEdgarClient), edgar),
                (typeof(InsiderTransactionRepository), new InsiderTransactionRepository(context)),
                (typeof(InsiderOwnerRepository), new InsiderOwnerRepository(context)),
                (typeof(InsiderFilingRepository), new InsiderFilingRepository(context)),
                (typeof(FailedFilingIngestRepository), new FailedFilingIngestRepository(context)),
                (typeof(IFileManager), files),
                (
                    typeof(EquityDailyStockPriceRepository),
                    new EquityDailyStockPriceRepository(context)
                ),
                (typeof(StockSplitRepository), new StockSplitRepository(context)),
                (typeof(InsiderTransactionPriceValidator), new InsiderTransactionPriceValidator())
            ),
            NullLogger<InsiderTradingFilingProcessor>(),
            null
        );
    }

    // Runs once, right before the first save that inserts a trade.
    private sealed class ConflictOnce(Func<Task> conflict) : SaveChangesInterceptor
    {
        public bool Happened { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                !Happened
                && eventData
                    .Context.ChangeTracker.Entries<InsiderTransaction>()
                    .Any(entry => entry.State == EntityState.Added)
            )
            {
                Happened = true;
                await conflict();
            }
            return result;
        }
    }
}
