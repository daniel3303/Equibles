using System.IO.Compression;
using System.Net;
using Equibles.Integrations.Lse;
using Equibles.Integrations.Lse.Xlsx;

namespace Equibles.UnitTests.EquityMarkets;

public class LseTests
{
    private const long MaxPartBytes = 64_000_000;

    private static Task<byte[]> Fixture(string name) =>
        File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Lse", name)
        );

    private static Task<byte[]> InstrumentList() => Fixture("instrument-list.trimmed.xlsx");

    [Fact]
    public async Task Directory_GivesSharesWhenTheReceiptSheetThrowsAnUnexpectedError()
    {
        var workbook = await Fixture("instrument-list.receipts.derived.xlsx");
        using var document = XlsxWorkbook.Open(workbook, MaxPartBytes);
        var list = LseInstrumentListParser.ReadDirectory(
            document,
            _ => throw new FormatException("Unexpected receipt cell format.")
        );

        var expected = LseInstrumentListParser.Read(workbook, MaxPartBytes);
        list.AsAt.Should().Be(expected.AsAt);
        list.StatedCount.Should().Be(expected.StatedCount);
        list.Instruments.Should().BeEquivalentTo(expected.Instruments, o => o.WithStrictOrdering());
        var observations = list.ReceiptObservations;
        observations.Sheet.Should().Be("1.2 DRs");
        observations.List.Should().BeNull();
        observations.ReadError.Should().Be("Unexpected receipt cell format.");
    }

    [Fact]
    public async Task Directory_PropagatesCancellationFromTheReceiptSheet()
    {
        var workbook = await Fixture("instrument-list.receipts.derived.xlsx");
        using var document = XlsxWorkbook.Open(workbook, MaxPartBytes);
        var cancelled = new OperationCanceledException();
        var read = () => LseInstrumentListParser.ReadDirectory(document, _ => throw cancelled);

        read.Should().Throw<OperationCanceledException>().Which.Should().BeSameAs(cancelled);
    }

    [Fact]
    public async Task InstrumentList_ReadsEveryShareLineUnderTheVenueItsMarketNames()
    {
        var list = LseInstrumentListParser.Read(await InstrumentList(), MaxPartBytes);

        list.AsAt.Should().Be(new DateOnly(2026, 7, 31));
        list.StatedCount.Should().Be(18);
        list.Instruments.Should().HaveCount(18);
        list.Instruments.Should().AllSatisfy(row => row.MifirIdentifier.Should().Be("SHRS"));
        var group = list.Instruments.Single(row => row.Tidm == "III");
        group.Isin.Should().Be("GB00B1YW4409");
        group.IssuerName.Should().Be("3I GROUP PLC");
        group.InstrumentName.Should().Be("ORD 73 19/22P");
        group.TradingCurrency.Should().Be("GBX");
        group.LseMarket.Should().Be("MAIN MARKET");
        group.MarketIdentifierCode.Should().Be("XLON");
        list.Instruments.Single(row => row.Tidm == "4BB").MarketIdentifierCode.Should().Be("AIMX");
        list.Instruments.Single(row => row.Tidm == "AOF")
            .MarketIdentifierCode.Should()
            .Be("XLON", "the specialist fund segment is part of the main market");
        list.Instruments.Single(row => row.Tidm == "GPM")
            .MarketIdentifierCode.Should()
            .Be("XLON", "a share admitted to trading only still trades on the same venue");
        list.Instruments.Select(row => row.TradingCurrency)
            .Distinct()
            .Should()
            .BeEquivalentTo(["GBX", "GBP", "USD", "EUR", "JPY"]);
        list.Instruments.Should().Contain(row => row.Tidm == "BT.A");
        list.Instruments.Should().Contain(row => row.Tidm == "RR.");
    }

    // The ETF sheet states its own as-at date and count, and one fund on several currency lines, each as the file states it.
    [Fact]
    public async Task EtfSheet_ReadsEveryCurrencyLineAsTheSheetStatesIt()
    {
        var list = LseInstrumentListParser.Read(
            await Fixture("instrument-list.etfs.trimmed.xlsx"),
            MaxPartBytes,
            LseInstrumentListParser.ExchangeTradedFundsSheet
        );

        (list.AsAt, list.StatedCount).Should().Be((new DateOnly(2026, 11, 30), 11));
        list.Instruments.Should().AllSatisfy(row => row.MifirIdentifier.Should().Be("ETFS"));
        list.Instruments.Where(row => row.Isin == "IE00B4L5Y983")
            .Select(row => (row.Tidm, row.TradingCurrency, row.MarketIdentifierCode))
            .Should()
            .BeEquivalentTo(new[] { ("IWDA", "USD", "XLON"), ("SWDA", "GBX", "XLON") });
        var swda = list.Instruments.Single(row => row.Tidm == "SWDA");
        (swda.IssuerName, swda.InstrumentName)
            .Should()
            .Be(("ISHARES III PLC", "ISHRS CORE MSCI WORLD ETF USD (ACC)"));
        var shares = async () =>
            LseInstrumentListParser.Read(
                await Fixture("instrument-list.etfs.trimmed.xlsx"),
                MaxPartBytes
            );
        await shares
            .Should()
            .ThrowAsync<InvalidDataException>(
                "a workbook without the shares sheet is not a share list"
            );
    }

    // The commodity and note sheets read as one list: each states its own count, one product may sit on both sheets (a
    // dollar line on one, a pence line on the other), and every line keeps the currency token its row states.
    [Fact]
    public async Task CommodityAndNoteSheets_ReadAsOneListWithEveryLineAsStated()
    {
        var workbook = await Fixture("instrument-list.etcs-etns.trimmed.xlsx");

        var list = LseInstrumentListParser.Read(
            workbook,
            MaxPartBytes,
            [
                LseInstrumentListParser.ExchangeTradedCommoditiesSheet,
                LseInstrumentListParser.ExchangeTradedNotesSheet,
            ]
        );

        (list.AsAt, list.StatedCount).Should().Be((new DateOnly(2026, 11, 30), 12));
        list.Instruments.Should().HaveCount(12);
        list.Instruments.Select(row => row.MifirIdentifier)
            .Should()
            .BeEquivalentTo(Enumerable.Repeat("ETCS", 8).Concat(Enumerable.Repeat("ETNS", 4)));
        list.Instruments.Should().AllSatisfy(row => row.MarketIdentifierCode.Should().Be("XLON"));
        list.Instruments.Where(row => row.Isin == "IE00B4ND3602")
            .Select(row => (row.Tidm, row.TradingCurrency))
            .Should()
            .BeEquivalentTo(new[] { ("SGLN", "GBX"), ("EGLN", "EUR") });
        list.Instruments.Where(row => row.Isin == "IE00B8HGT870")
            .Select(row => (row.Tidm, row.TradingCurrency, row.MifirIdentifier))
            .Should()
            .BeEquivalentTo(new[] { ("3GOL", "USD", "ETCS"), ("3LGO", "GBX", "ETNS") });
        list.Instruments.Single(row => row.Tidm == "XGDP").TradingCurrency.Should().Be("GBP");
        var withEtfs = () =>
            LseInstrumentListParser.Read(
                workbook,
                MaxPartBytes,
                [
                    LseInstrumentListParser.ExchangeTradedFundsSheet,
                    LseInstrumentListParser.ExchangeTradedCommoditiesSheet,
                ]
            );
        withEtfs.Should().Throw<InvalidDataException>("every sheet named must be in the workbook");
    }

    [Fact]
    public async Task UnknownMarket_LeavesTheLineWithoutAVenue()
    {
        LseMarketSegments.TryResolve("Main Market").Should().Be("XLON");
        LseMarketSegments.TryResolve("aim").Should().Be("AIMX");
        LseMarketSegments.TryResolve("INTERNATIONAL SECURITIES MARKET").Should().BeNull();
        LseMarketSegments.TryResolve(null).Should().BeNull();
        var list = LseInstrumentListParser.Read(await InstrumentList(), MaxPartBytes);
        list.Instruments.Should().AllSatisfy(row => row.MarketIdentifierCode.Should().NotBeNull());
    }

    [Theory]
    [InlineData("instrument-list.count-mismatch.derived.xlsx")]
    [InlineData("instrument-list.no-shares-sheet.derived.xlsx")]
    public async Task TruncatedOrReshapedWorkbook_IsRefused(string name)
    {
        var workbook = await Fixture(name);
        var read = () => LseInstrumentListParser.Read(workbook, MaxPartBytes);
        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task ABodyThatIsNotAWorkbook_IsRefused()
    {
        var open = () => XlsxWorkbook.Open("<html>Error 404</html>"u8.ToArray(), MaxPartBytes);
        open.Should().Throw<InvalidDataException>();
        var workbook = await InstrumentList();
        var small = () => LseInstrumentListParser.Read(workbook, 64);
        small
            .Should()
            .Throw<InvalidDataException>("a part past the read limit is never decompressed");
    }

    [Fact]
    public void ACellOutsideTheSheet_IsRefusedRatherThanSizedInto()
    {
        var far = Workbook("<c r=\"AAAAAAA1\" t=\"inlineStr\"><is><t>far</t></is></c>");
        var read = () => XlsxWorkbook.Open(far, MaxPartBytes).ReadSheet("Sheet1");
        read.Should()
            .Throw<InvalidDataException>(
                "a reference past column XFD would size a row of that width"
            );

        var wide = Workbook("<c r=\"XFD1\" t=\"inlineStr\"><is><t>wide</t></is></c>", 300);
        var many = () => XlsxWorkbook.Open(wide, MaxPartBytes).ReadSheet("Sheet1");
        many.Should()
            .Throw<InvalidDataException>(
                "a few kilobytes of references may not ask the reader for millions of cells"
            );

        var last = Workbook("<c r=\"XFD1\" t=\"inlineStr\"><is><t>last</t></is></c>");
        using var document = XlsxWorkbook.Open(last, MaxPartBytes);
        var rows = document.ReadSheet("Sheet1");
        rows.Should().ContainSingle();
        rows[0].Cell(16_383).Should().Be("last", "the format's own last column is still readable");
    }

    // A one-sheet workbook holding the given cells, written so a reference this narrow file could not
    // otherwise carry can be read back through the same reader.
    private static byte[] Workbook(string cells, int rows = 1)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            Write(
                archive,
                "xl/workbook.xml",
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" "
                    + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">"
                    + "<sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"
            );
            Write(
                archive,
                "xl/_rels/workbook.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                    + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" "
                    + "Target=\"worksheets/sheet1.xml\"/></Relationships>"
            );
            Write(
                archive,
                "xl/worksheets/sheet1.xml",
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
                    + "<sheetData>"
                    + string.Concat(
                        Enumerable.Range(1, rows).Select(row => $"<row r=\"{row}\">{cells}</row>")
                    )
                    + "</sheetData></worksheet>"
            );
        }
        return buffer.ToArray();
    }

    private static void Write(ZipArchive archive, string path, string content)
    {
        using var entry = new StreamWriter(archive.CreateEntry(path).Open());
        entry.Write(content);
    }

    private const string WorkbookUrl =
        "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx";

    // The report index the exchange's reports page reads, captured as served (see TestAssets README).
    private static Task<byte[]> ReportIndex() => Fixture("latest.json");

    [Fact]
    public async Task GetInstruments_ReadsTheListTheReportIndexNamesAndKeepsWhereItCameFrom()
    {
        var handler = Handler(await ReportIndex(), await InstrumentList());
        using var http = new HttpClient(handler);

        var list = await new LseInstrumentListClient(http).GetInstruments(CancellationToken.None);

        list.PublishedOn.Should().Be(new DateOnly(2026, 10, 1));
        list.SourceUrl.Should().Be(new Uri(WorkbookUrl));
        list.PageUrl.Should().Be(LseInstrumentListClient.PublisherPage);
        list.CapturedAt.Kind.Should().Be(DateTimeKind.Utc);
        list.Instruments.Should().HaveCount(18);
        handler
            .Requests.Select(request => request.Url)
            .Should()
            .Equal(LseInstrumentListClient.ReportIndex, new Uri(WorkbookUrl));
        handler.Requests.Should().AllSatisfy(request => request.Method.Should().Be(HttpMethod.Get));
    }

    [Theory]
    [InlineData("{\"Data\":[],\"rowCount\":0}", "*0 instrument lists*")]
    [InlineData(
        "{\"Data\":[{\"reportType\":\"latest-instrument-list\",\"publishedDate\":\"01-10-2026\",\"downloadLink\":\"https://docs.londonstockexchange.com/a.xlsx\"},{\"reportType\":\"latest-instrument-list\",\"publishedDate\":\"01-09-2026\",\"downloadLink\":\"https://docs.londonstockexchange.com/b.xlsx\"}]}",
        "*2 instrument lists*"
    )]
    [InlineData(
        "{\"Data\":[{\"reportType\":\"latest-instrument-list\",\"publishedDate\":\"01-10-2026\",\"downloadLink\":\"https://example.com/Instrument%20list.xlsx\"}]}",
        "*not on docs.londonstockexchange.com*"
    )]
    [InlineData(
        "{\"Data\":[{\"reportType\":\"latest-instrument-list\",\"downloadLink\":\"https://docs.londonstockexchange.com/a.xlsx\"}]}",
        "*no publication date*"
    )]
    [InlineData("<html>maintenance</html>", "*not JSON*")]
    public async Task AReportIndexThatNamesNoSingleOfficialList_IsRefused(
        string index,
        string message
    )
    {
        var handler = Handler(System.Text.Encoding.UTF8.GetBytes(index), await InstrumentList());
        using var http = new HttpClient(handler);

        var capture = () =>
            new LseInstrumentListClient(http).GetInstruments(CancellationToken.None);

        await capture.Should().ThrowAsync<InvalidDataException>().WithMessage(message);
        handler.Requests.Should().ContainSingle("no workbook is read without one official list");
    }

    private static LseInstrumentListTestHandler Handler(byte[] index, byte[] workbook) =>
        new(
            new Dictionary<string, (HttpStatusCode, string, byte[])>
            {
                [LseInstrumentListClient.ReportIndex.AbsoluteUri] = (
                    HttpStatusCode.OK,
                    "application/json",
                    index
                ),
                [WorkbookUrl] = (HttpStatusCode.OK, "binary/octet-stream", workbook),
            }
        );
}
