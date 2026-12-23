using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Reads the Item 408(a) trading-arrangement tags of filed 10-Qs (TestAssets/Sec/TradingArrangements:
/// each report's tagged arrangement facts and the contexts they use, cut from the filed envelope).
/// </summary>
public class InlineXbrlParserTradingArrangementsTests
{
    private const string DocOpen =
        "<html "
        + "xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:ixt=\"http://www.xbrl.org/inlineXBRL/transformation/2020-02-12\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:abc=\"http://www.example.com/20260930\" ";

    private const string EcdNamespace = "xmlns:ecd=\"http://xbrl.sec.gov/ecd/2026\"";

    private static List<ParsedTradingArrangement> Read(string fixture) =>
        new InlineXbrlParser().ParseTradingArrangements(
            File.ReadAllText(Path.Combine("TestAssets", "Sec", "TradingArrangements", fixture))
        );

    [Fact]
    public void Reads_every_adoption_and_termination_a_report_tags()
    {
        var arrangements = Read("pltr-10q-0001321655-26-000048.htm");

        arrangements.Should().HaveCount(8);
        arrangements.Should().OnlyContain(a => a.FilerCik == "0001321655");
        arrangements.Count(a => a.Rule10b51Adopted).Should().Be(6);
        arrangements.Count(a => a.Rule10b51Terminated).Should().Be(2);
        arrangements.Should().NotContain(a => a.NonRule10b51Adopted || a.NonRule10b51Terminated);

        var thiel = arrangements.Single(a => a.IndividualName == "Peter Thiel");
        thiel.IndividualTitle.Should().Be("Chairman of our Board of Directors");
        thiel.AdoptionDate.Should().Be(new DateOnly(2026, 8, 19));
        thiel.ExpirationDate.Should().Be(new DateOnly(2027, 12, 16));
        thiel.DurationDays.Should().Be(484);
        thiel.SecuritiesAmount.Should().Be(4_000_000m);
        thiel.TerminationDate.Should().BeNull();
        thiel.Terms.Should().StartWith("On August 19, 2026, PLTR Holdings II LLC");
    }

    [Fact]
    public void Keeps_a_persons_two_arrangements_apart_and_names_both_in_full()
    {
        var sankar = Read("pltr-10q-0001321655-26-000048.htm")
            .Where(a => a.IndividualName == "Shyam Sankar")
            .ToList();

        // The adoption's own context says "Mr. Sankar"; the same tagged individual is named in
        // full on the termination.
        sankar.Should().HaveCount(2);
        var terminated = sankar.Single(a => a.Rule10b51Terminated);
        terminated.Rule10b51Adopted.Should().BeFalse();
        terminated.TerminationDate.Should().Be(new DateOnly(2026, 8, 6));
        terminated.SecuritiesAmount.Should().BeNull();

        var adopted = sankar.Single(a => a.Rule10b51Adopted);
        adopted.AdoptionDate.Should().Be(new DateOnly(2026, 8, 10));
        adopted.ExpirationDate.Should().Be(new DateOnly(2027, 5, 11));
        adopted.DurationDays.Should().Be(274);
        adopted.SecuritiesAmount.Should().Be(1_450_000m);
        // The filed title tag stops one letter short of its last word.
        adopted
            .IndividualTitle.Should()
            .Be("Chief Technology Officer and Executive Vice President");
        adopted.Terms.Should().StartWith("On August 10, 2026, Mr. Sankar adopted");
    }

    [Fact]
    public void Leaves_out_an_expiry_that_falls_before_the_arrangement_was_ended()
    {
        // The termination's expiry tag sits on the quarter end of the report the passage cites
        // (March 31, 2026), months before the arrangement was ended.
        var terminated = Read("pltr-10q-0001321655-26-000048.htm")
            .Single(a => a.IndividualName == "David Glazer" && a.Rule10b51Terminated);

        terminated.TerminationDate.Should().Be(new DateOnly(2026, 8, 14));
        terminated.ExpirationDate.Should().BeNull();
    }

    [Fact]
    public void Reads_numeric_dates_month_first()
    {
        var arrangements = Read("nvda-10q-0001045810-26-000075.htm");

        arrangements
            .Select(a => (a.IndividualName, a.AdoptionDate, a.ExpirationDate, a.SecuritiesAmount))
            .Should()
            .BeEquivalentTo(
                new (string, DateOnly?, DateOnly?, decimal?)[]
                {
                    ("Aarti Shah", new DateOnly(2026, 5, 22), new DateOnly(2027, 5, 29), 6_500m),
                    (
                        "Timothy S. Teter",
                        new DateOnly(2026, 5, 22),
                        new DateOnly(2027, 12, 13),
                        547_942m
                    ),
                    (
                        "Colette M. Kress",
                        new DateOnly(2026, 6, 16),
                        new DateOnly(2027, 12, 14),
                        375_439m
                    ),
                }
            );
        arrangements.Should().OnlyContain(a => a.Rule10b51Adopted && !a.Rule10b51Terminated);
    }

    [Fact]
    public void Gives_a_lone_arrangement_the_detail_left_on_the_undimensioned_context()
    {
        var lora = Read("nvda-10q-0001045810-26-000101.htm").Should().ContainSingle().Subject;

        lora.IndividualName.Should().Be("Melissa Lora");
        lora.AdoptionDate.Should().Be(new DateOnly(2026, 9, 11));
        lora.DurationDays.Should().Be(361);
        lora.SecuritiesAmount.Should().Be(1_044m);
        // Tagged on the report-wide context, beside the all-false flags.
        lora.ExpirationDate.Should().Be(new DateOnly(2027, 9, 7));
    }

    [Fact]
    public void A_report_whose_flags_are_all_false_states_no_arrangement()
    {
        Read("meta-10q-0001628280-26-066773.htm").Should().BeEmpty();
    }

    [Fact]
    public void Leaves_a_report_wide_detail_unread_when_two_arrangements_could_own_it()
    {
        var html =
            DocOpen
            + EcdNamespace
            + "><body><ix:header><ix:resources>"
            + Context("E", null)
            + Context("A", "abc:AnnLeeMember")
            + Context("B", "abc:BobRayMember")
            + "</ix:resources></ix:header>"
            + Text("E", "TrdArrExpirationDate", "March 1, 2027")
            + Adoption("A", "Ann Lee", "August 3, 2026")
            + Adoption("B", "Bob Ray", "August 4, 2026")
            + "</body></html>";

        var arrangements = new InlineXbrlParser().ParseTradingArrangements(html);

        arrangements.Should().HaveCount(2);
        arrangements.Should().OnlyContain(a => a.ExpirationDate == null);
    }

    [Fact]
    public void A_detail_stated_twice_with_different_values_is_left_out()
    {
        var html =
            DocOpen
            + EcdNamespace
            + "><body><ix:header><ix:resources>"
            + Context("A", "abc:AnnLeeMember")
            + "</ix:resources></ix:header>"
            + Adoption("A", "Ann Lee", "August 3, 2026")
            + Text("A", "TrdArrAdoptionDate", "August 20, 2026")
            + Text("A", "TrdArrExpirationDate", "1 March 2027")
            + "</body></html>";

        var arrangement = new InlineXbrlParser()
            .ParseTradingArrangements(html)
            .Should()
            .ContainSingle()
            .Subject;

        arrangement.AdoptionDate.Should().BeNull();
        arrangement.ExpirationDate.Should().Be(new DateOnly(2027, 3, 1));
    }

    [Fact]
    public void Ignores_look_alike_tags_outside_the_sec_namespace()
    {
        var html =
            DocOpen
            + "xmlns:ecd=\"http://www.example.com/ecd/2026\""
            + "><body><ix:header><ix:resources>"
            + Context("A", "abc:AnnLeeMember")
            + "</ix:resources></ix:header>"
            + Adoption("A", "Ann Lee", "August 3, 2026")
            + "</body></html>";

        new InlineXbrlParser().ParseTradingArrangements(html).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "<ix:continuation id=\"t1\">until May 2027.</ix:continuation>",
        "Sells shares until May 2027."
    )]
    [InlineData("", null)]
    [InlineData(
        "<ix:continuation id=\"t1\">until May.</ix:continuation><ix:continuation id=\"t1\">until June.</ix:continuation>",
        null
    )]
    [InlineData(
        "<ix:continuation id=\"t1\" continuedAt=\"t1\">until May 2027.</ix:continuation>",
        null
    )]
    public void Terms_split_across_the_page_are_joined_or_left_out(string rest, string terms)
    {
        var html =
            DocOpen
            + EcdNamespace
            + "><body><ix:header><ix:resources>"
            + Context("A", "abc:AnnLeeMember")
            + "</ix:resources></ix:header>"
            + Adoption("A", "Ann Lee", "August 3, 2026")
            + "<ix:nonNumeric name=\"ecd:MtrlTermsOfTrdArrTextBlock\" contextRef=\"A\" continuedAt=\"t1\">Sells shares</ix:nonNumeric>"
            + rest
            + "</body></html>";

        new InlineXbrlParser()
            .ParseTradingArrangements(html)
            .Should()
            .ContainSingle()
            .Which.Terms.Should()
            .Be(terms);
    }

    private static string Context(string id, string individual) =>
        $"<xbrli:context id=\"{id}\"><xbrli:entity>"
        + "<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000000001</xbrli:identifier>"
        + (
            individual == null
                ? ""
                : "<xbrli:segment><xbrldi:explicitMember dimension=\"ecd:IndividualAxis\">"
                    + individual
                    + "</xbrldi:explicitMember></xbrli:segment>"
        )
        + "</xbrli:entity><xbrli:period><xbrli:startDate>2026-07-01</xbrli:startDate>"
        + "<xbrli:endDate>2026-09-30</xbrli:endDate></xbrli:period></xbrli:context>";

    private static string Text(string context, string tag, string value) =>
        $"<p><ix:nonNumeric name=\"ecd:{tag}\" contextRef=\"{context}\">{value}</ix:nonNumeric></p>";

    private static string Adoption(string context, string name, string adoptedOn) =>
        Text(context, "TrdArrIndName", name)
        + $"<p><ix:nonNumeric name=\"ecd:Rule10b51ArrAdoptedFlag\" contextRef=\"{context}\" "
        + "format=\"ixt:fixed-true\">adopted</ix:nonNumeric></p>"
        + Text(context, "TrdArrAdoptionDate", adoptedOn);
}
