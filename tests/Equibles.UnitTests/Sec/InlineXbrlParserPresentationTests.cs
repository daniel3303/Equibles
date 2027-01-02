using System.Security.Cryptography;
using System.Text;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.UnitTests.Sec;

public class InlineXbrlParserPresentationTests
{
    private const string Product = "srt:ProductOrServiceAxis";
    private const string Geography = "srt:StatementGeographicalAxis";
    private const string FixtureName = "zts-0001555280-26-000011-species";

    [Fact]
    public void ParseEnvelope_SpeciesRevenue_ProvesTheFiledSwapInEveryYear()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", FixtureName);
        var bytes = File.ReadAllBytes(path + ".xhtml");
        var checksum = File.ReadAllText(path + ".sha256").Split(' ')[0];
        Convert.ToHexStringLower(SHA256.HashData(bytes)).Should().Be(checksum);
        var source = Encoding.UTF8.GetString(bytes);
        var result = new InlineXbrlParser().ParseEnvelope(source);
        var rows = result.Presentation.Conflicts;

        rows.Should().HaveCount(6);
        rows.Should()
            .OnlyContain(row =>
                row.Axis == Product
                && row.Kind == FactPresentationConflictKind.DirectCycle
                && row.Status == FactPresentationConflictStatus.Presented
            );
        AssertSpecies(
            "Dogs and Cats",
            "zts:HorsesMember",
            "zts:DogsAndCatsMember",
            6283,
            5993,
            5291
        );
        AssertSpecies("Horses", "zts:DogsAndCatsMember", "zts:HorsesMember", 304, 285, 285);
        result.Presentation.SuspectedCount.Should().Be(0);
        result.Facts.Should().HaveCount(33);
        result
            .Facts.Should()
            .Contain(fact =>
                fact.Dimensions.Any(d => d.Member == "us-gaap:ManufacturedProductOtherMember")
                && fact.Value == 88_000_000m
            );
        result
            .Facts.Should()
            .Contain(fact => fact.Dimensions.Count == 0 && fact.Value == 9_467_000_000m);

        void AssertSpecies(string label, string filed, string presented, params int[] millions)
        {
            var facts = rows.Where(row => row.PresentedLabel == label)
                .OrderByDescending(row => row.Fact.PeriodEnd)
                .ToList();
            facts.Select(row => row.Fact.PeriodEnd.Year).Should().Equal(2025, 2024, 2023);
            facts
                .Select(row => row.Fact.Value)
                .Should()
                .Equal(millions.Select(value => value * 1_000_000m));
            foreach (var fact in facts)
            {
                fact.FiledMember.Should().Be(filed);
                fact.PresentedMember.Should().Be(presented);
                fact.Fact.Dimensions.Should().Contain(d => d.Axis == Product && d.Member == filed);
                var occurrence = fact.Evidence.Occurrences.Should().ContainSingle().Subject;
                occurrence.TableOrdinal.Should().Be(1);
                occurrence.TableFingerprint.Should().MatchRegex("^[a-f0-9]{64}$");
                occurrence.RowOrdinal.Should().BePositive();
                occurrence.ColumnOrdinal.Should().BePositive();
                occurrence
                    .ContextXml.Should()
                    .StartWith($"<xbrli:context id=\"{occurrence.ContextId}\"");
                source.Should().Contain(occurrence.ContextXml);
                fact.Evidence.CycleGroups.Should()
                    .ContainSingle()
                    .Which.Should()
                    .Contain(row => row.FiledMember == presented && row.Value > 0);
            }
        }
    }

    [Fact]
    public void ParseEnvelope_CleanRowsWithFootnotesAndGenericMember_SettleWithoutSuspicion()
    {
        var reading = Read(
            [
                Context("a", "DogsAndCatsMember"),
                Context("b", "HorsesMember"),
                Context("other", "ManufacturedProductOtherMember"),
            ],
            Table(
                Row("$ Dogs and the Cats <sup>†</sup> (a):", "a"),
                Row("Horses (1)", "b"),
                Row("Sheep and other", "other")
            )
        );
        reading.FactsJudged.Should().Be(3);
        reading.LabelsMatched.Should().Be(2);
        reading.SuspectedCount.Should().Be(0);
        reading.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_LabelsShiftedOneRow_CountsOpenMismatchesOnly()
    {
        var reading = Read(
            [Context("a", "DogMember"), Context("b", "HorseMember"), Context("c", "CattleMember")],
            Table(Row("Other", "a"), Row("Dog", "b"), Row("Horse", "c"))
        );
        reading.SuspectedCount.Should().Be(2);
        reading.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_SubheadingAboveEmptySubtotal_DoesNotSupplyItsStub()
    {
        var reading = Read(
            [Context("a", "DogsMember"), Context("b", "HorsesMember")],
            Table(Row("Horses", "a"), "<tr><td>Dogs:</td></tr>", Row("", "b"))
        );
        reading.FactsJudged.Should().Be(1);
        reading.SuspectedCount.Should().Be(1);
        reading.Conflicts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("typed")]
    [InlineData("rowspan")]
    [InlineData("numeric stub")]
    [InlineData("hidden fact")]
    [InlineData("hidden reference")]
    [InlineData("nested")]
    public void ParseEnvelope_UnsafeOccurrence_CannotCloseACycle(string unsafeOccurrence)
    {
        List<string> contexts =
        [
            Context("a", "DogMember"),
            Context("b", "HorseMember"),
            Context("safe", "CattleMember"),
        ];
        var row = Row("Horse", "a");
        switch (unsafeOccurrence)
        {
            case "duplicate":
                contexts.Add(contexts[0]);
                break;
            case "typed":
                contexts[0] = Context(
                    "a",
                    "DogMember",
                    qualifier: "<xbrldi:typedMember dimension=\"x:TypeAxis\"><x:Value>Alpha</x:Value></xbrldi:typedMember>"
                );
                break;
            case "rowspan":
                row = row.Replace("<td>Horse", "<td rowspan=\"2\">Horse");
                break;
            case "numeric stub":
                row = row.Replace("Horse</td>", $"Horse{Number("a")}</td>");
                break;
            case "hidden fact":
                row = row.Replace(Number("a"), $"<ix:hidden>{Number("a")}</ix:hidden>");
                break;
            case "hidden reference":
                row = row.Replace(
                    Number("a"),
                    $"<span style=\"-sec-ix-hidden: elsewhere\">{Number("a")}</span>"
                );
                break;
            case "nested":
                row = $"<tr><td>Horse</td><td>{Table(Row("Horse", "a"))}</td></tr>";
                break;
        }
        var reading = Read(contexts, Table(row, Row("Dog", "b")) + Table(Row("Cattle", "safe")));
        reading.Conflicts.Should().BeEmpty();
        reading.LabelsMatched.Should().Be(1);
    }

    [Fact]
    public void ParseEnvelope_ThreeWayCycleInOneCrossCut_SeparatesOtherDimensions()
    {
        var us = Dimension(Geography, "x:UnitedStatesMember");
        var ca = Dimension(Geography, "x:CanadaMember");
        var qualified = Dimension("srt:ConsolidationItemsAxis", "us-gaap:OperatingSegmentsMember");
        var reading = Read(
            [
                Context("a", "DogMember", qualifier: us + qualified),
                Context("b", "HorseMember", qualifier: us + qualified),
                Context("c", "CattleMember", qualifier: us + qualified),
                Context("ca-a", "DogMember", qualifier: ca + qualified),
                Context("ca-b", "HorseMember", qualifier: ca + qualified),
            ],
            Table(
                Row("Horse", "a"),
                Row("Cattle", "b"),
                Row("Dog", "c"),
                Row("Dog", "ca-a"),
                Row("Horse", "ca-b")
            )
        );
        reading
            .Conflicts.Should()
            .HaveCount(3)
            .And.OnlyContain(row =>
                row.Axis == Product && row.Kind == FactPresentationConflictKind.DirectCycle
            );
        reading
            .Conflicts.Select(row => (row.FiledMember, row.PresentedMember))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("x:DogMember", "x:HorseMember"),
                    ("x:HorseMember", "x:CattleMember"),
                    ("x:CattleMember", "x:DogMember"),
                }
            );
    }

    [Fact]
    public void ParseEnvelope_OnlyOneYearSwapped_LeavesMatchingYearUnflagged()
    {
        var reading = Read(
            [
                Context("a", "DogMember"),
                Context("b", "HorseMember"),
                Context("old-a", "DogMember", 2024),
                Context("old-b", "HorseMember", 2024),
            ],
            Table(Row("Horse", "a", "old-b"), Row("Dog", "b", "old-a"))
        );
        reading
            .Conflicts.Should()
            .HaveCount(2)
            .And.OnlyContain(row =>
                row.Fact.PeriodEnd.Year == 2025
                && row.Status == FactPresentationConflictStatus.Presented
            );
        reading.LabelsMatched.Should().Be(2);
    }

    [Fact]
    public void ParseEnvelope_DisagreeingTables_RetainsAgreeingOccurrencesAndWithholds()
    {
        var reading = Read(
            [Context("a", "DogMember"), Context("b", "HorseMember")],
            Table(Row("Horse", "a"), Row("Dog", "b"))
                + Table(Row("Dog", "a"), Row("Horse", "b"))
                + Table(Row("Dog", "a"))
        );
        reading
            .Conflicts.Should()
            .HaveCount(2)
            .And.OnlyContain(row =>
                row.Kind == FactPresentationConflictKind.ContradictoryOccurrences
                && row.Status == FactPresentationConflictStatus.Withheld
                && row.PresentedMember == null
            );
        var dog = reading.Conflicts.Single(row => row.FiledMember == "x:DogMember");
        dog.Evidence.Occurrences.Select(row => (row.TableOrdinal, row.AgreesWithTag))
            .Should()
            .Equal((1, false), (2, true), (3, true));
        dog.Evidence.CycleGroups.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Pets")]
    [InlineData("")]
    public void ParseEnvelope_ProvenMembersInAnotherTable_WithholdsOnlyUnverifiedFacts(
        string unverifiedLabel
    )
    {
        var reading = Read(
            [
                Context("a", "DogMember"),
                Context("b", "HorseMember"),
                Context("old-a", "DogMember", 2024),
                Context("old-b", "HorseMember", 2024),
            ],
            Table(Row("Horse", "a"), Row("Dog", "b"))
                + Table(Row(unverifiedLabel, "old-a"), Row("Horse", "old-b"))
        );
        reading.Conflicts.Should().HaveCount(3);
        var old = reading.Conflicts.Single(row => row.Fact.PeriodEnd.Year == 2024);
        old.FiledMember.Should().Be("x:DogMember");
        old.Kind.Should().Be(FactPresentationConflictKind.PropagatedUnverified);
        old.Status.Should().Be(FactPresentationConflictStatus.Withheld);
        old.PresentedMember.Should().BeNull();
        old.Evidence.CycleGroups.Should().ContainSingle().Which.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("OtherMember", "Other")]
    [InlineData("TotalMember", "Total")]
    [InlineData("XMember", "X")]
    public void ParseEnvelope_AmbiguousMember_CannotProveCycle(string member, string humanized)
    {
        var reading = Read(
            [Context("a", "DogMember"), Context("b", member)],
            Table(Row(humanized, "a"), Row("Dog", "b"))
        );
        reading.FactsJudged.Should().Be(2);
        reading.Conflicts.Should().BeEmpty();
    }

    private static InlinePresentationReading Read(IEnumerable<string> contexts, string tables) =>
        new InlineXbrlParser()
            .ParseEnvelope(
                $"""
                <html xmlns:us-gaap="http://fasb.org/us-gaap/2025"><body>
                <ix:header><ix:resources>{string.Concat(contexts)}
                <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
                </ix:resources></ix:header>
                {tables}
                </body></html>
                """
            )
            .Presentation;

    private static string Context(
        string id,
        string member,
        int year = 2025,
        string qualifier = ""
    ) =>
        $"""
            <xbrli:context id="{id}"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">0000000100</xbrli:identifier>
            <xbrli:segment>{Dimension(
                Product,
                "x:" + member
            )}{qualifier}</xbrli:segment></xbrli:entity>
            <xbrli:period><xbrli:startDate>{year}-01-01</xbrli:startDate><xbrli:endDate>{year}-12-31</xbrli:endDate></xbrli:period></xbrli:context>
            """;

    private static string Dimension(string axis, string member) =>
        $"""<xbrldi:explicitMember dimension="{axis}">{member}</xbrldi:explicitMember>""";

    private static string Number(string context) =>
        $"""<ix:nonFraction contextRef="{context}" name="us-gaap:Revenues" unitRef="usd">123</ix:nonFraction>""";

    private static string Row(string label, params string[] contexts) =>
        $"<tr><td>{label}</td>{string.Concat(contexts.Select(context => $"<td>{Number(context)}</td>"))}</tr>";

    private static string Table(params string[] rows) => $"<table>{string.Concat(rows)}</table>";
}
