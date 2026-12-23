using System.Reflection;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.HostedService.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// Filings that leave the share column at zero and state each count in voting authority stored
/// positions with no shares: the filer's book read $1,955 for a $457M table, and a single
/// position weighed 1,967,855% of it.
/// </summary>
public class Zeroed13FShareCountRepairerTests
{
    [Fact]
    public void RecordedFilingWithZeroedShareCounts_RecoversEachCountFromItsVotingTotal()
    {
        var replay = Replay("0001214659-26-013378.json");
        replay.Row("67066G104").Holding.Shares.Should().Be(0);

        HoldingsImportService.RepairFiling(
            replay.Accession,
            replay.Rows,
            replay.Context,
            NullLogger.Instance
        );

        // 168,309 NVIDIA shares filed at $38,471,568, valued at the $228.38 close.
        var nvidia = replay.Row("67066G104");
        nvidia.Holding.Shares.Should().Be(168_309);
        nvidia.ManagerEntry.Shares.Should().Be(168_309);
        nvidia.Holding.Value.Should().Be(38_438_409);
        nvidia.ManagerEntry.Value.Should().Be(38_438_409);
        nvidia.Holding.ValueSource.Should().Be(ValueSource.Derived);
        nvidia.Holding.ValuePending.Should().BeFalse();
        replay
            .Rows.Where(row => row.Holding.OptionType == null && row.Holding.Shares > 0)
            .Should()
            .HaveCount(8, "seven priced common lines recovered, beside one filed with a count");

        // No close to vouch for the voting total: the ETF line keeps its filed figures.
        replay.Row("46434G103").Holding.Shares.Should().Be(0);
        // Option lines and the VeriSign option filed without its flag already carry a count.
        replay
            .Rows.Where(row => row.Holding.OptionType != null)
            .Select(row => row.Holding.Shares)
            .Should()
            .BeEquivalentTo([1_300L, 2_300L, 1_800L]);
        replay
            .Rows.Where(row => row.Holding.Cusip == "92343E102" && row.Holding.OptionType == null)
            .Select(row => row.Holding.Shares)
            .Should()
            .BeEquivalentTo([2_300L, 4_574L]);
    }

    [Fact]
    public void ZeroedRow_IsRecoveredOnlyWhenItsVotingTotalReproducesTheFiledValue()
    {
        var issuer = Guid.NewGuid();
        var vouched = Row(issuer, reportedValue: 5_000_000, votingSole: 100_000);
        // $1,000 a share filed against a $50 close: the voting total is not the count.
        var unvouched = Row(issuer, reportedValue: 1_000_000, votingSole: 1_000);
        var rows = new List<BufferedHoldingRow> { vouched, unvouched };
        var revalued = new List<BufferedHoldingRow>();

        var repaired = Zeroed13FShareCountRepairer.Repair(rows, _ => 50m, revalued.Add);

        repaired.Should().Be(1);
        revalued.Should().Equal(vouched);
        vouched.Holding.Shares.Should().Be(100_000);
        vouched.ManagerEntry.Shares.Should().Be(100_000);
        unvouched.Holding.Shares.Should().Be(0);
        unvouched.ManagerEntry.Shares.Should().Be(0);
    }

    private static BufferedHoldingRow Row(Guid issuer, long reportedValue, long votingSole) =>
        new()
        {
            Holding = new InstitutionalHolding
            {
                EquityIssuerId = issuer,
                ShareType = ShareType.Shares,
                Shares = 0,
                FiledValue = reportedValue,
                VotingAuthSole = votingSole,
                FilingDate = new DateOnly(2026, 10, 29),
                ReportDate = new DateOnly(2026, 9, 30),
            },
            ManagerEntry = new HoldingManagerEntry { Shares = 0 },
            ReportedValue = reportedValue,
        };

    private sealed record RecordedFiling(
        string Accession,
        List<BufferedHoldingRow> Rows,
        ImportContext Context
    )
    {
        public BufferedHoldingRow Row(string cusip) =>
            Rows.Single(row => row.Holding.Cusip == cusip && row.Holding.OptionType == null);
    }

    private static readonly MethodInfo ParseHoldingRow = typeof(HoldingsImportService).GetMethod(
        "ParseHoldingRow",
        BindingFlags.NonPublic | BindingFlags.Static
    );

    // Each CUSIP stands for its own issuer, priced at the recorded quarter-end close; the
    // fixture's listings had no split after the quarter, so the close is the filing-basis price.
    private static RecordedFiling Replay(string fileName)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "Holdings",
                    "ZeroedShareCounts",
                    fileName
                )
            )
        );
        var root = document.RootElement;
        var accession = root.GetProperty("accession").GetString();
        var filingDate = DateOnly.Parse(root.GetProperty("filingDate").GetString());
        var reportDate = DateOnly.Parse(root.GetProperty("reportDate").GetString());
        var issuers = new Dictionary<string, Guid>();
        Guid Issuer(string cusip) =>
            issuers.TryGetValue(cusip, out var id) ? id : issuers[cusip] = Guid.NewGuid();

        var context = new ImportContext
        {
            CoverPages = new Dictionary<string, CoverPageRow>(),
            OtherManagers = new Dictionary<string, Dictionary<int, OtherManagerIdentity>>(),
        };
        foreach (var price in root.GetProperty("prices").EnumerateArray())
        {
            var cusip = price[0].GetString();
            context.StockPrices[(Issuer(cusip), null, reportDate)] = price[1].GetDecimal();
        }

        var holder = Guid.NewGuid();
        var rows = new List<BufferedHoldingRow>();
        foreach (var source in root.GetProperty("rows").EnumerateArray())
        {
            var cusip = source[0].GetString();
            var fields = new Dictionary<string, string>
            {
                ["SSHPRNAMTTYPE"] = source[1].GetString(),
                ["PUTCALL"] = source[2].GetString(),
                ["SSHPRNAMT"] = source[3].GetInt64().ToString(),
                ["VALUE"] = source[4].GetInt64().ToString(),
                ["VOTING_AUTH_SOLE"] = source[5].GetInt64().ToString(),
                ["VOTING_AUTH_SHARED"] = source[6].GetInt64().ToString(),
                ["VOTING_AUTH_NONE"] = source[7].GetInt64().ToString(),
                ["OTHERMANAGER"] = "",
                ["INVESTMENTDISCRETION"] = "SOLE",
                ["TITLEOFCLASS"] = "COM",
            };
            var parsed = ParseHoldingRow.Invoke(
                null,
                [
                    fields,
                    accession,
                    cusip,
                    new CusipTarget(Issuer(cusip), null),
                    holder,
                    filingDate,
                    reportDate,
                    context,
                ]
            );
            var type = parsed.GetType();
            rows.Add(
                new BufferedHoldingRow
                {
                    Holding = (InstitutionalHolding)type.GetField("Item1").GetValue(parsed),
                    ManagerEntry = (HoldingManagerEntry)type.GetField("Item2").GetValue(parsed),
                    ReportedValue = (long)type.GetField("Item4").GetValue(parsed),
                }
            );
        }

        return new RecordedFiling(accession, rows, context);
    }
}
