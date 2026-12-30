using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The day an answer is given as of reaches the host before it chooses its figures, since a filing it read later can
/// have settled one that was open on that day.
/// </summary>
public sealed class NotedFigureContextTests : NotedFigureTestBase
{
    private static readonly DateOnly Settled = new(2025, 6, 1);

    [Fact]
    public async Task Statement_AsOfADayBeforeAFilingSettledTheFigure_ShowsItAsItStoodThen()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new SettlingHost(Settled, Noted(NetIncome));

        var open = await Statement(noted, asOf: "2025-05-31");
        open.Text.Should().Contain($"| Net Income | $77,000,000 | USD | {Basis} |");
        open.WithoutNoted.Should().Be((await Statement(null, asOf: "2025-05-31")).Text);
        open.Capture.Notes.Should().Contain(CardNote);
        foreach (var later in new[] { "2025-06-01", null })
            (await Statement(noted, asOf: later))
                .Text.Should()
                .Be((await Statement(null, asOf: later)).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);

        noted
            .KnownOn.Should()
            .Equal(new DateOnly(2025, 5, 31), new DateOnly(2025, 6, 1), null, null);
    }

    // What the host gives is still checked: it can answer a past day with a later filing, or with another concept.
    [Fact]
    public async Task Statement_AHostThatIgnoresTheDay_StillShowsNothingFiledLater()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new SettlingHost(
            DateOnly.MaxValue,
            Noted(NetIncome) with
            {
                FiledDate = new DateOnly(2025, 3, 2),
            },
            Noted(Concept("SomethingElse"), 88m)
        );

        (await Statement(noted, asOf: "2025-03-01"))
            .Text.Should()
            .Be((await Statement(null, asOf: "2025-03-01")).Text);
        var shown = await Statement(noted, asOf: "2025-03-02");
        shown.Text.Should().Contain("$77,000,000").And.NotContain("$88,000,000");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_PassesTheCallersCancellationToEitherKindOfSource(bool readsTheDay)
    {
        var issuer = Issuer("ACME");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        INotedFigureSource source = readsTheDay
            ? new SettlingHost(Settled, Noted(NetIncome))
            : new CancellableHost();

        var read = () =>
            NotedFigureRows.Read(
                source,
                issuer,
                [new(FactTaxonomy.UsGaap, "NetIncomeLoss")],
                areBalances: false,
                NullLogger.Instance,
                new DateOnly(2025, 5, 31),
                cancelled.Token
            );

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Holds its figures open until the day a later filing settled them.</summary>
    private sealed class SettlingHost(DateOnly settled, params NotedFigure[] figures)
        : INotedFigureSource
    {
        public List<DateOnly?> KnownOn { get; } = [];

        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            CancellationToken cancellationToken
        ) => Read(issuer, concepts, new NotedFigureReadContext(), cancellationToken);

        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            NotedFigureReadContext context,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            KnownOn.Add(context.KnownOn);
            return Task.FromResult<IReadOnlyCollection<NotedFigure>>(
                (context.KnownOn ?? DateOnly.MaxValue.AddDays(-1)) < settled ? figures : []
            );
        }
    }

    /// <summary>A host written before the day was passed.</summary>
    private sealed class CancellableHost : INotedFigureSource
    {
        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyCollection<NotedFigure>>([]);
        }
    }
}
