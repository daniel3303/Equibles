using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

namespace Equibles.UnitTests.Sec;

using static RevenueRenameDecision;

public class RevenueBreakdownRenameTests
{
    private const string Axis = "srt:ProductOrServiceAxis";
    private const string OtherAxis = "us-gaap:ProductOrServiceAxis";
    private static readonly DateOnly Filed = new(2026, 2, 1);

    [Fact]
    public void Analyze_SameDayLinkedFilings_PreservesRawMatchesAndParentsInAnyOrder()
    {
        var old = new[] { Row("A", "first", 2024, 100m), Row("A", "first", 2025, 120m) };
        var current = new[]
        {
            DocumentOnly(Row("a", "second", 2024, 100m)),
            DocumentOnly(Row("a", "second", 2025, 120m)),
        };
        var linkedParents = current.Select(row =>
        {
            var parent = Parent(row);
            return parent with { Fact = parent.Fact with { AccessionNumber = "second" } };
        });
        var rows = old.Concat(current).ToArray();
        var parents = old.Select(Parent).Concat(linkedParents).ToArray();

        var axis = Assert.Single(Analyze(rows, parents));
        Assert.Equal(Axis, axis.Axis);
        Assert.Equal(RevenueRenameAnalysisStatus.Complete, axis.Status);
        Assert.Equal(4, axis.Observations.Count);
        var pair = Assert.Single(axis.Pairs);
        Assert.Equal(Accepted, pair.Decision);
        Assert.Equal("example:A", pair.FirstMember);
        Assert.Equal("example:a", pair.SecondMember);
        Assert.Contains(rows, row => row.Fact.Dimensions[0].Member == pair.Representative);
        Assert.Equal("example:A", pair.Representative);
        Assert.Empty(pair.CoFilings);
        Assert.Equal(2, pair.Overlaps.Count);
        foreach (var span in pair.Overlaps)
        {
            var year = span.End.Year - 2024;
            Assert.Equal(new DateOnly(span.End.Year, 1, 1), span.Start);
            Assert.True(span.HasPositiveMatch);
            Assert.False(span.HasContradiction);
            var first = Assert.Single(span.First);
            var second = Assert.Single(span.Second);
            Assert.Same(old[year], first.Source);
            Assert.Same(current[year], second.Source);
            Assert.Null(second.Source.Fact.AccessionNumber);
            Assert.Equal("second", second.AccessionNumber);
            Assert.Equal("document-second", second.DocumentId);
            Assert.Same(parents[year], Assert.Single(first.Parents));
            Assert.Same(parents[year + 2], Assert.Single(second.Parents));
        }

        var expected = JsonSerializer.Serialize(axis);
        var random = new Random(429);
        for (var i = 0; i < 10; i++)
        {
            var permuted = Analyze(
                rows.OrderBy(_ => random.Next()),
                parents.OrderBy(_ => random.Next())
            );
            Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(permuted)));
        }
    }

    [Theory]
    [InlineData("missing parent", 1)]
    [InlineData("duplicate period", 1)]
    [InlineData("zero", 1)]
    [InlineData("different start", 1)]
    [InlineData("unlinked IDs", 0)]
    public void Analyze_InsufficientDistinctPositiveSpans_OnlyReportsAvailableEvidence(
        string scenario,
        int matches
    )
    {
        var a = Row("A", "first", 2024, 100m);
        var b = Row("B", "second", 2024, 100m);
        var c = Row("A", "first", 2025, scenario == "zero" ? 0m : 120m);
        var d = Row("B", "second", 2025, c.Fact.Value);
        if (scenario == "different start")
            d = d with { Fact = d.Fact with { PeriodStart = d.Fact.PeriodStart.Value.AddDays(1) } };

        if (scenario == "unlinked IDs")
        {
            b = DocumentOnly(b);
            d = DocumentOnly(d);
        }

        DimensionalRevenueEvidence[] rows = [a, b, c, d];
        RevenueParentEvidence[] parents = [Parent(a), Parent(b), Parent(c), Parent(d)];
        if (scenario == "missing parent")
            parents = parents[..^1];

        if (scenario == "duplicate period")
        {
            var repeat = Row("B", "third", 2024, 100m);
            rows = [a, b, repeat];
            parents = [Parent(a), Parent(b), Parent(repeat), Parent(repeat)];
        }

        if (scenario == "zero")
        {
            var firstSibling = Row("C", "first", 2025, 50m);
            var secondSibling = Row("C", "second", 2025, 50m);
            rows = [.. rows, firstSibling, secondSibling];
            parents = [Parent(a), Parent(b), Parent(firstSibling), Parent(secondSibling)];
        }

        var axis = Assert.Single(Analyze(rows, parents));
        var pair = Pair(axis, "A", "B");
        Assert.Equal(InsufficientEvidence, pair.Decision);
        Assert.Null(pair.Representative);
        Assert.Equal(matches, pair.Overlaps.Count(span => span.HasPositiveMatch));
        if (scenario == "unlinked IDs")
        {
            Assert.Equal(2, pair.Overlaps.Count);
            Assert.All(
                pair.Overlaps,
                span =>
                {
                    Assert.False(span.HasContradiction);
                    Assert.Single(Assert.Single(span.First).Parents);
                    Assert.Single(Assert.Single(span.Second).Parents);
                }
            );
        }

        if (scenario == "zero")
        {
            var zero = pair.Overlaps.Single(span => span.End.Year == 2025);
            Assert.Single(Assert.Single(zero.First).Parents);
            Assert.Single(Assert.Single(zero.Second).Parents);
        }
    }

    [Fact]
    public void Analyze_HistoricalDuplicateValues_RetainsConflictingUnreconciledRows()
    {
        var a = Row("A", "first", 2024, 100m);
        var b = Row("B", "second", 2024, 100m);
        var older = Row("A", "older", 2024, 100m, filed: Filed.AddDays(-1));
        var conflicting = older with { Fact = older.Fact with { Value = 100.001m } };
        var c = Row("A", "first", 2025, 120m);
        var d = Row("B", "second", 2025, 120m);

        var result = Analyze(
            [a, b, c, d, older, conflicting, conflicting],
            [Parent(a), Parent(b), Parent(c), Parent(d), Parent(older)]
        );
        var axis = Assert.Single(result);

        var pair = Assert.Single(axis.Pairs);
        Assert.Equal(ConflictingEvidence, pair.Decision);
        Assert.Null(pair.Representative);
        Assert.Equal(2, pair.Overlaps.Count(span => span.HasPositiveMatch));
        var contradicted = Assert.Single(pair.Overlaps.Where(span => span.HasContradiction));
        Assert.Equal(2, contradicted.First.Count(row => ReferenceEquals(row.Source, conflicting)));
        Assert.All(
            contradicted.First.Where(row => row.Source.Fact.AccessionNumber == "older"),
            row => Assert.Empty(row.Parents)
        );
        Assert.Same(b, Assert.Single(contradicted.Second).Source);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("co-filing")]
    [InlineData("different value")]
    [InlineData("different value with unlinked IDs")]
    public void Analyze_TransitiveLinks_RejectsConflictedComponentsOnly(string conflict)
    {
        var historical = Row("A", "first", 2018, 5m);
        DimensionalRevenueEvidence[] proven = [historical, .. TransitiveRows()];
        var parents = proven.Select(Parent).ToList();
        var rows = proven.ToList();
        DimensionalRevenueEvidence extra = null;
        if (conflict == "co-filing")
        {
            // The shared filing is witnessed by a parent, and neither of these rows reconciles.
            var onAccession = Row("A", "additional", 2025, 75m);
            extra = DocumentOnly(Row("C", "additional", 2018, 75m));
            extra = extra with { Fact = extra.Fact with { PeriodStart = null, Decimals = null } };
            rows.AddRange([onAccession, extra]);
            var parent = Parent(onAccession);
            parents.Add(
                parent with
                {
                    Fact = parent.Fact with { DocumentId = extra.Fact.DocumentId, Value = 100m },
                }
            );
        }
        else if (conflict != "none")
        {
            extra = Row("C", "unreconciled", 2018, 6m);
            if (conflict == "different value with unlinked IDs")
                extra = DocumentOnly(extra);

            rows.Add(extra);
        }

        var axis = Assert.Single(Analyze(rows, parents));
        var reversed = Assert.Single(
            Analyze(Enumerable.Reverse(rows), Enumerable.Reverse(parents))
        );
        Assert.Equal(JsonSerializer.Serialize(axis), JsonSerializer.Serialize(reversed));
        var ab = Pair(axis, "A", "B");
        var bc = Pair(axis, "B", "C");
        var ac = Pair(axis, "A", "C");
        Assert.Equal(Accepted, Pair(axis, "D", "E").Decision);
        if (conflict == "none")
        {
            Assert.Equal(Accepted, ab.Decision);
            Assert.Equal("example:C", ab.Representative);
            Assert.Equal(ab.Representative, bc.Representative);
            Assert.Equal(InsufficientEvidence, ac.Decision);
            return;
        }

        Assert.Equal(BlockedByConflict, ab.Decision);
        Assert.Equal(BlockedByConflict, bc.Decision);
        Assert.Null(ab.Representative);
        Assert.Null(bc.Representative);
        Assert.Equal(ConflictingEvidence, ac.Decision);
        if (conflict == "co-filing")
        {
            var shared = Assert.Single(ac.CoFilings);
            Assert.Equal("additional", Assert.Single(shared.First).AccessionNumber);
            Assert.Same(extra, Assert.Single(shared.Second).Source);
            Assert.Empty(Assert.Single(shared.Second).Parents);
        }
        else
        {
            var span = Assert.Single(ac.Overlaps);
            Assert.True(span.HasContradiction);
            Assert.False(span.HasPositiveMatch);
            Assert.Empty(ac.CoFilings);
            Assert.Same(historical, Assert.Single(span.First).Source);
            Assert.Same(extra, Assert.Single(span.Second).Source);
            Assert.Empty(Assert.Single(span.Second).Parents);
        }
    }

    [Theory]
    [InlineData("dates")]
    [InlineData("documents")]
    [InlineData("accessions")]
    public void Analyze_RejectedFilingIdentity_RetainsRawCoFilingAcrossSpans(string conflict)
    {
        var first = Row("A", "additional", 2025, 75m);
        var second = Row("C", "additional", 2018, 75m);
        switch (conflict)
        {
            case "dates":
                second = second with { Fact = second.Fact with { FiledDate = Filed.AddDays(1) } };
                break;
            case "documents":
                first = first with { Fact = first.Fact with { DocumentId = "doc-a" } };
                second = second with { Fact = second.Fact with { DocumentId = "doc-c" } };
                break;
            case "accessions":
                first = first with { Fact = first.Fact with { DocumentId = "doc-shared" } };
                second = second with
                {
                    Fact = second.Fact with
                    {
                        AccessionNumber = "other-accession",
                        DocumentId = "doc-shared",
                    },
                };
                break;
        }

        DimensionalRevenueEvidence[] rows = [.. TransitiveRows(), first, second];
        var parents = rows.Select(Parent).ToArray();

        var axis = Assert.Single(Analyze(rows, parents));
        var ab = Pair(axis, "A", "B");
        var bc = Pair(axis, "B", "C");
        var ac = Pair(axis, "A", "C");
        Assert.Equal(Accepted, Pair(axis, "D", "E").Decision);
        Assert.Equal(BlockedByConflict, ab.Decision);
        Assert.Equal(BlockedByConflict, bc.Decision);
        Assert.Equal(2, ab.Overlaps.Count(overlap => overlap.HasPositiveMatch));
        Assert.Equal(2, bc.Overlaps.Count(overlap => overlap.HasPositiveMatch));
        Assert.Equal(ConflictingEvidence, ac.Decision);
        Assert.Empty(ac.Overlaps);
        var shared = Assert.Single(ac.CoFilings);
        var left = Assert.Single(shared.First);
        var right = Assert.Single(shared.Second);
        Assert.Same(first, left.Source);
        Assert.Same(second, right.Source);
        Assert.Equal(first.Fact.AccessionNumber, left.AccessionNumber);
        Assert.Equal(first.Fact.DocumentId, left.DocumentId);
        Assert.Equal(second.Fact.AccessionNumber, right.AccessionNumber);
        Assert.Equal(second.Fact.DocumentId, right.DocumentId);
        Assert.Empty(left.Parents);
        Assert.Empty(right.Parents);
        Assert.Equal(
            JsonSerializer.Serialize(axis),
            JsonSerializer.Serialize(Assert.Single(Analyze(rows.Reverse(), parents.Reverse())))
        );
    }

    [Fact]
    public void Analyze_NoRawFilingKey_ExcludesUnidentifiableEvidence()
    {
        var a = Row("A", "first", 2024, 100m);
        var b = Row("B", "second", 2024, 100m);
        var c = Row("A", "first", 2025, 120m);
        var d = Row("B", "second", 2025, 120m);
        var unidentified = b with { Fact = b.Fact with { AccessionNumber = null, Value = 999m } };

        var axis = Assert.Single(
            Analyze([a, b, c, d, unidentified], [Parent(a), Parent(b), Parent(c), Parent(d)])
        );

        Assert.Equal(4, axis.Observations.Count);
        Assert.Equal(Accepted, Assert.Single(axis.Pairs).Decision);
    }

    [Fact]
    public void Analyze_MultipleBreakdownAxes_ExcludesCrossCutFromRenameEvidence()
    {
        var old = new[] { Row("A", "first", 2024, 100m), Row("A", "first", 2025, 120m) };
        var current = new[] { Row("B", "second", 2024, 100m), Row("B", "second", 2025, 120m) };
        var cut = Row("B", "first", 2024, 999m);
        cut = cut with
        {
            Fact = cut.Fact with
            {
                Dimensions =
                [
                    .. cut.Fact.Dimensions,
                    new() { Axis = "srt:StatementGeographicalAxis", Member = "example:X" },
                ],
            },
        };
        DimensionalRevenueEvidence[] rows = [.. old, .. current, cut];
        var parents = old.Concat(current).Select(Parent).ToArray();

        var axis = Assert.Single(Analyze(rows, parents));

        Assert.Equal(4, axis.Observations.Count);
        var pair = Assert.Single(axis.Pairs);
        Assert.Equal(Accepted, pair.Decision);
        Assert.Empty(pair.CoFilings);
        Assert.Equal(2, pair.Overlaps.Count);
        Assert.All(
            pair.Overlaps,
            span =>
            {
                var year = span.End.Year - 2024;
                Assert.True(span.HasPositiveMatch);
                Assert.False(span.HasContradiction);
                Assert.Same(old[year], Assert.Single(span.First).Source);
                Assert.Same(current[year], Assert.Single(span.Second).Source);
            }
        );
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("raw axis")]
    [InlineData("qualifier")]
    [InlineData("unit")]
    [InlineData("concept")]
    [InlineData("namespace")]
    [InlineData("measure")]
    public void Analyze_ScopeDifferences_NeverLinkOrVetoAcrossScopes(string field)
    {
        var qualifier = new ParsedXbrlDimension
        {
            Axis = RevenueBreakdownCore.ConsolidationItemsAxis,
            Member = RevenueBreakdownCore.OperatingSegmentsMember,
        };
        RevenueFactEvidence Change(RevenueFactEvidence fact) =>
            field switch
            {
                "issuer" => fact with { IssuerId = "other-issuer" },
                "raw axis" => fact with
                {
                    Dimensions = [new() { Axis = OtherAxis, Member = fact.Dimensions[0].Member }],
                },
                "qualifier" => fact with { Dimensions = [.. fact.Dimensions, qualifier] },
                "unit" => fact with { Unit = "EUR" },
                "concept" => fact with { Concept = "example:DifferentRevenue" },
                "namespace" => fact with { ConceptNamespace = null },
                _ => fact with { Measure = RevenueBreakdownMeasure.OperatingIncome },
            };

        var a = Row("A", "first", 2024, 100m);
        var b = Row("A", "first", 2025, 120m);
        var c = Row("B", "second", 2024, 100m);
        var d = Row("B", "second", 2025, 120m);
        var crossScope = new[]
        {
            c with
            {
                Fact = Change(c.Fact),
            },
            d with
            {
                Fact = Change(d.Fact),
            },
            a with
            {
                Fact = Change(a.Fact with { Dimensions = c.Fact.Dimensions, Value = 999m }),
            },
        };

        var isolated = Analyze([a, b, .. crossScope], [Parent(a), Parent(b)]);
        Assert.All(isolated, scope => Assert.Empty(scope.Pairs));

        var scopes = Analyze(
            [a, b, c, d, .. crossScope],
            [Parent(a), Parent(b), Parent(c), Parent(d), .. crossScope.Take(2).Select(Parent)]
        );
        Assert.Equal(field == "measure" ? 1 : 2, scopes.Count);
        var pair = Assert.Single(scopes.SelectMany(scope => scope.Pairs));
        Assert.Equal(Accepted, pair.Decision);
        Assert.All(pair.Overlaps, overlap => Assert.True(overlap.HasPositiveMatch));
    }

    [Fact]
    public void Analyze_MemberLimit_AffectsOnlyItsExactAxis()
    {
        var wider = Enumerable
            .Range(0, XbrlMemberRenames.MaxMembers + 1)
            .Select(i => Row($"Wide{i}", "first", 2024, 10m, OtherAxis))
            .ToArray();
        DimensionalRevenueEvidence[] narrow =
        [
            Row("A", "first", 2024, 100m),
            Row("B", "second", 2024, 100m),
            Row("A", "first", 2025, 120m),
            Row("B", "second", 2025, 120m),
        ];

        var scopes = Analyze(wider.Concat(narrow), narrow.Select(Parent));

        var unresolved = scopes.Single(scope => scope.Axis == OtherAxis);
        Assert.Equal(RevenueRenameAnalysisStatus.MemberLimitExceeded, unresolved.Status);
        Assert.Empty(unresolved.Pairs);
        Assert.Equal(wider.Length, unresolved.Observations.Count);
        var resolved = scopes.Single(scope => scope.Axis == Axis);
        Assert.Equal(Accepted, Assert.Single(resolved.Pairs).Decision);
    }

    [Fact]
    public void Analyze_ComparisonBudget_RetainsInputsAndReturnsNoPartialVerdicts()
    {
        var a = Row("A", "first", 2024, 100m);
        var b = Row("B", "second", 2024, 100m);
        var rows = Enumerable.Repeat(a, 450).Concat(Enumerable.Repeat(b, 450));

        var result = Assert.Single(Analyze(rows, [Parent(a), Parent(b)]));

        Assert.Equal(RevenueRenameAnalysisStatus.ComparisonLimitExceeded, result.Status);
        Assert.Empty(result.Pairs);
        Assert.Equal(900, result.Observations.Count);
        Assert.Contains(result.Observations, row => ReferenceEquals(a, row.Source));
        Assert.Contains(result.Observations, row => ReferenceEquals(b, row.Source));
    }

    private static IReadOnlyList<RevenueAxisRenameEvidence> Analyze(
        IEnumerable<DimensionalRevenueEvidence> rows,
        IEnumerable<RevenueParentEvidence> parents
    ) => RevenueBreakdownResolver.AnalyzeMemberRenames(rows, parents);

    private static DimensionalRevenueEvidence[] TransitiveRows() =>
        [
            Row("A", "first", 2021, 10m),
            Row("A", "first", 2022, 20m),
            Row("B", "second", 2021, 10m),
            Row("B", "second", 2022, 20m),
            Row("B", "second", 2023, 30m),
            Row("B", "second", 2024, 40m),
            Row("C", "third", 2023, 30m, filed: Filed.AddDays(1)),
            Row("C", "third", 2024, 40m, filed: Filed.AddDays(1)),
            Row("D", "fourth", 2019, 50m),
            Row("D", "fourth", 2020, 60m),
            Row("E", "fifth", 2019, 50m),
            Row("E", "fifth", 2020, 60m),
        ];

    private static RevenueRenamePairEvidence Pair(
        RevenueAxisRenameEvidence axis,
        string first,
        string second
    ) =>
        Assert.Single(
            axis.Pairs.Where(pair =>
                pair.FirstMember == $"example:{first}" && pair.SecondMember == $"example:{second}"
            )
        );

    private static DimensionalRevenueEvidence Row(
        string member,
        string filing,
        int year,
        decimal value,
        string axis = Axis,
        DateOnly? filed = null
    ) =>
        new(
            new RevenueFactEvidence(
                $"row-{filing}-{year}-{member}",
                "example-issuer",
                "example:Revenue",
                RevenueBreakdownMeasure.Revenue,
                [new() { Axis = axis, Member = $"example:{member}" }],
                "USD",
                value,
                new DateOnly(year, 12, 31),
                filed ?? Filed,
                AccessionNumber: filing,
                ConceptNamespace: "https://example.com/taxonomy",
                PeriodStart: new DateOnly(year, 1, 1),
                Decimals: int.MaxValue
            )
        );

    private static DimensionalRevenueEvidence DocumentOnly(DimensionalRevenueEvidence row) =>
        row with
        {
            Fact = row.Fact with
            {
                AccessionNumber = null,
                DocumentId = $"document-{row.Fact.AccessionNumber}",
            },
        };

    private static RevenueParentEvidence Parent(DimensionalRevenueEvidence row)
    {
        var qualifiers = row.Fact.Dimensions.Skip(1).ToArray();
        return new(
            row.Fact with
            {
                InputId = $"parent-{row.Fact.InputId}",
                Dimensions = qualifiers,
            },
            qualifiers.Length == 0
                ? RevenueParentScope.Consolidated
                : RevenueParentScope.ScopedSubtotal
        );
    }
}
