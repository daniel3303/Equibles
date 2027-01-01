using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A stand-in that reads no anchors takes its figures from the host's sources alone and never queries the anchor
/// tables, so a host without them still reads its own counts. The counts are made up.
/// </summary>
public class AnchoredStandInFactsTests
{
    private static readonly AnchoredStandIn Shares = AnchoredStandIns.SharesOutstanding;
    private static readonly Guid Legrand = Guid.NewGuid();

    private sealed class NoticeSource(params FinancialFact[] facts) : IStandInFactSource
    {
        public Task<List<FinancialFact>> Read(
            AnchoredStandIn standIn,
            IReadOnlyCollection<Guid> issuerIds,
            CancellationToken cancellationToken
        ) => Task.FromResult(facts.Where(f => issuerIds.Contains(f.EquityIssuerId)).ToList());
    }

    private static FinancialFact YearEnd(Guid issuer, int year, decimal shares) =>
        new()
        {
            EquityIssuerId = issuer,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = new DateOnly(year, 12, 31),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = shares,
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            FiledDate = new DateOnly(year + 1, 1, 12),
            DimensionsKey = "",
        };

    [Fact]
    public async Task Load_DefinitionWithoutAnchors_ReadsTheHostSourceOnly()
    {
        var source = new NoticeSource(
            YearEnd(Legrand, 2025, 262_096_701m),
            YearEnd(Guid.NewGuid(), 2025, 562_222_886m)
        );

        var history = await AnchoredStandInFacts.Load(
            Shares,
            financialFactRepository: null,
            financialConceptRepository: null,
            financialConceptAnchorRepository: null,
            [Legrand],
            CancellationToken.None,
            [source]
        );

        history
            .StandIns.Should()
            .ContainSingle()
            .Which.Should()
            .Match<FinancialFact>(f => f.Value == 262_096_701m && Shares.IsStandIn(f));
    }

    [Fact]
    public void CanLoad_DefinitionWithoutAnchors_NeedsAHostSource()
    {
        AnchoredStandInFacts.CanLoad(Shares, null, []).Should().BeFalse();
        AnchoredStandInFacts.CanLoad(Shares, null, [new NoticeSource()]).Should().BeTrue();
        AnchoredStandInFacts
            .CanLoad(AnchoredStandIns.CapitalExpenditures, null, [new NoticeSource()])
            .Should()
            .BeFalse();
    }

    [Fact]
    public void CanLoad_SumOfReportedParts_NeedsTheAnchorTables()
    {
        AnchoredStandInFacts
            .CanLoad(AnchoredStandIns.ShortTermDebt, null, [new NoticeSource()])
            .Should()
            .BeFalse();
    }

    // A presented line reads the filings' own statements, so a host with no anchor tables or sources still loads it.
    [Fact]
    public void CanLoad_PresentedReceivables_NeedsNoAnchorsOrSources()
    {
        AnchoredStandInFacts
            .CanLoad(AnchoredStandIns.AccountsReceivable, null, [])
            .Should()
            .BeTrue();
        AnchoredStandInFacts
            .CanLoad(AnchoredStandIns.CombinedReceivables, null, [])
            .Should()
            .BeTrue();
    }
}
