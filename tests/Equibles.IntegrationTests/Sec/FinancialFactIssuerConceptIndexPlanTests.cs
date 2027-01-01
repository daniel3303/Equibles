using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Proves the migrated covering index serves an issuer-batch fact read index-only: on a table far
/// larger than memory every heap fetch is a random read, so the read must never visit the heap.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactIssuerConceptIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task IssuerBatchFactRead_ScansTheCoveringIndexOnly()
    {
        var issuers = Enumerable
            .Range(0, 400)
            .Select(index => new EquityIssuer { Name = $"Issuer {index}" })
            .ToList();
        var concepts = Enumerable
            .Range(0, 10)
            .Select(index => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = $"Concept{index}",
            })
            .ToList();
        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuers);
            db.AddRange(concepts);
            db.AddRange(
                // Filed quarter by quarter, as on the live table, so one issuer's facts spread
                // across the heap instead of sitting on a few pages.
                from quarter in Enumerable.Range(0, 24)
                from issuer in issuers
                from concept in concepts
                select new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    Value = quarter,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2021, 1, 1).AddMonths(3 * quarter),
                    PeriodEnd = new DateOnly(2021, 3, 31).AddMonths(3 * quarter),
                    FiscalYear = 2021 + quarter / 4,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenQ,
                    FiledDate = new DateOnly(2021, 5, 1).AddMonths(3 * quarter),
                    AccessionNumber = $"{issuer.Name}-{quarter}",
                    DimensionsKey = quarter % 3 == 0 ? "segment" : "",
                }
            );
            await db.SaveChangesAsync();
        }
        await fixture.SettleForIndexOnlyReadsAsync("FinancialFact");
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuerIds = issuers.Take(5).Select(issuer => issuer.Id).ToList();
        var conceptIds = concepts.Take(3).Select(concept => concept.Id).ToList();
        var floor = new DateOnly(2023, 1, 1);

        // The valuation universe's shape: an issuer batch, a concept list and a period floor.
        var facts = await new FinancialFactRepository(context)
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f => conceptIds.Contains(f.FinancialConceptId) && f.PeriodEnd >= floor)
            .Select(f => new
            {
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.PeriodStart,
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.Form,
            })
            .ToListAsync();

        facts.Should().NotBeEmpty();
        var plan = await Explain(capture.Commands.Last());
        plan.Should()
            .Contain("Index Only Scan using \"IX_FinancialFact_IssuerConceptPeriod\"")
            .And.NotContain("Seq Scan on \"FinancialFact\"");
    }

    [Fact]
    public async Task OperatingIncomeMistagBatchReads_WarmCatalogAndColdFallback_AvoidSeqScanAndKeepOuterIndexOnlyScan()
    {
        var issuers = Enumerable
            .Range(0, 1_000)
            .Select(index => new EquityIssuer { Name = $"Issuer {index}" })
            .ToList();
        var activePairs = new (FactTaxonomy Taxonomy, string Tag)[]
        {
            (FactTaxonomy.UsGaap, "OperatingIncomeLoss"),
            (FactTaxonomy.IfrsFull, "ProfitLossFromOperatingActivities"),
            (FactTaxonomy.UsGaap, "Revenues"),
            (FactTaxonomy.UsGaap, "GrossProfit"),
            (FactTaxonomy.UsGaap, "OperatingCostsAndExpenses"),
            (FactTaxonomy.UsGaap, "CostsAndExpenses"),
            (FactTaxonomy.UsGaap, "OperatingExpenses"),
            (FactTaxonomy.UsGaap, "Assets"),
            (FactTaxonomy.UsGaap, "NetIncomeLoss"),
            (FactTaxonomy.UsGaap, "Liabilities"),
        };
        var activeConcepts = activePairs
            .Select(pair => new FinancialConcept
            {
                Taxonomy = pair.Taxonomy,
                Tag = pair.Tag,
                Label = pair.Tag,
            })
            .ToList();
        var activePairSet = activePairs.ToHashSet();
        var remainingMistagConcepts = OperatingIncomeMistag
            .StandardConceptPairs.Where(pair => !activePairSet.Contains(pair))
            .Select(pair => new FinancialConcept
            {
                Taxonomy = pair.Taxonomy,
                Tag = pair.Tag,
                Label = pair.Tag,
            })
            .ToList();
        // Realistic FinancialConcept table cardinality so planner selectivity on tag subqueries
        // reflects a real taxonomy instead of a 10-row table where every alias matches half the rows.
        var fillerConcepts = Enumerable
            .Range(0, 120)
            .Select(index => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = $"StandardFillerConcept{index:D3}",
                Label = $"StandardFillerConcept{index:D3}",
            })
            .ToList();
        var byTag = activeConcepts.ToDictionary(c => c.Tag);

        await using (var db = fixture.CreateDbContext())
        {
            db.AddRange(issuers);
            db.AddRange(activeConcepts);
            db.AddRange(remainingMistagConcepts);
            db.AddRange(fillerConcepts);
            var facts = new List<FinancialFact>(issuers.Count * 4 * activeConcepts.Count + 48_000);
            for (var quarter = 0; quarter < 4; quarter++)
            {
                var start = new DateOnly(2023, 1, 1).AddMonths(3 * quarter);
                var end = start.AddMonths(3).AddDays(-1);
                var filed = end.AddDays(40);
                for (var i = 0; i < issuers.Count; i++)
                {
                    var issuer = issuers[i];
                    var accession = $"acc-{i:D4}-{quarter:D2}";
                    var isMistaggedIssuer = i % 20 == 0;
                    foreach (var concept in activeConcepts)
                    {
                        var value = concept.Tag switch
                        {
                            "Revenues" => 1_000m + quarter,
                            "OperatingCostsAndExpenses" => 300m + quarter,
                            "OperatingIncomeLoss" => isMistaggedIssuer
                                ? 300m + quarter
                                : 700m + quarter,
                            _ => 500m + quarter,
                        };
                        facts.Add(
                            new FinancialFact
                            {
                                EquityIssuerId = issuer.Id,
                                FinancialConceptId = concept.Id,
                                Unit = "USD",
                                Value = value,
                                PeriodType = FactPeriodType.Duration,
                                PeriodStart = start,
                                PeriodEnd = end,
                                FiscalYear = start.Year,
                                FiscalPeriod = SecFiscalPeriod.FullYear,
                                Form = DocumentType.TenQ,
                                FiledDate = filed,
                                AccessionNumber = accession,
                                DimensionsKey = "",
                            }
                        );
                    }
                }
            }
            // Give FinancialFact realistic concept diversity (130 distinct concepts instead of 10)
            // so ANALYZE does not estimate the 8-tag revenue alias as 80% of the entire table.
            var fillerStart = new DateOnly(2023, 1, 1);
            var fillerEnd = new DateOnly(2023, 3, 31);
            var fillerFiled = new DateOnly(2023, 5, 10);
            for (var i = 0; i < 400; i++)
            {
                var issuer = issuers[i];
                var accession = $"acc-{i:D4}-00";
                foreach (var concept in fillerConcepts)
                {
                    facts.Add(
                        new FinancialFact
                        {
                            EquityIssuerId = issuer.Id,
                            FinancialConceptId = concept.Id,
                            Unit = "USD",
                            Value = 100m,
                            PeriodType = FactPeriodType.Duration,
                            PeriodStart = fillerStart,
                            PeriodEnd = fillerEnd,
                            FiscalYear = 2023,
                            FiscalPeriod = SecFiscalPeriod.FullYear,
                            Form = DocumentType.TenQ,
                            FiledDate = fillerFiled,
                            AccessionNumber = accession,
                            DimensionsKey = "",
                        }
                    );
                }
            }
            db.AddRange(facts);
            await db.SaveChangesAsync();
        }

        await fixture.SettleForIndexOnlyReadsAsync("FinancialFact", "FinancialConcept");

        using var catalog = new FinancialConceptCatalog(async ct =>
        {
            await using var ctx = fixture.CreateDbContext();
            var taxonomies = FinancialConceptCatalog.StandardTaxonomies;
            return await ctx.Set<FinancialConcept>()
                .AsNoTracking()
                .Where(c => taxonomies.Contains(c.Taxonomy))
                .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
                .ToListAsync(ct);
        });
        _ = await catalog.GetSnapshotAsync();

        var operatingIncomeLines = new List<ConceptKey>
        {
            new(byTag["OperatingIncomeLoss"].Id, FactTaxonomy.UsGaap, "OperatingIncomeLoss"),
            new(
                byTag["ProfitLossFromOperatingActivities"].Id,
                FactTaxonomy.IfrsFull,
                "ProfitLossFromOperatingActivities"
            ),
        };
        var floor = new DateOnly(2023, 1, 1);

        foreach (var batchSize in new[] { 1, 10, 200 })
        {
            var batchIds = issuers.Take(batchSize).Select(i => i.Id).ToList();

            var warmCapture = new CommandCapture();
            await using var warmContext = fixture.CreateDbContext(options =>
                options.AddInterceptors(warmCapture)
            );
            var warmRows = await new FinancialFactRepository(warmContext, catalog)
                .GetConsolidatedByIssuerIds(batchIds, operatingIncomeLines)
                .Where(f => f.PeriodEnd >= floor)
                .Select(f => new
                {
                    f.Id,
                    f.EquityIssuerId,
                    f.FinancialConceptId,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.Value,
                    f.Unit,
                    f.FiledDate,
                    f.Form,
                })
                .ToListAsync();

            var coldCapture = new CommandCapture();
            await using var coldContext = fixture.CreateDbContext(options =>
                options.AddInterceptors(coldCapture)
            );
            var coldRows = await new FinancialFactRepository(coldContext)
                .GetConsolidatedByIssuerIds(batchIds, operatingIncomeLines)
                .Where(f => f.PeriodEnd >= floor)
                .Select(f => new
                {
                    f.Id,
                    f.EquityIssuerId,
                    f.FinancialConceptId,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.Value,
                    f.Unit,
                    f.FiledDate,
                    f.Form,
                })
                .ToListAsync();

            warmRows.Should().NotBeEmpty();
            warmRows.Should().BeEquivalentTo(coldRows);

            var warmCommand = warmCapture.Commands.Last();
            warmCommand.Text.Should().NotContain("\"FinancialConcept\"");
            var warmPlan = await Explain(warmCommand);
            warmPlan
                .Should()
                .Contain(
                    "Index Only Scan using \"IX_FinancialFact_IssuerConceptPeriod\"",
                    $"batchSize={batchSize} warm plan:\n{warmPlan}"
                )
                .And.NotContain(
                    "Seq Scan on \"FinancialFact\"",
                    $"batchSize={batchSize} warm plan:\n{warmPlan}"
                )
                .And.NotContain(
                    "\"FinancialConcept\"",
                    $"batchSize={batchSize} warm plan:\n{warmPlan}"
                )
                .And.NotContain("Materialize", $"batchSize={batchSize} warm plan:\n{warmPlan}");

            var coldCommand = coldCapture.Commands.Last();
            coldCommand.Text.Should().Contain("\"FinancialConcept\"");
            var coldPlan = await Explain(coldCommand);
            coldPlan
                .Should()
                .Contain(
                    "Index Only Scan using \"IX_FinancialFact_IssuerConceptPeriod\"",
                    $"batchSize={batchSize} cold plan:\n{coldPlan}"
                )
                .And.NotContain(
                    "Seq Scan on \"FinancialFact\"",
                    $"batchSize={batchSize} cold plan:\n{coldPlan}"
                );
        }
    }

    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
            explain.Parameters.Add(parameter.Clone());
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
            lines.Add(reader.GetString(0));
        return string.Join('\n', lines);
    }

    private sealed record CapturedCommand(string Text, List<NpgsqlParameter> Parameters);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(
                new CapturedCommand(
                    command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()
                )
            );
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
