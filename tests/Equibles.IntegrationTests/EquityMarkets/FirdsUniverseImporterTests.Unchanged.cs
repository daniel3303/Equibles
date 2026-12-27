using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Esma;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.EquityMarkets;

// A register states nearly the same lines every time it is read. An import writes only the lines whose statement
// changed, and retires a line because the whole set leaves its key out, never because its row was left untouched.
public partial class FirdsUniverseImporterTests
{
    private static readonly string Kept = Isin("PT", 1);
    private static readonly string Other = Isin("PT", 2);
    private static readonly string Dropped = Isin("PT", 3);
    private static readonly string OtherFund = Record(Isin("PT", 4), cfi: "CEOGES", mic: "XETA");

    [Fact]
    public async Task AnIdenticalFullSet_RewritesNoRowAndKeepsEveryObservation()
    {
        const int records = 2_500;
        var full = Synthetic(Fixture("FULINS_E_sample.xml"), records);
        var index = new FakeIndex();
        index.AddFull(FirstFull, full);
        await Importer(index).Import(CancellationToken.None);
        var versions = await Versions();
        var observed = await Observations();
        index.AddFull(SecondFull, full);

        await Importer(index).Import(CancellationToken.None);

        (await IsFullSetRecorded(SecondFull)).Should().BeTrue();
        versions.Should().HaveCount(records);
        Rewritten(versions, await Versions())
            .Should()
            .Be(0, "no line changed between the two sets");
        (await Observations()).Should().BeEquivalentTo(observed);
    }

    [Fact]
    public async Task AChangedPayload_UpdatesThatLineAloneAndMovesItsObservation()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept), Record(Other)));
        await Importer(index).Import(CancellationToken.None);
        var before = await Versions();
        var observed = await Observations();
        index.AddFull(SecondFull, Full(Record(Kept), Record(Other, name: "Renamed SAD")));

        await Importer(index).Import(CancellationToken.None);

        var after = await Versions();
        after[(Kept, "XLIS")].Should().Be(before[(Kept, "XLIS")]);
        after[(Other, "XLIS")].Should().NotBe(before[(Other, "XLIS")]);
        var rows = await Rows();
        rows.Single(row => row.Isin == Kept).ObservedAt.Should().Be(observed[(Kept, "XLIS")]);
        var renamed = rows.Single(row => row.Isin == Other);
        renamed.FullName.Should().Be("Renamed SAD");
        renamed.ObservedAt.Should().BeAfter(observed[(Other, "XLIS")]);
    }

    [Fact]
    public async Task AMultiPartFullSet_RetiresOnlyLinesAbsentFromEveryPartOfItsAuthorityAndCategory()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept), Record(Dropped)), Full(Record(Other)));
        index.AddFundFull(FirstFull, Fund(Fixture("FULINS_E_sample.xml")));
        await Importer(index).Import(CancellationToken.None);
        // The British register holds the same line, and this set is not its own.
        DbContext
            .Set<FirdsInstrumentRecord>()
            .Add(
                new FirdsInstrumentRecord
                {
                    Authority = FcaFirdsClient.AuthorityCode,
                    Isin = Dropped,
                    Mic = "XLIS",
                    Cfi = "ESRTFR",
                    ObservedAt = DateTime.UtcNow.AddDays(-30),
                }
            );
        await DbContext.SaveChangesAsync();
        index.AddFull(SecondFull, Full(Record(Other)), Full(Record(Kept)));

        await Importer(index).Import(CancellationToken.None);

        (await Rows())
            .Where(row => row.RemovedAt != null)
            .Select(row => (row.Authority, row.Isin))
            .Should()
            .Equal((EsmaFirdsClient.AuthorityCode, Dropped));
    }

    [Theory]
    [InlineData("ESRTFR", "CEOGES")]
    [InlineData("CEOGES", "ESRTFR")]
    public async Task ALineThatMovesCategory_StaysLiveUnderItsNewOne(string from, string to)
    {
        static (string Equities, string Funds) Sets(string cfi)
        {
            var moving = Record(Kept, cfi: cfi, mic: "XETA");
            return cfi.StartsWith('E')
                ? (Full(Record(Other), moving), FundSet(OtherFund))
                : (Full(Record(Other)), FundSet(OtherFund, moving));
        }
        var index = new FakeIndex();
        var (equities, funds) = Sets(from);
        index.AddFull(FirstFull, equities);
        index.AddFundFull(FirstFull, funds);
        await Importer(index).Import(CancellationToken.None);
        (equities, funds) = Sets(to);
        index.AddFull(SecondFull, equities);
        index.AddFundFull(SecondFull, funds);

        await Importer(index).Import(CancellationToken.None);

        var moved = (await Rows()).Single(row => row.Isin == Kept);
        moved.Cfi.Should().Be(to);
        moved.RemovedAt.Should().BeNull();
    }

    [Fact]
    public async Task ALineThatReturnsAfterItsRemoval_IsLiveAgain()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept), Record(Dropped)));
        await Importer(index).Import(CancellationToken.None);
        index.AddFull(FirstFull.AddDays(1), Full(Record(Kept)));
        await Importer(index).Import(CancellationToken.None);
        var removed = (await Rows()).Single(row => row.Isin == Dropped);
        removed.RemovedAt.Should().NotBeNull();
        index.AddFull(SecondFull, Full(Record(Kept), Record(Dropped)));

        await Importer(index).Import(CancellationToken.None);

        var returned = (await Rows()).Single(row => row.Isin == Dropped);
        returned.RemovedAt.Should().BeNull();
        returned.ObservedAt.Should().BeAfter(removed.ObservedAt);
    }

    // The line opens the part and closes it, one batch later, under another name.
    [Fact]
    public async Task AKeyRepeatedAcrossBatches_KeepsItsLastStatement()
    {
        var between = Enumerable.Range(10, 1_200).Select(number => Record(Isin("PT", number)));
        var index = new FakeIndex();
        index.AddFull(
            FirstFull,
            Full([Record(Kept, name: "First SAD"), .. between, Record(Kept, name: "Last SAD")])
        );

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Should().HaveCount(1_201);
        rows.Single(row => row.Isin == Kept).FullName.Should().Be("Last SAD");
    }

    [Fact]
    public async Task AKeyRepeatedAcrossParts_DoesNotStopTheRetirement()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept), Record(Dropped)));
        await Importer(index).Import(CancellationToken.None);
        index.AddFull(
            SecondFull,
            Full(Record(Kept), Record(Other)),
            Full(Record(Kept, name: "Last SAD"))
        );

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Where(row => row.RemovedAt != null).Select(row => row.Isin).Should().Equal(Dropped);
        rows.Single(row => row.Isin == Kept).FullName.Should().Be("Last SAD");
        (await FileRuns().SumAsync(run => run.RowsStored)).Should().Be(5);
    }

    [Fact]
    public async Task AFailureOnTheLastPart_RetiresNothingUntilTheWholeSetIsRead()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept), Record(Other), Record(Dropped)));
        await Importer(index).Import(CancellationToken.None);
        index.AddFull(SecondFull, Full(Record(Kept)), Full(Record(Other)));
        index.Broken.Add($"FULINS_E_{SecondFull:yyyyMMdd}_02of02");

        await Importer(index).Import(CancellationToken.None);

        (await Rows()).Should().HaveCount(3).And.OnlyContain(row => row.RemovedAt == null);
        (await IsFullSetRecorded(SecondFull)).Should().BeFalse();

        index.Broken.Clear();
        await Importer(index).Import(CancellationToken.None);

        (await Rows())
            .Where(row => row.RemovedAt != null)
            .Select(row => row.Isin)
            .Should()
            .Equal(Dropped);
    }

    [Fact]
    public async Task AnUndatedTerminationReplayed_RewritesNothing()
    {
        var undated = Fixture("DLTINS_sample.xml")
            .Replace("<TermntnDt>2020-12-31T22:59:59Z</TermntnDt>", "");
        var index = new FakeIndex();
        index.AddFull(FirstFull, Fixture("FULINS_E_sample.xml"));
        index.AddDelta(DeltaDate, 1, 1, undated);
        await Importer(index).Import(CancellationToken.None);
        (await Rows()).Single(row => row.Isin == "DE0005558696").RemovedAt.Should().NotBeNull();
        var versions = await Versions();
        index.AddDelta(DeltaDate.AddDays(1), 1, 1, undated);

        await Importer(index).Import(CancellationToken.None);

        (await FileRuns().CountAsync(run => run.Kind == FirdsFileKind.Delta)).Should().Be(2);
        Rewritten(versions, await Versions()).Should().Be(0);
    }

    // The delta states three lines and none of the full set's.
    [Fact]
    public async Task ADelta_NeverRetiresTheLinesItLeavesOut()
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Fixture("FULINS_E_sample.xml"));
        await Importer(index).Import(CancellationToken.None);
        var versions = await Versions();
        index.AddDelta(DeltaDate, 1, 1, Fixture("DLTINS_sample.xml"));

        await Importer(index).Import(CancellationToken.None);

        var rows = await Rows();
        rows.Should().HaveCount(10).And.OnlyContain(row => row.RemovedAt == null);
        Rewritten(versions, await Versions()).Should().Be(0);
    }

    [Fact]
    public async Task NamedDebt_RetiresOnlyTheLinesItNoLongerHoldsAndLeavesTheRestUntouched()
    {
        var (index, notes) = LondonDebt();
        notes.Isins = [Gold, LeveragedIndex, EndedNote];
        await Importer(index, notes).Import(CancellationToken.None);
        (await Debt()).Should().HaveCount(3).And.OnlyContain(row => row.RemovedAt == null);
        var versions = await Versions();
        index.AddDebtFull(SecondFull, Without(Fixture("FULINS_D_sample.xml"), EndedNote));

        await Importer(index, notes).Import(CancellationToken.None);

        (await RetiredDebt()).Should().Equal(EndedNote);
        Rewritten(versions, await Versions()).Should().Be(1);

        // The exchange stops naming the leveraged note, so its row is no longer one this reads.
        notes.Isins = [Gold, EndedNote];
        await Importer(index, notes).Import(CancellationToken.None);

        (await RetiredDebt()).Should().BeEquivalentTo([LeveragedIndex, EndedNote]);
        Rewritten(versions, await Versions()).Should().Be(2);
    }

    // Every part downloads and parses, and none states a line this stores.
    [Theory]
    [InlineData('E')]
    [InlineData('C')]
    public async Task AFullSetThatAdmitsNoLine_RetiresNothingAndRecordsNoRun(char category)
    {
        var index = new FakeIndex();
        index.AddFull(FirstFull, Full(Record(Kept)));
        index.AddFundFull(FirstFull, FundSet(OtherFund));
        await Importer(index).Import(CancellationToken.None);
        var versions = await Versions();
        versions.Should().HaveCount(2);
        var structured = Record(Other, cfi: "EYADFM", mic: "WBDM");
        if (category == 'E')
            index.AddFull(SecondFull, Full(structured), Full());
        else
            index.AddFundFull(SecondFull, FundSet());

        await Importer(index).Import(CancellationToken.None);

        index
            .Downloads.Should()
            .Contain(name => name.Contains($"{category}_{SecondFull:yyyyMMdd}"));
        Rewritten(versions, await Versions()).Should().Be(0);
        (await Rows()).Should().HaveCount(2).And.OnlyContain(row => row.RemovedAt == null);
        (await IsFullSetRecorded(SecondFull)).Should().BeFalse();
    }

    [Fact]
    public async Task NamedDebt_ASetThatStatesNoneOfTheNamedLinesRetiresThemAll()
    {
        var (index, notes) = LondonDebt();
        await Importer(index, notes).Import(CancellationToken.None);
        (await Debt()).Should().HaveCount(2).And.OnlyContain(row => row.RemovedAt == null);
        var set = Fixture("FULINS_D_sample.xml");
        // Gold is stated on two venues.
        index.AddDebtFull(SecondFull, Without(Without(Without(set, Gold), Gold), EndedNote));

        await Importer(index, notes).Import(CancellationToken.None);

        (await RetiredDebt()).Should().BeEquivalentTo([Gold, EndedNote]);
        (await IsFullSetRecorded(SecondFull)).Should().BeTrue();
    }

    [Fact]
    public async Task NamedDebt_ASetThatStatesNoRecordAtAllRetiresNothing()
    {
        var (index, notes) = LondonDebt();
        await Importer(index, notes).Import(CancellationToken.None);
        index.AddDebtFull(SecondFull, EmptyFull(Fixture("FULINS_D_sample.xml")));

        await Importer(index, notes).Import(CancellationToken.None);

        index.Downloads.Should().Contain($"FULINS_D_{SecondFull:yyyyMMdd}_01of01.zip");
        (await Debt()).Should().HaveCount(2).And.OnlyContain(row => row.RemovedAt == null);
        (await IsFullSetRecorded(SecondFull)).Should().BeFalse();
    }

    // The first importer is still reading the newer set when a second one starts, whose index already lists the delta that
    // adds a line since. Were they to overlap, the first one's sweep would retire that line: its set never stated it.
    [Fact]
    public async Task TwoImportsOfOneAuthority_RunOneAfterTheOtherAndRetireNoLineEitherStated()
    {
        const string added = "US30609A1097";
        var earlier = new FakeIndex();
        earlier.AddFull(FirstFull, Full(Record(Kept), Record(Dropped)));
        await Importer(earlier).Import(CancellationToken.None);
        var reading = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var first = new FakeIndex
        {
            BeforeDownload = file =>
            {
                if (!file.FileName.EndsWith("_02of02.zip"))
                    return Task.CompletedTask;
                reading.TrySetResult();
                return release.Task;
            },
        };
        var second = new FakeIndex();
        foreach (var index in new[] { first, second })
            index.AddFull(SecondFull, Full(Record(Kept)), Full(Record(Other)));
        second.AddDelta(SecondFull.AddDays(1), 1, 1, Fixture("DLTINS_sample.xml"));
        await using var firstContext = base.Fixture.CreateDbContext();
        await using var secondContext = base.Fixture.CreateDbContext();

        var firstImport = Importer(first, context: firstContext).Import(CancellationToken.None);
        await reading.Task.WaitAsync(TimeSpan.FromMinutes(1));
        var secondImport = Importer(second, context: secondContext).Import(CancellationToken.None);
        // Time enough for a second importer that does not wait to finish.
        await Task.WhenAny(secondImport, Task.Delay(TimeSpan.FromSeconds(3)));
        var readMeanwhile = second.Downloads.ToList();
        release.SetResult();
        await Task.WhenAll(firstImport, secondImport).WaitAsync(TimeSpan.FromMinutes(1));

        var rows = await Rows();
        rows.Where(row => row.RemovedAt != null).Select(row => row.Isin).Should().Equal(Dropped);
        rows.Select(row => row.Isin).Should().Contain([Kept, Other, added]);
        readMeanwhile.Should().BeEmpty("the register was held");
        second
            .Downloads.Should()
            .Equal([$"DLTINS_{SecondFull.AddDays(1):yyyyMMdd}_01of01.zip"], "the set was recorded");
    }

    private async Task<List<string>> RetiredDebt() =>
        (await Debt()).Where(row => row.RemovedAt != null).Select(row => row.Isin).ToList();

    private Task<bool> IsFullSetRecorded(DateOnly publishedOn) =>
        FileRuns()
            .AnyAsync(run => run.Kind == FirdsFileKind.Full && run.PublishedOn == publishedOn);

    private async Task<Dictionary<(string Isin, string Mic), DateTime>> Observations() =>
        (await Rows()).ToDictionary(row => (row.Isin, row.Mic), row => row.ObservedAt);

    // Where each row version sits and which transactions wrote and locked it: any write of the row, even one that
    // stores the same values, and any lock taken on it changes this.
    private async Task<Dictionary<(string Isin, string Mic), string>> Versions() => (
            await DbContext
                .Database.SqlQueryRaw<string>(
                    """
                    SELECT "Isin" || '|' || "Mic" || '|' || ctid::text || ' ' || xmin::text || ' ' || xmax::text AS "Value"
                    FROM "FirdsInstrumentRecord"
                    """
                )
                .ToListAsync()
        ).Select(version => version.Split('|')).ToDictionary(version => (version[0], version[1]), version => version[2]);

    private static int Rewritten(
        Dictionary<(string Isin, string Mic), string> before,
        Dictionary<(string Isin, string Mic), string> after
    ) => before.Count(row => after[row.Key] != row.Value);

    // The sample's first record under another identity.
    private static string Record(
        string isin,
        string name = "Benfica SAD",
        string cfi = "ESRTFR",
        string mic = "XLIS"
    )
    {
        var full = Fixture("FULINS_E_sample.xml");
        var start = full.IndexOf("<RefData", StringComparison.Ordinal);
        var end = full.IndexOf("</RefData>", start, StringComparison.Ordinal) + "</RefData>".Length;
        return full[start..end]
            .Replace("PTSLB0AM0010", isin)
            .Replace("<FullNm>Benfica SAD", "<FullNm>" + name)
            .Replace("ESRTFR", cfi)
            .Replace("<TradgVnRltdAttrbts><Id>XLIS</Id>", $"<TradgVnRltdAttrbts><Id>{mic}</Id>");
    }

    private static string Full(params string[] records)
    {
        var full = Fixture("FULINS_E_sample.xml");
        var start = full.IndexOf("<RefData", StringComparison.Ordinal);
        var end = full.LastIndexOf("</RefData>", StringComparison.Ordinal) + "</RefData>".Length;
        return full[..start] + string.Concat(records) + full[end..];
    }

    private static string FundSet(params string[] records) =>
        Full(records).Replace("FULINS_E_", "FULINS_C_");

    private static string Without(string full, string isin)
    {
        var at = full.IndexOf($"<Id>{isin}</Id>", StringComparison.Ordinal);
        var start = full.LastIndexOf("<RefData", at, StringComparison.Ordinal);
        var end = full.IndexOf("</RefData>", at, StringComparison.Ordinal) + "</RefData>".Length;
        return full[..start] + full[end..];
    }
}
