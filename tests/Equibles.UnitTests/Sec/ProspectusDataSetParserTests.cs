using System.IO.Compression;
using System.Text;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Models;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The prospectus data set parser over real rows sliced from SEC's archives of 2025 Q4, 2026 Q2,
/// October 2026 and November 2026.
/// </summary>
public class ProspectusDataSetParserTests
{
    [Theory]
    [InlineData("ExpensesOverAssets", "10000")]
    [InlineData("ManagementFeesOverAssets", "-10000")]
    [InlineData("DistributionAndService12b1FeesOverAssets", "9999.999999995")]
    [InlineData("DistributionOrSimilarNon12b1FeesOverAssets", "-9999.999999995")]
    [InlineData("OtherExpensesOverAssets", "10000.00000001")]
    [InlineData("AcquiredFundFeesAndExpensesOverAssets", "-9999.999999999")]
    [InlineData("FeeWaiverOrReimbursementOverAssets", "-10001")]
    [InlineData("NetExpensesOverAssets", "9999.999999999")]
    public void Parse_FeeOverflowsAfterRounding_RejectsTheArchive(string tag, string value)
    {
        var act = () =>
            Parse(
                "2026-11",
                (table, line) =>
                    table == "num" && line.Contains("\t0.0387\t")
                        ? line.Replace("\tExpensesOverAssets\t", $"\t{tag}\t")
                            .Replace("\t0.0387\t", $"\t{value}\t")
                        : line
            );

        act.Should().Throw<InvalidDataException>().WithMessage($"*{tag}*{value}*");
    }

    [Theory]
    [InlineData("9999.99999999")]
    [InlineData("-9999.99999999")]
    [InlineData("9999.999999994")]
    [InlineData("-9999.999999994")]
    public void Parse_FeeFitsAfterRounding_PreservesTheFiledValue(string value)
    {
        var parsed = Parse(
            "2026-11",
            (table, line) => table == "num" ? line.Replace("\t0.0387\t", $"\t{value}\t") : line
        );

        parsed
            .Fees.Single(fee => fee.ClassId == "C000033067")
            .TotalExpenses.Should()
            .Be(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Parse_KeepsTheFiledUnits_AndLeavesUntaggedLinesNull()
    {
        var fee = Fee("2026-11", "C000033067");

        fee.TotalExpenses.Should().Be(0.0387m);
        fee.ManagementFee.Should().Be(0.0100m);
        fee.OtherExpenses.Should().Be(0.0287m);
        fee.DistributionFee.Should().Be(0m);
        fee.NetExpenses.Should().BeNull();
        fee.FeeWaiver.Should().BeNull();
        fee.NonPlanDistributionFee.Should().BeNull();
        fee.ProspectusDate.Should().BeNull();
        fee.EffectiveDate.Should().BeNull();
        fee.WaiverEndDate.Should().BeNull();
        fee.SeriesId.Should().Be("S000012125");
        fee.ClassName.Should().Be("SERIES ONE CLASS D");
        fee.Cik.Should().Be("5138");
        fee.FormType.Should().Be("485BPOS");
        fee.FilingDate.Should().Be(new DateOnly(2026, 11, 25));
    }

    [Fact]
    public void Parse_AWaiver_KeepsGrossAndNetApart_WithItsEndDate()
    {
        var fee = Fee("2026-11", "C000276796");

        fee.TotalExpenses.Should().Be(0.0042m);
        fee.FeeWaiver.Should().Be(-0.0019m);
        fee.NetExpenses.Should().Be(0.0023m);
        fee.WaiverEndDate.Should().Be(new DateOnly(2027, 7, 31));
        fee.ProspectusDate.Should().Be(new DateOnly(2026, 11, 2));
    }

    [Fact]
    public void Parse_AWaiverEndDateOnAnotherShareClassDocument_DoesNotCrossDocuments()
    {
        Fee("2026-11", "C000048838").WaiverEndDate.Should().Be(new DateOnly(2028, 1, 31));

        var withoutAdvisorEnd = Parse(
            "2026-11",
            (table, line) =>
                table == "txt" && line.Contains("FidelityStrategicRealReturnFund-AMCIZPRO")
                    ? ""
                    : line
        );
        var advisor = withoutAdvisorEnd.Fees.Single(fee => fee.ClassId == "C000048838");
        advisor.FeeWaiver.Should().Be(-0.0008m);
        advisor.NetExpenses.Should().Be(0.0095m);
        advisor.WaiverEndDate.Should().BeNull();

        var differingSiblingEnd = Parse(
            "2026-11",
            (table, line) =>
                table == "txt" && line.Contains("FidelityStrategicRealReturnFund-RetailPRO")
                    ? line.Replace("2028-01-31", "2027-06-30")
                    : line
        );
        differingSiblingEnd
            .Fees.Single(fee => fee.ClassId == "C000048838")
            .WaiverEndDate.Should()
            .Be(new DateOnly(2028, 1, 31));
    }

    [Fact]
    public void Parse_AProposedProspectus_IsLeftOut()
    {
        var data = Parse("2026-11");

        data.ProposalCount.Should().Be(2);
        data.AccessionNumbers.Should().Contain(["0001171520-26-000326", "0002109839-26-000013"]);
        data.Fees.Select(fee => fee.ClassId).Should().NotContain(["C000264573", "C000276008"]);
        data.UnknownForms.Should().BeEmpty();
    }

    [Fact]
    public void Parse_AFormItDoesNotKnow_IsLeftOutAndNamed()
    {
        var data = Parse(
            "2026-11",
            (table, line) => table == "sub" ? line.Replace("\t485BPOS\t", "\tPOS AMI\t") : line
        );

        data.UnknownForms.Should().OnlyContain(form => form == "POS AMI").And.HaveCount(3);
        data.Fees.Should().OnlyContain(fee => fee.FormType == "497");
    }

    // The data set names C000265930 on the rows of all three classes; only the context tells them apart.
    [Fact]
    public void Parse_ReadsTheClassFromTheTaggedContext_NotFromTheClassColumn()
    {
        var fees = Parse("2025q4").Fees;

        fees.Select(fee => (fee.ClassId, fee.TotalExpenses, fee.NetExpenses, fee.IsSeriesProven))
            .Should()
            .BeEquivalentTo([
                ("C000212343", (decimal?)0.0226m, (decimal?)0.0091m, false),
                ("C000265930", (decimal?)0.0236m, (decimal?)0.0098m, true),
                ("C000212344", (decimal?)0.0253m, (decimal?)0.0116m, false),
            ]);
        fees.Should().OnlyContain(fee => fee.SeriesId == "S000065632" && !fee.HasConflictingValues);
        fees.Should().OnlyContain(fee => fee.WaiverEndDate == new DateOnly(2026, 8, 1));
    }

    [Fact]
    public void Parse_AClassTaggedUnderAnotherSeriesThanSecRecords_IsLeftOut()
    {
        var data = Parse(
            "2026-11",
            (table, line) =>
                table == "num"
                    ? line.Replace("LegalEntity=S000105981", "LegalEntity=S000105982")
                    : line
        );

        data.UnattributedCount.Should().Be(1);
        data.Fees.Should().NotContain(fee => fee.ClassId == "C000276796");
    }

    [Fact]
    public void Parse_OneFilingWithTwoValuesForALine_IsMarked_AndTheLineStaysEmpty()
    {
        var fee = Fee("2026-10", "C000254617");

        fee.HasConflictingValues.Should().BeTrue();
        fee.ManagementFee.Should().BeNull();
        fee.TotalExpenses.Should().Be(0.0060m);
    }

    [Fact]
    public void Parse_SeveralProspectusesInOneFiling_AreDatedOnlyWhenOneDateCanApply()
    {
        Fee("2026-11", "C000243953").ProspectusDate.Should().Be(new DateOnly(2026, 11, 27));

        var differing = Parse("2026q2")
            .Fees.Where(fee => fee.AccessionNumber == "0001104659-26-043871");
        differing.Should().HaveCount(2).And.OnlyContain(fee => fee.ProspectusDate == null);

        var named = Parse(
            "2026q2",
            (table, line) =>
                table == "num"
                    ? line.Replace(
                        "Class=C000261610;DocumentInformationDocument=",
                        "Class=C000261610;DocumentInformationDocument=CalamosAutocallableIncomeETF;Was="
                    )
                    : line
        );
        named
            .Fees.Single(fee => fee.ClassId == "C000261610")
            .ProspectusDate.Should()
            .Be(new DateOnly(2025, 11, 28));
    }

    [Fact]
    public void Parse_RecordsWhenTheFilerStatesFinerFiguresThanTheDataSetKeeps()
    {
        Fee("2026-11", "C000048838").FiledDecimals.Should().Be(6);
        Fee("2026-11", "C000033067").FiledDecimals.Should().BeNull();
    }

    [Fact]
    public void Parse_AMissingColumnOrAShortRow_IsRefused()
    {
        var renamed = () =>
            Parse(
                "2026-11",
                (table, line) => table == "num" ? line.Replace("otherdims", "dims") : line
            );
        renamed.Should().Throw<InvalidDataException>().WithMessage("*num*otherdims*");

        var shortened = () =>
            Parse("2026-11", (table, line) => table == "scn" ? line.Replace("\tAMRGX", "") : line);
        shortened.Should().Throw<InvalidDataException>().WithMessage("*scn line*fields*");
    }

    [Theory]
    [InlineData("C000266406")] // management fee 0.65 beside a total of 0.0065
    [InlineData("C000266407")] // 0.75 for both
    [InlineData("C000274889")] // 0.05 for 0.05%
    public void IsImplausible_APercentageTaggedAsAFraction_IsFound(string classId)
    {
        ProspectusFeeScale.IsImplausible(Fee("2026q2", classId)).Should().BeTrue();
    }

    [Fact]
    public void IsImplausible_AnOrdinaryOrExpensiveTable_IsNot()
    {
        Parse("2026-11").Fees.Should().OnlyContain(fee => !ProspectusFeeScale.IsImplausible(fee));
        // A fund of business development companies, as filed on 2025-07: 13.49% in all.
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    ManagementFee = 0.0075m,
                    AcquiredFundFees = 0.1274m,
                    TotalExpenses = 0.1349m,
                }
            )
            .Should()
            .BeFalse();
        // A new share class whose waiver takes back nearly everything.
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    ManagementFee = 0.0095m,
                    OtherExpenses = 1.0244m,
                    TotalExpenses = 1.0339m,
                    NetExpenses = 0.0095m,
                }
            )
            .Should()
            .BeFalse();
    }

    [Fact]
    public void IsImplausible_AMixedScaleWaiver_IsFound_WhileValidSignsZerosAndRoundingAreKept()
    {
        var mixed = Parse(
            "2026-11",
            (table, line) =>
                table == "num" && line.Contains("C000276796")
                    ? line.Replace("\t-0.0019\t", "\t-0.19\t")
                    : line
        );
        var dreyfus = mixed.Fees.Single(fee => fee.ClassId == "C000276796");
        dreyfus.TotalExpenses.Should().Be(0.0042m);
        dreyfus.FeeWaiver.Should().Be(-0.19m);
        dreyfus.NetExpenses.Should().Be(0.0023m);
        ProspectusFeeScale.IsImplausible(dreyfus).Should().BeTrue();

        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0042m,
                    FeeWaiver = 0.19m,
                    NetExpenses = 0.0023m,
                }
            )
            .Should()
            .BeTrue();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.42m,
                    FeeWaiver = -0.0019m,
                    NetExpenses = 0.0023m,
                }
            )
            .Should()
            .BeTrue();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0025m,
                    FeeWaiver = -0.0010m,
                    NetExpenses = 0.15m,
                }
            )
            .Should()
            .BeTrue();
        ProspectusFeeScale
            .IsImplausible(new ProspectusFeeData { TotalExpenses = 0.0042m, FeeWaiver = -0.19m })
            .Should()
            .BeTrue();

        // Positive reduction, positive recoupment, explicit zeros and two-step rounding drift.
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0042m,
                    FeeWaiver = 0.0019m,
                    NetExpenses = 0.0023m,
                }
            )
            .Should()
            .BeFalse();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0042m,
                    FeeWaiver = 0.0005m,
                    NetExpenses = 0.0047m,
                }
            )
            .Should()
            .BeFalse();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0042m,
                    FeeWaiver = 0m,
                    NetExpenses = 0.0042m,
                }
            )
            .Should()
            .BeFalse();
        ProspectusFeeScale
            .IsImplausible(new ProspectusFeeData { TotalExpenses = 0.0042m, FeeWaiver = 0m })
            .Should()
            .BeFalse();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0042m,
                    FeeWaiver = -0.0042m,
                    NetExpenses = 0m,
                }
            )
            .Should()
            .BeFalse();
        ProspectusFeeScale
            .IsImplausible(
                new ProspectusFeeData
                {
                    TotalExpenses = 0.0103m,
                    FeeWaiver = -0.0008m,
                    NetExpenses = 0.0096m,
                }
            )
            .Should()
            .BeFalse();
    }

    private static ProspectusFeeData Fee(string dataSet, string classId) =>
        Parse(dataSet).Fees.Single(fee => fee.ClassId == classId);

    private static ProspectusDataSetData Parse(
        string dataSet,
        Func<string, string, string> rewrite = null
    )
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var table in (string[])["sub", "scn", "num", "txt"])
            {
                var lines = File.ReadAllLines(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "Prospectus",
                        dataSet,
                        table + ".tsv"
                    )
                );
                using var writer = new StreamWriter(
                    archive.CreateEntry(table + ".tsv").Open(),
                    new UTF8Encoding(false)
                );
                foreach (var line in lines)
                    writer.Write((rewrite == null ? line : rewrite(table, line)) + "\n");
            }
        zip.Position = 0;
        using var read = new ZipArchive(zip, ZipArchiveMode.Read);
        return ProspectusDataSetParser.Parse(read);
    }
}
