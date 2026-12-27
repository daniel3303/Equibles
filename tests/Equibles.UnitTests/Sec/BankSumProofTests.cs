using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The proofs that keep a bank's quarter whose later filing moves one part of its sum, on the filings' own columns.
/// Every line a proof needs is then changed, turned, removed and doubled: each of these alone has to undo it.
/// </summary>
public class BankSumProofTests
{
    private static string Rows(string filings) =>
        (string)typeof(RecordedBankQuarters).GetField(filings).GetRawConstantValue();

    private static FinancialFact Proven(IEnumerable<(string Tag, FinancialFact Fact)> facts, string start) =>
        BankSumProof.Of(facts).Sums.SingleOrDefault(sum => sum.PeriodStart == DateOnly.Parse(start));

    [Theory]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-01-01", 557_999, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-04-01", 544_521, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-07-01", 591_637, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2011-10-01", 560_212, "0000109380-13-000081")]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2017-01-01", 66_874, "0000719220-18-000018")]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2017-04-01", 72_835, "0000719220-18-000018")]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2017-07-01", null, null)]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2017-10-01", 70_478, "0000719220-18-000018")]
    [InlineData(nameof(RecordedBankQuarters.Cvb), "2012-04-01", 65_252, "0001193125-12-347699")]
    [InlineData(nameof(RecordedBankQuarters.Cvb), "2012-10-01", null, null)]
    [InlineData(nameof(RecordedBankQuarters.Synovus), "2011-01-01", 301_598, "0001445305-12-001656")]
    [InlineData(nameof(RecordedBankQuarters.Synovus), "2011-04-01", 298_810, "0001445305-12-002570")]
    [InlineData(nameof(RecordedBankQuarters.Synovus), "2011-07-01", 361_995, "0001445305-12-003605")]
    [InlineData(nameof(RecordedBankQuarters.WashingtonFederal), "2010-04-01", 104_439, "0001193125-10-179911")]
    [InlineData(nameof(RecordedBankQuarters.WilsonBank), "2020-01-01", null, null)]
    public void Of_TheFilingsProveTheSum_TakesItFromTheFilingThatDoes(
        string filings,
        string start,
        int? thousands,
        string accession
    )
    {
        var proven = Proven(RecordedBankQuarters.Read(Rows(filings)), start);

        (proven?.Value / 1_000m).Should().Be(thousands);
        proven?.AccessionNumber.Should().Be(accession);
        proven?.FinancialConceptId.Should().Be(BankTopLine.ConceptId);
    }

    // Case, quarter proven, then the columns the proof reads: accession, first day, the lines it needs there.
    public static TheoryData<string, string, string, string, string> Needed =>
        new()
        {
            { "Zions", "2011-04-01", "0000109380-13-000081", "2011-04-01", "NII GROSS COST PROV DOMESTIC PROFIT OTHER SALES IMPAIRMENT" },
            { "Zions", "2011-04-01", "0000109380-13-000081", "2011-07-01", "NII GROSS COST PROV DOMESTIC PROFIT OTHER SALES IMPAIRMENT" },
            { "Zions", "2011-04-01", "0000109380-13-000081", "2011-01-01/2011-12-31", "NII NONII GROSS COST PROV DOMESTIC TAX PROFIT" },
            { "StBancorp", "2017-04-01", "0000719220-18-000018", "2017-04-01", "NONII GROSS IE AFTER COST PROV PRETAX3 GAINS" },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-04-01", "NI" },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-07-01", "NII" },
            { "Cvb", "2012-04-01", "0001193125-14-080427", "2012-01-01/2012-12-31", "NII" },
            { "Cvb", "2012-04-01", "0001193125-12-347699", "2012-04-01", "GROSS IE AFTER COST PRETAX NI" },
            { "WashingtonFederal", "2010-04-01", "0001193125-10-179911", "2010-04-01", "GROSS IE AFTER PROV NONII" },
            { "WashingtonFederal", "2010-04-01", "0000936528-11-000016", "2010-04-01", "IE AFTER PROV NONII" },
            { "WashingtonFederal", "2010-04-01", "0001200836-11-000020", "2010-04-01", "NII GROSS IE" },
        };

    [Theory]
    [MemberData(nameof(Needed))]
    public void Of_OneNeededLineIsChangedTurnedRemovedOrDoubled_ProvesNothing(
        string filings,
        string proven,
        string accession,
        string span,
        string lines
    )
    {
        var kept = new List<string>();
        foreach (var line in lines.Split(' '))
        foreach (var damage in new[] { "changed", "turned", "removed", "doubled" })
        {
            var facts = Damaged(Rows(filings), accession, span, line, damage);
            if (Proven(facts, proven) != null)
                kept.Add($"{line} {damage}");
        }

        kept.Should().BeEmpty();
    }

    // One line fewer still leaves four shared ones, so only a line that disagrees with the other year undoes the block.
    [Theory]
    [InlineData("NII")]
    [InlineData("GROSS")]
    [InlineData("PROFIT")]
    [InlineData("PROV")]
    [InlineData("PRETAX")]
    public void Of_ALineOfAMisdatedBlockDisagreesWithTheOtherYear_ProvesNoQuarterOfIt(string line)
    {
        foreach (var damage in new[] { "changed", "turned", "doubled" })
            BankSumProof
                .Of(Damaged(RecordedBankQuarters.Synovus, "0001445305-14-000721", "2011-04-01", line, damage))
                .Sums.Should()
                .BeEmpty();
    }

    [Fact]
    public void Of_TheFilingStatesTheOtherYearsQuartersToo_IsNoMisdatedBlock()
    {
        const string misdated = "0001445305-14-000721 10-K 2014-02-28 2011-01-01 2011-03-31 2011 Q1";
        var row = RecordedBankQuarters.Synovus.Split('\n').Single(line => line.StartsWith(misdated));

        BankSumProof
            .Of(
                RecordedBankQuarters.Read(
                    RecordedBankQuarters.Synovus
                        + "\n"
                        + row.Replace("2011-01-01 2011-03-31 2011", "2012-01-01 2012-03-31 2012")
                )
            )
            .Sums.Should()
            .BeEmpty();
    }

    // Both sides of the later statement can agree on another total: that is a restatement. So is a total that already
    // holds the gains, and a proof on other dates than the pair's proves nothing of its quarter.
    [Theory]
    [InlineData("GAINS=3617", "GAINS=4617", "COST=36597", "COST=37597")]
    [InlineData("NONII=12648", "NONII=17265", "COST=36597", "COST=37597")]
    [InlineData("2017-04-01 2017-06-30 2017 Q2 NONII=12648", "2017-03-31 2017-06-30 2017 Q2 NONII=12648", "", "")]
    public void Of_TheLaterFilingEarnsAnotherTotalOrDatesTheQuarterOtherwise_ProvesNothing(
        string line,
        string restated,
        string other,
        string otherRestated
    )
    {
        var rows = RecordedBankQuarters.StBancorp.Split('\n').ToList();
        var at = rows.FindIndex(row => row.StartsWith("0000719220-18-000018") && row.Contains(" Q2 "));
        rows[at] = rows[at].Replace(line, restated);
        if (other != "")
            rows[at] = rows[at].Replace(other, otherRestated);

        BankSumProof
            .Of(RecordedBankQuarters.Read(string.Join('\n', rows)))
            .Sums.Should()
            .NotContain(sum => sum.FiscalPeriod == SecFiscalPeriod.Q2);
    }

    [Fact]
    public void Of_ForeignOperationsEarnToo_DomesticPretaxIsNotTheCompanys()
    {
        var facts = RecordedBankQuarters.Read(RecordedBankQuarters.Zions);
        var year = facts.Single(f =>
            f.Tag == RecordedBankQuarters.Tags["DOMESTIC"] && f.Fact.FiscalPeriod == SecFiscalPeriod.FullYear
        );
        facts.Add(("IncomeLossFromContinuingOperationsBeforeIncomeTaxesForeign", year.Fact.Restamped(2011, year.Fact.FiscalPeriod)));

        BankSumProof.Of(facts).Sums.Should().BeEmpty();
    }

    // The day before the filing that proves a sum there is no proof, and no contradiction by it either.
    [Theory]
    [InlineData(nameof(RecordedBankQuarters.Zions), "2013-02-27")]
    [InlineData(nameof(RecordedBankQuarters.StBancorp), "2018-02-28")]
    [InlineData(nameof(RecordedBankQuarters.Synovus), "2014-02-27")]
    [InlineData(nameof(RecordedBankQuarters.WashingtonFederal), "2011-11-17")]
    public void Of_BeforeTheLaterFiling_NeedsAndProvesNothing(string filings, string day)
    {
        var known = RecordedBankQuarters
            .Read(Rows(filings))
            .FindAll(f => f.Fact.FiledDate <= DateOnly.Parse(day));
        List<FinancialFact> Of(string line) =>
            known.FindAll(f => f.Tag == RecordedBankQuarters.Tags[line]).ConvertAll(f => f.Fact);
        var (net, other) = (Of("NII"), Of("NONII"));
        var (netId, otherId) = (Guid.NewGuid(), Guid.NewGuid());
        net.ForEach(f => f.FinancialConceptId = netId);
        other.ForEach(f => f.FinancialConceptId = otherId);

        BankSumProof.Of(known).Sums.Should().BeEmpty();
        BankSumProof.IsNeeded(net, other).Should().BeFalse();
    }

    private static List<(string Tag, FinancialFact Fact)> Damaged(
        string rows,
        string accession,
        string span,
        string line,
        string damage
    )
    {
        var facts = RecordedBankQuarters.Read(rows);
        var dates = span.Split('/').Select(DateOnly.Parse).ToArray();
        var at = facts.FindIndex(f =>
            f.Tag == RecordedBankQuarters.Tags[line]
            && f.Fact.AccessionNumber == accession
            && f.Fact.PeriodStart == dates[0]
            && (dates.Length > 1 ? f.Fact.PeriodEnd == dates[1] : f.Fact.FiscalPeriod != SecFiscalPeriod.FullYear)
        );
        var fact = facts[at].Fact;
        switch (damage)
        {
            case "changed":
                fact.Value += 1_000m;
                break;
            case "turned":
                fact.Value = -fact.Value;
                break;
            case "removed":
                facts.RemoveAt(at);
                break;
            case "doubled":
                var again = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
                again.Value += 1_000m;
                facts.Add((facts[at].Tag, again));
                break;
        }
        return facts;
    }
}
