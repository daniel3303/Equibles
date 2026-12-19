using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

namespace Equibles.UnitTests.Sec;

using static RevenueResolutionReason;

public class RevenueBreakdownOperatingIncomeTests
{
    private const string Segment = "ifrs-full:SegmentsAxis";
    private const string QualifierAxis = "ifrs-full:SegmentConsolidationItemsAxis";
    private const string QualifierMember = "ifrs-full:OperatingSegmentsMember";
    private const string UsSegment = "us-gaap:StatementBusinessSegmentsAxis";
    private const string UsQualifierAxis = "srt:ConsolidationItemsAxis";
    private const string UsQualifierMember = "us-gaap:OperatingSegmentsMember";
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 1);

    [Theory]
    [InlineData(2_900, -281, 2_619, 1_999, -620)]
    [InlineData(-70, -30, -100, -90, 10)]
    [InlineData(40, -40, 0, 0, 0)]
    [InlineData(0, 100, 100, 100, 0)]
    [InlineData(70, 30, 100, -10, -110)]
    public void ResolveOperatingIncome_ReportedSignedValues_ReturnsOriginalMembersAndDifference(
        int first,
        int second,
        int subtotal,
        int consolidated,
        int difference
    )
    {
        var a = Row("A", first);
        var b = Row("B", second);
        var parent = Subtotal(subtotal);
        var total = Consolidated(consolidated);

        var result = Resolve([b, a], [total, parent]);

        var group = Assert.Single(result.Groups);
        Assert.Equal(Segment, group.Axis);
        Assert.Collection(
            Assert.Single(group.Schemes),
            row => Assert.Same(a, row),
            row => Assert.Same(b, row)
        );
        Assert.Same(parent, Assert.Single(group.SubtotalEvidence));
        Assert.Same(total, Assert.Single(group.ConsolidatedEvidence));
        Assert.Equal((decimal)difference, group.UnallocatedAmount);
        Assert.Null(group.ComparisonDiagnostic);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveOperatingIncome_UsGaapContextAndReversedDimensionOrder_Resolves()
    {
        var qualifier = Dimension(UsQualifierAxis, UsQualifierMember);
        var row = Row("A", -9m);
        row = row with
        {
            DimensionIndex = 0,
            Fact = row.Fact with
            {
                Concept = "us-gaap:OperatingIncomeLoss",
                Dimensions = [Dimension(UsSegment, "example:A"), qualifier],
            },
        };
        var parent = Subtotal(-9m);
        parent = parent with
        {
            Fact = parent.Fact with { Concept = row.Fact.Concept, Dimensions = [qualifier] },
        };

        var group = Assert.Single(Resolve([row], [parent]).Groups);

        Assert.Equal(UsSegment, group.Axis);
        Assert.Same(row, Assert.Single(Assert.Single(group.Schemes)));
        Assert.Same(parent, Assert.Single(group.SubtotalEvidence));
    }

    [Theory]
    [InlineData(1000, 1005, -1, true)]
    [InlineData(-1000, -1005, -1, true)]
    [InlineData(-1000, -995, -1, true)]
    [InlineData(-1000, -1006, -2, false)]
    [InlineData(1000, 1005, 0, false)]
    [InlineData(1000, 1001, int.MaxValue, false)]
    [InlineData(0, 1, int.MinValue, false)]
    public void ResolveOperatingIncome_PrecisionAndAbsoluteRelativeCap_BothMustPass(
        int target,
        int value,
        int decimals,
        bool resolves
    )
    {
        var row = Row("A", value);
        var parent = Subtotal(target);
        parent = parent with { Fact = parent.Fact with { Decimals = decimals } };

        var result = Resolve([row], [parent, Consolidated(target)]);

        if (resolves)
        {
            var group = Assert.Single(result.Groups);
            Assert.Equal(0m, group.UnallocatedAmount);
            Assert.Equal((decimal)value, Assert.Single(Assert.Single(group.Schemes)).Fact.Value);
        }
        else
        {
            Assert.Empty(result.Groups);
            Assert.Equal(new(row, NoCompleteCover), Assert.Single(result.DirectDiagnostics));
        }
    }

    [Theory]
    [InlineData(28, true)]
    [InlineData(29, false)]
    public void ResolveOperatingIncome_BoundsAtDecimalScale_UseOriginalPrecision(
        int decimals,
        bool resolves
    )
    {
        var a = Change(Row("A", 1m), fact => fact with { Decimals = decimals });
        var b = Row("B", -0.0000000000000000000000000001m);
        var parent = Subtotal(1m);
        parent = parent with { Fact = parent.Fact with { Decimals = decimals } };

        var result = Resolve([a, b], [parent]);

        Assert.Equal(resolves ? 1 : 0, result.Groups.Count);
        if (!resolves)
            Assert.All(
                result.DirectDiagnostics,
                item => Assert.Equal(NoCompleteCover, item.Reason)
            );
    }

    [Fact]
    public void ResolveOperatingIncome_IndependentSchemes_SharesOneComparison()
    {
        var rows = new[] { Row("A", 110m), Row("B", -10m), Row("C", 80m), Row("D", 20m) };
        var subtotal = Subtotal(100m);
        var total = Consolidated(80m);

        var result = Resolve(rows, [subtotal, total, subtotal, total]);

        var group = Assert.Single(result.Groups);
        Assert.Collection(
            group.Schemes,
            scheme => Assert.Equal(rows[..2], scheme),
            scheme => Assert.Equal(rows[2..], scheme)
        );
        Assert.Equal(-20m, group.UnallocatedAmount);
        Assert.Equal(new[] { subtotal, subtotal }, group.SubtotalEvidence);
        Assert.Equal(new[] { total, total }, group.ConsolidatedEvidence);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveOperatingIncome_ZeroCanJoinEitherScheme_DiagnosesEveryMember()
    {
        var rows = new[]
        {
            Row("A", 110m),
            Row("B", -10m),
            Row("C", 80m),
            Row("D", 20m),
            Row("E", 0m),
        };

        var result = Resolve(rows, [Subtotal(100m), Consolidated(80m)]);

        Assert.Empty(result.Groups);
        Assert.Equal(
            rows.Select(row => new RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>(
                row,
                AmbiguousCover
            )),
            result.DirectDiagnostics
        );
        Assert.All(result.ParentDiagnostics, item => Assert.Equal(UnusedParent, item.Reason));
    }

    [Theory]
    [InlineData(13, 0, 0, SubsetSearchExhausted)]
    [InlineData(15, -1, -2, CoverSearchExhausted)]
    [InlineData(32, 0, 0, MemberLimitExceeded)]
    public void ResolveOperatingIncome_SearchCannotProveUniqueness_FailsClosed(
        int count,
        int value,
        int subtotal,
        RevenueResolutionReason reason
    )
    {
        var rows = Enumerable.Range(0, count).Select(i => Row($"Seg{i:00}", value)).ToArray();

        var result = Resolve(rows, [Subtotal(subtotal)]);

        Assert.Empty(result.Groups);
        Assert.Equal(count, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, diagnostic => Assert.Equal(reason, diagnostic.Reason));
    }

    [Fact]
    public void ResolveOperatingIncome_IntermediateSumExceedsDecimalRange_CancelsExactly()
    {
        var rows = new[]
        {
            Row("A", decimal.MaxValue),
            Row("B", decimal.MaxValue),
            Row("C", decimal.MinValue),
        };

        var group = Assert.Single(
            Resolve(rows, [Subtotal(decimal.MaxValue), Consolidated(decimal.MaxValue)]).Groups
        );

        Assert.Equal(rows, Assert.Single(group.Schemes));
        Assert.Equal(0m, group.UnallocatedAmount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ResolveOperatingIncome_UnrepresentableDifference_RetainsSources(
        bool negative,
        bool inRange
    )
    {
        var target = negative ? decimal.MaxValue : decimal.MinValue;
        var comparisonValue = inRange
            ? (negative ? 0.1m : -0.1m)
            : (negative ? decimal.MinValue : decimal.MaxValue);
        var total = Consolidated(comparisonValue);
        var result = Resolve([Row("A", target)], [Subtotal(target), total]);

        var group = Assert.Single(result.Groups);
        Assert.Null(group.UnallocatedAmount);
        Assert.Equal(UnrepresentableUnallocatedAmount, group.ComparisonDiagnostic);
        Assert.Same(total, Assert.Single(group.ConsolidatedEvidence));
        Assert.Empty(result.ParentDiagnostics);
    }

    [Theory]
    [InlineData("unqualified")]
    [InlineData("wrong-taxonomy")]
    [InlineData("wrong-qualifier-member")]
    [InlineData("geography")]
    [InlineData("product")]
    [InlineData("cross-cut")]
    public void ResolveOperatingIncome_UnsupportedContext_RejectsRow(string variant)
    {
        var geography = Dimension("ifrs-full:GeographicalAreasAxis", "example:A");
        var product = Dimension("ifrs-full:ProductsAndServicesAxis", "example:A");
        var elimination = Dimension(
            QualifierAxis,
            "ifrs-full:EliminationOfIntersegmentAmountsMember"
        );
        var row = Change(
            Row("A", 100m),
            fact =>
                fact with
                {
                    Dimensions = variant switch
                    {
                        "unqualified" => [fact.Dimensions[1]],
                        "wrong-taxonomy" =>
                        [
                            Dimension(UsQualifierAxis, UsQualifierMember),
                            fact.Dimensions[1],
                        ],
                        "wrong-qualifier-member" => [elimination, fact.Dimensions[1]],
                        "geography" => [Qualifier(), geography],
                        "product" => [Qualifier(), product],
                        _ => [.. fact.Dimensions, geography],
                    },
                }
        );

        var result = Resolve([row], [Subtotal(100m), Consolidated(100m)]);

        Assert.Empty(result.Groups);
        Assert.Equal(new(row, UnsupportedDirectContext), Assert.Single(result.DirectDiagnostics));
    }

    [Theory]
    [InlineData("selection", InvalidDimensionSelection)]
    [InlineData("qualifier-selection", InvalidDimensionSelection)]
    [InlineData("member", InvalidEvidence)]
    [InlineData("repeated-axis", InvalidEvidence)]
    [InlineData("precision", MissingPrecision)]
    [InlineData("input-id", InvalidEvidence)]
    [InlineData("filing", InvalidFilingIdentity)]
    public void ResolveOperatingIncome_IdentifiableMalformedSibling_BlocksCover(
        string variant,
        RevenueResolutionReason reason
    )
    {
        var good = Row("A", 100m);
        var bad = Row("B", -1m);
        bad = variant switch
        {
            "selection" => bad with { DimensionIndex = 2 },
            "qualifier-selection" => bad with { DimensionIndex = 0 },
            "member" => Change(
                bad with
                {
                    DimensionIndex = -1,
                },
                f => f with { Dimensions = [Qualifier(), Dimension(Segment, "malformed")] }
            ),
            "repeated-axis" => Change(
                bad,
                f => f with { Dimensions = [.. f.Dimensions, f.Dimensions[1]] }
            ),
            "precision" => Change(bad, f => f with { Decimals = null }),
            "input-id" => Change(bad, f => f with { InputId = "" }),
            _ => Change(bad, f => f with { DocumentId = " " }),
        };

        var result = Resolve([good, bad, null, null], [Subtotal(100m), null]);

        Assert.Empty(result.Groups);
        Assert.Equal(4, result.DirectDiagnostics.Count);
        Assert.Contains(new(good, InvalidSibling), result.DirectDiagnostics);
        Assert.Contains(new(bad, reason), result.DirectDiagnostics);
        RevenueEvidenceDiagnostic<DimensionalRevenueEvidence> empty = new(null, InvalidEvidence);
        Assert.Equal(2, result.DirectDiagnostics.Count(item => item == empty));
        Assert.Contains(new(null, InvalidEvidence), result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveOperatingIncome_RepeatedRawMember_ReportsEveryDuplicate()
    {
        var row = Row("A", 100m);
        var duplicate = Change(row, fact => fact with { InputId = "another-label" });

        var result = Resolve([row, duplicate, row], [Subtotal(100m)]);

        Assert.Empty(result.Groups);
        Assert.Equal(3, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(DuplicateMember, item.Reason));
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("accession")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("unit")]
    [InlineData("concept")]
    [InlineData("namespace")]
    [InlineData("measure")]
    [InlineData("scope")]
    [InlineData("context")]
    public void ResolveOperatingIncome_IncompatibleSubtotal_RejectsGroup(string variant)
    {
        var parent = Subtotal(100m);
        parent = parent with { Fact = DifferentAnchor(parent.Fact, variant) };
        var usQualifier = Dimension(UsQualifierAxis, UsQualifierMember);
        parent = variant switch
        {
            "scope" => parent with { Scope = RevenueParentScope.Consolidated },
            "context" => parent with { Fact = parent.Fact with { Dimensions = [usQualifier] } },
            _ => parent,
        };

        var result = Resolve([Row("A", 100m)], [parent, Consolidated(100m)]);

        Assert.Empty(result.Groups);
        Assert.Equal(MissingMatchingParent, Assert.Single(result.DirectDiagnostics).Reason);
        Assert.Equal(2, result.ParentDiagnostics.Count);
    }

    [Theory]
    [InlineData("value", ConflictingParents, ConflictingParents)]
    [InlineData("precision", ConflictingParents, ConflictingParents)]
    [InlineData("unknown", InvalidMatchingParent, MissingPrecision)]
    public void ResolveOperatingIncome_UnusableMatchingSubtotal_BlocksCover(
        string problem,
        RevenueResolutionReason groupReason,
        RevenueResolutionReason parentReason
    )
    {
        var parent = Subtotal(-100m);
        var invalid = parent with { Fact = ConflictingFact(parent.Fact, problem) };

        var result = Resolve([Row("A", -100m)], [parent, invalid, Consolidated(-100m)]);

        Assert.Empty(result.Groups);
        Assert.Equal(groupReason, Assert.Single(result.DirectDiagnostics).Reason);
        Assert.Contains(new(invalid, parentReason), result.ParentDiagnostics);
    }

    [Theory]
    [InlineData("value", ConflictingParents, ConflictingParents)]
    [InlineData("precision", ConflictingParents, ConflictingParents)]
    [InlineData("unknown", InvalidMatchingConsolidated, MissingPrecision)]
    [InlineData("dimensions", InvalidMatchingConsolidated, InvalidEvidence)]
    [InlineData("filing", InvalidMatchingConsolidated, InvalidFilingIdentity)]
    [InlineData("date", InvalidMatchingConsolidated, ConflictingFilingIdentity)]
    [InlineData("document", InvalidMatchingConsolidated, ConflictingFilingIdentity)]
    public void ResolveOperatingIncome_UnusableConsolidatedComparison_PreservesSubtotal(
        string problem,
        RevenueResolutionReason comparisonReason,
        RevenueResolutionReason parentReason
    )
    {
        var parent = Subtotal(-100m);
        var total = Consolidated(-100m);
        total = total with { Fact = total.Fact with { DocumentId = "document-1" } };
        var invalid = total with { Fact = ConflictingFact(total.Fact, problem) };

        var result = Resolve([Row("A", -100m)], [total, parent, invalid]);

        var group = Assert.Single(result.Groups);
        Assert.Same(parent, Assert.Single(group.SubtotalEvidence));
        Assert.Empty(group.ConsolidatedEvidence);
        Assert.Null(group.UnallocatedAmount);
        Assert.Equal(comparisonReason, group.ComparisonDiagnostic);
        Assert.Contains(new(invalid, parentReason), result.ParentDiagnostics);
        Assert.Empty(result.DirectDiagnostics);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("issuer")]
    [InlineData("accession")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("unit")]
    [InlineData("concept")]
    [InlineData("namespace")]
    [InlineData("measure")]
    [InlineData("scope")]
    public void ResolveOperatingIncome_NoCompatibleConsolidatedTotal_HasUnavailableDifference(
        string variant
    )
    {
        var parent = Subtotal(100m);
        var total = Consolidated(100m);
        total = total with { Fact = DifferentAnchor(total.Fact, variant) };
        if (variant == "scope")
            total = total with { Scope = RevenueParentScope.ScopedSubtotal };

        var result = Resolve([Row("A", 100m)], variant == "absent" ? [parent] : [parent, total]);

        var group = Assert.Single(result.Groups);
        Assert.Empty(group.ConsolidatedEvidence);
        Assert.Null(group.UnallocatedAmount);
        Assert.Equal(MissingMatchingConsolidated, group.ComparisonDiagnostic);
        Assert.Equal(variant == "absent" ? 0 : 1, result.ParentDiagnostics.Count);
    }

    [Fact]
    public void ResolveOperatingIncome_LinkedAndSameDayFilings_KeepsSourcesAndOrderingIndependent()
    {
        var a = Row("A", 80m);
        var b = Change(
            Row("B", 20m),
            fact =>
                fact with
                {
                    InputId = a.Fact.InputId,
                    AccessionNumber = null,
                    DocumentId = "document-1",
                }
        );
        var amended = Change(Row("A", -40m), fact => fact with { AccessionNumber = "filing-2" });
        var subtotal = Subtotal(100m);
        subtotal = subtotal with { Fact = subtotal.Fact with { DocumentId = "document-1" } };
        var consolidated = Consolidated(90m);
        consolidated = consolidated with
        {
            Fact = consolidated.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var amendmentSubtotal = Subtotal(-40m);
        amendmentSubtotal = amendmentSubtotal with
        {
            Fact = amendmentSubtotal.Fact with { AccessionNumber = "filing-2" },
        };
        var unrelatedRevenue = Change(
            a,
            fact =>
                fact with
                {
                    Measure = RevenueBreakdownMeasure.Revenue,
                    DocumentId = "conflicting-document",
                }
        );
        var rows = new[] { a, b, amended, unrelatedRevenue, unrelatedRevenue };
        var parents = new[] { consolidated, subtotal, amendmentSubtotal, subtotal };

        var result = Resolve(rows, parents);

        var original = Assert.Single(result.Groups.Where(group => group.UnallocatedAmount == -10m));
        Assert.Equal(new[] { a, b }, Assert.Single(original.Schemes));
        Assert.Same(consolidated, Assert.Single(original.ConsolidatedEvidence));
        Assert.Equal(new[] { subtotal, subtotal }, original.SubtotalEvidence);
        var amendment = Assert.Single(result.Groups, group => group.UnallocatedAmount is null);
        Assert.Same(amended, Assert.Single(Assert.Single(amendment.Schemes)));
        Assert.Equal(MissingMatchingConsolidated, amendment.ComparisonDiagnostic);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.All(
            result.DirectDiagnostics,
            item => Assert.Equal(new(unrelatedRevenue, UnsupportedMeasure), item)
        );
        Assert.Empty(result.ParentDiagnostics);

        var expected = JsonSerializer.Serialize(result);
        var random = new Random(429);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(
                expected,
                JsonSerializer.Serialize(
                    Resolve(rows.OrderBy(_ => random.Next()), parents.OrderBy(_ => random.Next()))
                )
            );
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveOperatingIncome_ConsolidatedIdentityLink_ConnectsSubtotalAndComparison(
        bool subtotalUsesAccession
    )
    {
        var row = Change(
            Row("A", 100m),
            fact =>
                fact with
                {
                    AccessionNumber = null,
                    DocumentId = "document-1",
                }
        );
        var subtotal = Subtotal(100m);
        if (!subtotalUsesAccession)
        {
            subtotal = subtotal with
            {
                Fact = subtotal.Fact with { AccessionNumber = null, DocumentId = "document-1" },
            };
        }

        var total = Consolidated(120m);
        total = total with { Fact = total.Fact with { DocumentId = "document-1" } };
        var documentOnly = total with { Fact = total.Fact with { AccessionNumber = null } };

        var result = Resolve([row], [subtotal, total, documentOnly]);

        var group = Assert.Single(result.Groups);
        Assert.Same(row, Assert.Single(Assert.Single(group.Schemes)));
        Assert.Same(subtotal, Assert.Single(group.SubtotalEvidence));
        Assert.Equal(20m, group.UnallocatedAmount);
        Assert.Equal(new[] { documentOnly, total }, group.ConsolidatedEvidence);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void ResolveOperatingIncome_ConsolidatedIdentityLink_MergesIndependentSchemes()
    {
        var (rows, parents) = SplitFiling();

        var result = Resolve(rows, parents);

        var group = Assert.Single(result.Groups);
        Assert.Equal(Segment, group.Axis);
        Assert.Collection(
            group.Schemes,
            scheme => Assert.Same(rows[0], Assert.Single(scheme)),
            scheme => Assert.Same(rows[1], Assert.Single(scheme))
        );
        Assert.Equal(new[] { parents[1], parents[0] }, group.SubtotalEvidence);
        Assert.Same(parents[2], Assert.Single(group.ConsolidatedEvidence));
        Assert.Equal(-10m, group.UnallocatedAmount);
        Assert.Null(group.ComparisonDiagnostic);
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve(rows.Reverse(), parents.Reverse()))
        );
    }

    [Fact]
    public void ResolveOperatingIncome_ConsolidatedIdentityLink_ReportsDuplicateMembers()
    {
        var (rows, parents) = SplitFiling(secondMember: "A");

        var result = Resolve(rows, parents);

        Assert.Empty(result.Groups);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.All(
            rows,
            row => Assert.Contains(new(row, DuplicateMember), result.DirectDiagnostics)
        );
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve(rows.Reverse(), parents.Reverse()))
        );
    }

    [Theory]
    [InlineData(90, int.MaxValue)]
    [InlineData(100, 0)]
    public void ResolveOperatingIncome_ConsolidatedIdentityLink_ReportsConflictingSubtotals(
        int linkedValue,
        int linkedDecimals
    )
    {
        var (rows, parents) = SplitFiling(secondValue: linkedValue);
        parents[1] = parents[1] with { Fact = parents[1].Fact with { Decimals = linkedDecimals } };

        var result = Resolve(rows, parents);

        Assert.Empty(result.Groups);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.All(
            rows,
            row => Assert.Contains(new(row, ConflictingParents), result.DirectDiagnostics)
        );
        Assert.Contains(new(parents[0], ConflictingParents), result.ParentDiagnostics);
        Assert.Contains(new(parents[1], ConflictingParents), result.ParentDiagnostics);
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve(rows.Reverse(), parents.Reverse()))
        );
    }

    [Fact]
    public void ResolveOperatingIncome_ConflictingConsolidatedLinks_PreserveIndependentMatches()
    {
        var (rows, parents) = SplitFiling();
        var link = parents[2];
        var conflict = link with { Fact = ConflictingFact(link.Fact, "document") };

        var result = Resolve(rows, [.. parents, conflict]);

        Assert.Equal(2, result.Groups.Count);
        for (var i = 0; i < rows.Length; i++)
        {
            var group = Assert.Single(
                result.Groups,
                group => group.SubtotalEvidence.Contains(parents[i])
            );
            Assert.Same(rows[i], Assert.Single(Assert.Single(group.Schemes)));
            Assert.Empty(group.ConsolidatedEvidence);
            Assert.Null(group.UnallocatedAmount);
            Assert.Equal(InvalidMatchingConsolidated, group.ComparisonDiagnostic);
        }

        Assert.Empty(result.DirectDiagnostics);
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.Contains(new(link, ConflictingFilingIdentity), result.ParentDiagnostics);
        Assert.Contains(new(conflict, ConflictingFilingIdentity), result.ParentDiagnostics);
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve(rows.Reverse(), [conflict, .. parents.Reverse()]))
        );
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("date")]
    [InlineData("conflict")]
    [InlineData("measure")]
    [InlineData("unknown")]
    [InlineData("dimensions")]
    [InlineData("no-subtotal")]
    public void ResolveOperatingIncome_UnqualifiedConsolidatedLink_LeavesSubtotalUnmatched(
        string problem
    )
    {
        var (rows, parents) = SplitFiling();
        var (row, subtotal, link) = (rows[1], parents[0], parents[2]);
        link = link with { Fact = link.Fact with { Value = 100m } };
        RevenueParentEvidence[] evidence = problem switch
        {
            "absent" => [subtotal],
            "conflict" =>
            [
                subtotal,
                link,
                link with
                {
                    Fact = ConflictingFact(link.Fact, "document"),
                },
            ],
            "measure" => [subtotal, link with { Fact = DifferentAnchor(link.Fact, problem) }],
            "no-subtotal" => [link],
            _ => [subtotal, link with { Fact = ConflictingFact(link.Fact, problem) }],
        };

        var result = Resolve([row], evidence);

        Assert.Empty(result.Groups);
        Assert.Equal(new(row, MissingMatchingParent), Assert.Single(result.DirectDiagnostics));
    }

    [Fact]
    public void ResolveOperatingIncome_ConsolidatedIdentityLink_RequiresKnownIdForMalformedSibling()
    {
        var (rows, parents) = SplitFiling();
        var malformed = Change(rows[1], fact => fact with { AccessionNumber = " " });

        var result = Resolve([rows[0], malformed], [parents[0], parents[2]]);

        var group = Assert.Single(result.Groups);
        Assert.Same(rows[0], Assert.Single(Assert.Single(group.Schemes)));
        Assert.Equal(-10m, group.UnallocatedAmount);
        Assert.Equal(
            new(malformed, InvalidFilingIdentity),
            Assert.Single(result.DirectDiagnostics)
        );
        Assert.Empty(result.ParentDiagnostics);
    }

    private static (
        DimensionalRevenueEvidence[] Rows,
        RevenueParentEvidence[] Parents
    ) SplitFiling(string secondMember = "B", decimal secondValue = 100m)
    {
        var accessionOnly = Subtotal(100m);
        var documentOnly = Subtotal(secondValue);
        documentOnly = documentOnly with
        {
            Fact = documentOnly.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var link = Consolidated(90m);
        link = link with { Fact = link.Fact with { DocumentId = "document-1" } };
        var documentRow = Change(
            Row(secondMember, secondValue),
            fact =>
                fact with
                {
                    AccessionNumber = null,
                    DocumentId = "document-1",
                }
        );
        return ([Row("A", 100m), documentRow], [accessionOnly, documentOnly, link]);
    }

    private static OperatingIncomeBreakdownResolution Resolve(
        IEnumerable<DimensionalRevenueEvidence> rows,
        IEnumerable<RevenueParentEvidence> parents
    ) => RevenueBreakdownResolver.ResolveOperatingIncome(rows, parents);

    private static RevenueFactEvidence DifferentAnchor(RevenueFactEvidence fact, string variant) =>
        variant switch
        {
            "issuer" => fact with { IssuerId = "another-issuer" },
            "accession" => fact with { AccessionNumber = "filing-2" },
            "start" => fact with { PeriodStart = Start.AddDays(1) },
            "end" => fact with { PeriodEnd = End.AddDays(-1) },
            "unit" => fact with { Unit = "eur" },
            "concept" => fact with { Concept = "example:AnotherConcept" },
            "namespace" => fact with { ConceptNamespace = "https://example.org/another-namespace" },
            "measure" => fact with { Measure = RevenueBreakdownMeasure.Revenue },
            _ => fact,
        };

    private static RevenueFactEvidence ConflictingFact(RevenueFactEvidence fact, string problem) =>
        problem switch
        {
            "value" => fact with { Value = fact.Value - 1m },
            "precision" => fact with { Decimals = 0 },
            "unknown" => fact with { Decimals = null },
            "filing" => fact with { DocumentId = " " },
            "date" => fact with { FiledDate = Filed.AddDays(1) },
            "document" => fact with { DocumentId = "document-2" },
            _ => fact with { Dimensions = [Qualifier()] },
        };

    private static DimensionalRevenueEvidence Change(
        DimensionalRevenueEvidence row,
        Func<RevenueFactEvidence, RevenueFactEvidence> change
    ) => row with { Fact = change(row.Fact) };

    private static DimensionalRevenueEvidence Row(string member, decimal value) =>
        new(Fact(member, value, [Qualifier(), Dimension(Segment, $"example:{member}")]), 1);

    private static RevenueParentEvidence Subtotal(decimal value) =>
        new(Fact("subtotal", value, [Qualifier()]), RevenueParentScope.ScopedSubtotal);

    private static RevenueParentEvidence Consolidated(decimal value) =>
        new(Fact("consolidated", value, []), RevenueParentScope.Consolidated);

    private static ParsedXbrlDimension Qualifier() => Dimension(QualifierAxis, QualifierMember);

    private static ParsedXbrlDimension Dimension(string axis, string member) =>
        new() { Axis = axis, Member = member };

    private static RevenueFactEvidence Fact(
        string id,
        decimal value,
        IReadOnlyList<ParsedXbrlDimension> dimensions
    ) =>
        new(
            id,
            "example-issuer",
            "ifrs-full:ProfitLossFromOperatingActivities",
            RevenueBreakdownMeasure.OperatingIncome,
            dimensions,
            "EUR",
            value,
            End,
            Filed,
            AccessionNumber: "filing-1",
            PeriodStart: Start,
            Decimals: int.MaxValue
        );
}
