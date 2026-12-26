using System.Collections.Concurrent;
using System.Data.Common;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class FinancialConceptRepositoryTests : ParadeDbMcpTestBase
{
    private const FactTaxonomy UsGaap = FactTaxonomy.UsGaap;
    private const FactTaxonomy Ifrs = FactTaxonomy.IfrsFull;

    private readonly ConcurrentDictionary<(FactTaxonomy Taxonomy, string Tag), byte> _asked = new();

    public FinancialConceptRepositoryTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task ReadTogether_AfterThePageThatTaughtIt_AnswersEveryLookupFromOneRead()
    {
        await Store((UsGaap, "Revenues"), (UsGaap, "Revenue"), (Ifrs, "Revenue"), (Ifrs, "Equity"));
        await BuildPage();

        var (answers, reads) = await BuildPage();

        reads.Should().Be(1);
        // The same rows as the lookups themselves: a tag stored in a taxonomy nobody asked for stays out.
        answers[0].Should().BeEquivalentTo([(UsGaap, "Revenues")]);
        answers[1].Should().BeEquivalentTo([(UsGaap, "Revenue"), (Ifrs, "Revenue")]);
        answers[2].Should().BeEquivalentTo([(Ifrs, "Equity")]);
        (await BuildPage(together: false)).Should().BeEquivalentTo((answers, 3));
    }

    [Fact]
    public async Task ReadTogether_AConceptStoredAfterAPageMissedIt_IsFoundByTheNextPage()
    {
        await Store((UsGaap, "Revenues"));
        (await BuildPage()).Answers[2].Should().BeEmpty();

        await Store((Ifrs, "Equity"));

        (await BuildPage()).Answers[2].Should().BeEquivalentTo([(Ifrs, "Equity")]);
    }

    [Fact]
    public async Task Resolve_OnceTheCommonReadEnded_AsksTheDatabaseAgainAndTeachesNothing()
    {
        await Store((UsGaap, "Revenues"));
        var reads = new ReadCounter();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(reads)
        );
        var concepts = new FinancialConceptRepository(context);
        using (concepts.ReadTogether(_asked))
            await concepts.Resolve([UsGaap], ["Revenues"]);

        (await concepts.Resolve([UsGaap], ["Revenues", "TypedByAVisitor"]))
            .Should()
            .ContainSingle();

        reads.Count.Should().Be(2);
        _asked.Keys.Should().BeEquivalentTo([(UsGaap, "Revenues")]);
    }

    [Fact]
    public async Task Describe_AQueryOfConcepts_ReturnsEachWithItsKeyAndWhatAPageShows()
    {
        DbContext.Add(
            new FinancialConcept
            {
                Taxonomy = UsGaap,
                Tag = "Revenues",
                Label = "Revenues",
                Description = "Amount of revenue recognized.",
                Balance = ConceptBalance.Credit,
            }
        );
        await Store((UsGaap, "Equity"), (Ifrs, "Revenue"));
        var concepts = new FinancialConceptRepository(DbContext);

        var described = await concepts.Describe(concepts.GetMatching([UsGaap], ["Revenues"]));

        var revenue = described.Should().ContainSingle().Subject;
        (revenue.Label, revenue.Description, revenue.Balance)
            .Should()
            .Be(("Revenues", "Amount of revenue recognized.", ConceptBalance.Credit));
        // The key a lookup by tag gives, so either way of finding a line reads it alike.
        (await concepts.Resolve([UsGaap], ["Revenues"]))
            .Should()
            .Equal(revenue.Key);
    }

    private async Task<(
        List<List<(FactTaxonomy Taxonomy, string Tag)>> Answers,
        int Reads
    )> BuildPage(bool together = true)
    {
        var reads = new ReadCounter();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(reads)
        );
        var concepts = new FinancialConceptRepository(context);
        using var common = together ? concepts.ReadTogether(_asked) : null;
        var answers = new List<List<ConceptKey>>
        {
            await concepts.Resolve([UsGaap], ["Revenues", "Equity"]),
            await concepts.Resolve([UsGaap, Ifrs], ["Revenue"]),
            await concepts.Resolve([Ifrs], ["Equity"]),
        };
        return (
            answers.Select(keys => keys.Select(key => (key.Taxonomy, key.Tag)).ToList()).ToList(),
            reads.Count
        );
    }

    private async Task Store(params (FactTaxonomy Taxonomy, string Tag)[] pairs)
    {
        DbContext.AddRange(
            pairs.Select(pair => new FinancialConcept { Taxonomy = pair.Taxonomy, Tag = pair.Tag })
        );
        await DbContext.SaveChangesAsync();
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
