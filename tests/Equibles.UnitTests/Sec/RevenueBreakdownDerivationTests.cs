using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

namespace Equibles.UnitTests.Sec;

using static RevenueResolutionReason;

public class RevenueBreakdownDerivationTests
{
    private const string Segment = "us-gaap:StatementBusinessSegmentsAxis";
    private const string Product = "srt:ProductOrServiceAxis";
    private const string Geography = "srt:StatementGeographicalAxis";
    private const string AlternateProduct = "us-gaap:ProductOrServiceAxis";
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 1);
    private static readonly ParsedXbrlDimension Qualifier = new()
    {
        Axis = RevenueBreakdownCore.ConsolidationItemsAxis,
        Member = RevenueBreakdownCore.OperatingSegmentsMember,
    };

    [Fact]
    public void ResolveWithDerivations_UnqualifiedTargetAxis_RejectsArgument()
    {
        Assert.Throws<ArgumentException>(
            "targetAxis",
            () => RevenueBreakdownResolver.ResolveWithDerivations("SegmentsAxis", [], [], [])
        );
    }

    [Fact]
    public void ResolveWithDerivations_CompleteDirectCovers_SuppressApplicableCrossCuts()
    {
        var direct = new[] { Row("A", 60), Row("B", 40), Row("C", 80), Row("D", 20) };
        var cut = Leg("A", "X", 100);
        var duplicate = Leg("D", "X", 20);
        var malformed = Leg("E", "X", 50) with { DimensionIndexB = 0 };
        var unrelated = Leg("F", "X", 5) with
        {
            Fact = Leg("F", "X", 5).Fact with { Unit = "EUR" },
        };
        var parent = Parent();
        var original = RevenueBreakdownResolver.Resolve(direct, [parent]);

        var result = Resolve(direct, [cut, duplicate, malformed, unrelated, duplicate], [parent]);

        Assert.Equal(2, result.Schemes.Count);
        for (var i = 0; i < original.Schemes.Count; i++)
        {
            Assert.Equal(
                original.Schemes[i].Members,
                result.Schemes[i].Members.Select(member => member.Direct)
            );
            Assert.Equal(original.Schemes[i].Parents, result.Schemes[i].Parents);
            Assert.Null(result.Schemes[i].PartnerFamily);
        }
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
        Assert.Contains(new(cut, SuppressedByDirect), result.CrossCutDiagnostics);
        Assert.Equal(
            2,
            result.CrossCutDiagnostics.Count(item =>
                item.Evidence == duplicate && item.Reason == DuplicateCrossCutLeg
            )
        );
        Assert.Contains(new(malformed, InvalidDimensionSelection), result.CrossCutDiagnostics);
        Assert.Contains(new(unrelated, MissingMatchingParent), result.CrossCutDiagnostics);
    }

    [Fact]
    public void ResolveWithDerivations_PartialDirectCover_FillsMissingMembersFromOnePartner()
    {
        var direct = Row("A", 60);
        var redundant = Leg("A", "X", 30);
        var bx = Leg("B", "X", 3);
        var by = Leg("B", "Y", 12);
        var cx = Leg("C", "X", 20);
        var cy = Leg("C", "Y", 5);
        var parent = Parent();

        var result = Resolve([direct], [cy, redundant, by, cx, bx], [parent]);

        var scheme = Assert.Single(result.Schemes);
        Assert.Equal(Product, scheme.PartnerAxis);
        Assert.Equal(RevenueAxisFamily.Product, scheme.PartnerFamily);
        Assert.Same(parent, Assert.Single(scheme.Parents));
        Assert.Collection(
            scheme.Members,
            a =>
            {
                Assert.Equal("example:A", a.Member);
                Assert.Equal(60m, a.Value);
                Assert.Same(direct, a.Direct);
                Assert.Empty(a.CrossCuts);
            },
            b =>
            {
                Assert.Equal("example:B", b.Member);
                Assert.Equal(15m, b.Value);
                Assert.Null(b.Direct);
                Assert.Equal(new[] { bx, by }, b.CrossCuts);
            },
            c =>
            {
                Assert.Equal(25m, c.Value);
                Assert.Equal(new[] { cx, cy }, c.CrossCuts);
            }
        );
        Assert.Equal(new(redundant, SuppressedByDirect), Assert.Single(result.CrossCutDiagnostics));
    }

    [Fact]
    public void ResolveWithDerivations_CrossCutOutsideTargetAxis_RetainsDiagnostics()
    {
        var direct = Row("A", 60);
        var cut = new CrossCutRevenueEvidence(
            Fact("x-y", 40, int.MaxValue, Dim(Product, "X"), Dim(Geography, "Y"))
        );
        var parent = Parent();

        var result = Resolve([direct], [cut], [parent]);

        Assert.Empty(result.Schemes);
        var directDiagnostic = Assert.Single(result.DirectDiagnostics);
        Assert.Same(direct, directDiagnostic.Evidence);
        Assert.Equal(NoCompleteCover, directDiagnostic.Reason);
        var cutDiagnostic = Assert.Single(result.CrossCutDiagnostics);
        Assert.Same(cut, cutDiagnostic.Evidence);
        Assert.Equal(OutsideTargetAxis, cutDiagnostic.Reason);
        var parentDiagnostic = Assert.Single(result.ParentDiagnostics);
        Assert.Same(parent, parentDiagnostic.Evidence);
        Assert.Equal(UnusedParent, parentDiagnostic.Reason);
    }

    [Fact]
    public void ResolveWithDerivations_CrossCutForReportedMember_CannotReplaceDirectValue()
    {
        var direct = Row("A", 60);
        var cut = Leg("A", "X", 100);

        var result = Resolve([direct], [cut], [Parent()]);

        Assert.Empty(result.Schemes);
        var directDiagnostic = Assert.Single(result.DirectDiagnostics);
        Assert.Same(direct, directDiagnostic.Evidence);
        Assert.Equal(NoCompleteCover, directDiagnostic.Reason);
        var cutDiagnostic = Assert.Single(result.CrossCutDiagnostics);
        Assert.Same(cut, cutDiagnostic.Evidence);
        Assert.Equal(NoCompleteCover, cutDiagnostic.Reason);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("filing")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("unit")]
    [InlineData("concept")]
    [InlineData("namespace")]
    [InlineData("measure")]
    [InlineData("axis")]
    [InlineData("qualifier")]
    public void ResolveWithDerivations_IncompatibleDirectEvidence_LeavesDerivationAvailable(
        string field
    )
    {
        var direct = Row("A", 80);
        var fact = direct.Fact;
        direct = direct with
        {
            Fact = field switch
            {
                "issuer" => fact with { IssuerId = "other-issuer" },
                "filing" => fact with { AccessionNumber = "filing-2" },
                "start" => fact with { PeriodStart = Start.AddMonths(3) },
                "end" => fact with { PeriodEnd = End.AddMonths(-3) },
                "unit" => fact with { Unit = "EUR" },
                "concept" => fact with { Concept = "example:OtherRevenue" },
                "namespace" => fact with { ConceptNamespace = null },
                "measure" => fact with { Measure = RevenueBreakdownMeasure.OperatingIncome },
                "axis" => fact with { Dimensions = [Dim(Product, "A")] },
                _ => fact with { Dimensions = [fact.Dimensions[0], Qualifier] },
            },
        };
        var cut = Leg("A", "X", 100);
        var parent = Parent();

        var result = Resolve([direct], [cut], [parent]);

        var member = Assert.Single(Assert.Single(result.Schemes).Members);
        Assert.Same(cut, Assert.Single(member.CrossCuts));
        Assert.Same(direct, Assert.Single(result.DirectDiagnostics).Evidence);
        Assert.Empty(result.CrossCutDiagnostics);
    }

    [Fact]
    public void ResolveWithDerivations_DifferentDuration_RecordsLegacyPeriodSuppressionDifference()
    {
        var direct = Row("A", 80);
        direct = direct with { Fact = direct.Fact with { PeriodStart = Start.AddMonths(3) } };
        var cut = Leg("A", "X", 100);
        var legacy = RevenueBreakdownCore.RollUpCrossCuts(
            [cut.ToLegacy()],
            [Segment],
            [direct.ToLegacy()],
            new Dictionary<(DateOnly, string), IReadOnlyList<decimal>> { [(End, "USD")] = [100] }
        );

        Assert.Empty(legacy);
        var result = Resolve([direct], [cut], [Parent()]);
        Assert.Equal(100m, Assert.Single(Assert.Single(result.Schemes).Members).Value);
    }

    [Fact]
    public void ResolveWithDerivations_QualifierAndReversedIndices_UseExactScopedParent()
    {
        var a = Leg("A", "X", 45);
        var b = Leg("B", "Y", 55);
        a = new(a.Fact with { Dimensions = [Qualifier, .. a.Fact.Dimensions] }, 1, 2);
        b = new(
            b.Fact with
            {
                Dimensions = [b.Fact.Dimensions[1], Qualifier, b.Fact.Dimensions[0]],
            },
            0,
            2
        );
        var total = Parent();
        var scoped = new RevenueParentEvidence(
            total.Fact with
            {
                Dimensions = [Qualifier],
            },
            RevenueParentScope.ScopedSubtotal
        );

        Assert.Empty(Resolve([], [a, b], [total]).Schemes);
        var result = Resolve([], [a, b], [total, scoped]);
        var scheme = Assert.Single(result.Schemes);
        Assert.Equal(new[] { a, b }, scheme.Members.SelectMany(member => member.CrossCuts));
        Assert.Same(scoped, Assert.Single(scheme.Parents));
        Assert.Equal(new(total, UnusedParent), Assert.Single(result.ParentDiagnostics));
    }

    [Theory]
    [InlineData(Geography)]
    [InlineData(AlternateProduct)]
    public void ResolveWithDerivations_CompetingPartnerAxes_RequiresUniquePartner(string otherAxis)
    {
        var first = Leg("A", "X", 100);
        var other = Leg("B", "Y", 100, otherAxis);
        var partial = other with { Fact = other.Fact with { Value = 50 } };
        var total = Parent();

        var ambiguous = Resolve([], [first, other], [total]);
        Assert.Empty(ambiguous.Schemes);
        Assert.Equal(2, ambiguous.CrossCutDiagnostics.Count);
        Assert.All(
            ambiguous.CrossCutDiagnostics,
            item => Assert.Equal(AmbiguousPartner, item.Reason)
        );

        var resolved = Resolve([], [first, partial], [total]);
        Assert.Equal(Product, Assert.Single(resolved.Schemes).PartnerAxis);
        Assert.Equal(new(partial, NoCompleteCover), Assert.Single(resolved.CrossCutDiagnostics));
    }

    [Theory]
    [InlineData(Geography)]
    [InlineData(AlternateProduct)]
    public void ResolveWithDerivations_IncompletePartnerCandidates_CannotBeMixed(string otherAxis)
    {
        var direct = Row("A", 20);
        var b = Leg("B", "X", 40);
        var c = Leg("C", "Y", 40, otherAxis);

        var result = Resolve([direct], [b, c], [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(direct, NoCompleteCover), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(2, result.CrossCutDiagnostics.Count);
        Assert.All(result.CrossCutDiagnostics, item => Assert.Equal(NoCompleteCover, item.Reason));
    }

    [Fact]
    public void ResolveWithDerivations_DuplicateOrMalformedLeg_DoesNotLeaveASmallerCandidate()
    {
        var good = Leg("A", "X", 100);
        var duplicate = good with { DimensionIndexA = 1, DimensionIndexB = 0, ConceptRank = 2 };
        var invalid = Leg("B", "Y", 0);
        invalid = invalid with { Fact = invalid.Fact with { Decimals = null } };
        var unknown = Leg("C", "Y", 100, "example:CustomAxis");
        var sameFamily = Leg("D", "X", 100, "ifrs-full:SegmentsAxis");

        var duplicateResult = Resolve([], [good, duplicate, good], [Parent()]);
        Assert.Empty(duplicateResult.Schemes);
        Assert.Equal(3, duplicateResult.CrossCutDiagnostics.Count);
        Assert.All(
            duplicateResult.CrossCutDiagnostics,
            item => Assert.Equal(DuplicateCrossCutLeg, item.Reason)
        );

        var invalidResult = Resolve([], [good, invalid, unknown, sameFamily, null], [Parent()]);
        Assert.Empty(invalidResult.Schemes);
        Assert.Equal(5, invalidResult.CrossCutDiagnostics.Count);
        Assert.Contains(new(good, InvalidSibling), invalidResult.CrossCutDiagnostics);
        Assert.Contains(new(invalid, MissingPrecision), invalidResult.CrossCutDiagnostics);
        Assert.Contains(
            new(unknown, UnsupportedCrossCutContext),
            invalidResult.CrossCutDiagnostics
        );
        Assert.Contains(
            new(sameFamily, UnsupportedCrossCutContext),
            invalidResult.CrossCutDiagnostics
        );
        Assert.Contains(new(null, InvalidEvidence), invalidResult.CrossCutDiagnostics);
    }

    [Fact]
    public void ResolveWithDerivations_DirectMemberConflict_PreventsReplacement()
    {
        var first = Row("A", 10);
        var second = Row("A", 20);
        var cut = Leg("B", "X", 80);

        var result = Resolve([first, second], [cut], [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(DuplicateMember, item.Reason));
        Assert.Equal(new(cut, DuplicateMember), Assert.Single(result.CrossCutDiagnostics));
    }

    [Fact]
    public void ResolveWithDerivations_ConflictingParentPrecision_RejectsBothParents()
    {
        var cut = Leg("A", "X", 100);
        var result = Resolve([], [cut], [Parent(), Parent(decimals: 0)]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(cut, ConflictingParents), Assert.Single(result.CrossCutDiagnostics));
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.All(result.ParentDiagnostics, item => Assert.Equal(ConflictingParents, item.Reason));
    }

    [Fact]
    public void ResolveWithDerivations_OnePartnerSupportsIndependentCovers_UsesAllMembersOnce()
    {
        var direct = Row("A", 100);
        var partial = Row("B", 25);
        var redundant = Leg("B", "X", 25);
        var cx = Leg("C", "X", 30);
        var cy = Leg("C", "Y", 45);

        var result = Resolve([direct, partial], [redundant, cx, cy], [Parent()]);

        Assert.Collection(
            result.Schemes,
            exact =>
            {
                Assert.Null(exact.PartnerAxis);
                Assert.Same(direct, Assert.Single(exact.Members).Direct);
            },
            mixed =>
            {
                Assert.Equal(Product, mixed.PartnerAxis);
                Assert.Same(partial, mixed.Members[0].Direct);
                Assert.Equal(new[] { cx, cy }, mixed.Members[1].CrossCuts);
            }
        );
        Assert.Equal(new(redundant, SuppressedByDirect), Assert.Single(result.CrossCutDiagnostics));
    }

    [Fact]
    public void ResolveWithDerivations_AmbiguousCover_BlocksACompetingUniqueCover()
    {
        var a = Leg("A", "X", 100);
        var b = Leg("B", "X", 100);
        var zero = Leg("C", "X", 0);
        var other = Leg("D", "X", 100, Geography);

        var result = Resolve([], [a, b, zero, other], [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(4, result.CrossCutDiagnostics.Count);
        Assert.All(result.CrossCutDiagnostics, item => Assert.Equal(AmbiguousCover, item.Reason));
    }

    [Theory]
    [InlineData(1000, 1000.2, 1, 1, true)]
    [InlineData(1000, 1000.3, 1, 1, false)]
    [InlineData(1000, 1000.75, int.MaxValue, 0, false)]
    [InlineData(100, 100.5, 0, 0, true)]
    [InlineData(100, 100.6, 0, 0, false)]
    public void ResolveWithDerivations_OriginalPrecisionAndRelativeCap_MustBothHold(
        int total,
        double sum,
        int legDecimals,
        int parentDecimals,
        bool accepted
    )
    {
        var legs = new[]
        {
            Leg("A", "X", 1, decimals: legDecimals),
            Leg("A", "Y", 1, decimals: legDecimals),
            Leg("A", "Z", (decimal)sum - 2, decimals: legDecimals),
        };
        var result = Resolve([], legs, [Parent(total, parentDecimals)]);

        if (accepted)
            Assert.Equal((decimal)sum, Assert.Single(Assert.Single(result.Schemes).Members).Value);
        else
        {
            Assert.Empty(result.Schemes);
            Assert.Equal(legs.Length, result.CrossCutDiagnostics.Count);
            Assert.All(
                result.CrossCutDiagnostics,
                item => Assert.Equal(NoCompleteCover, item.Reason)
            );
        }
    }

    [Theory]
    [InlineData(1999, false)]
    [InlineData(2000, true)]
    public void ResolveWithDerivations_ManyFinePrecisionLegs_CompareExactCombinedAllowance(
        int count,
        bool accepted
    )
    {
        var cuts = Enumerable
            .Range(0, count)
            .Select(i =>
                Leg("A", $"P{i}", i == 0 ? 1.0000000000000000000000000001m : 0m, decimals: 31)
            )
            .ToArray();

        var result = Resolve([], cuts, [Parent(1m)]);

        if (accepted)
        {
            var member = Assert.Single(Assert.Single(result.Schemes).Members);
            Assert.Equal(count, member.CrossCuts.Count);
        }
        else
            Assert.Empty(result.Schemes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveWithDerivations_UnrepresentableMemberSum_ReportsExactValueError(
        bool aboveMaximum
    )
    {
        var a = Leg("A", "X", aboveMaximum ? decimal.MaxValue : decimal.MaxValue - 1);
        var b = Leg("A", "Y", 0.1m);

        var result = Resolve([], [a, b], [Parent(decimal.MaxValue)]);

        Assert.Empty(result.Schemes);
        Assert.All(
            result.CrossCutDiagnostics,
            item => Assert.Equal(UnrepresentableDerivedValue, item.Reason)
        );
    }

    [Theory]
    [InlineData(32, 1, 32, MemberLimitExceeded)]
    [InlineData(16, 1, 8, SubsetSearchExhausted)]
    [InlineData(15, 1, 2, CoverSearchExhausted)]
    [InlineData(4097, 0, 1, SourceLegLimitExceeded)]
    public void ResolveWithDerivations_SearchLimit_BlocksAnUnprovenPartnerChoice(
        int count,
        int value,
        int total,
        RevenueResolutionReason reason
    )
    {
        var large = Enumerable
            .Range(0, count)
            .Select(i => count > 32 ? Leg("A", $"P{i}", value) : Leg($"M{i}", "X", value))
            .ToArray();
        var competing = Leg("B", "Z", total, Geography);
        var result = Resolve([], [.. large, competing], [Parent(total)]);

        Assert.Empty(result.Schemes);
        Assert.Equal(count + 1, result.CrossCutDiagnostics.Count);
        Assert.All(result.CrossCutDiagnostics, item => Assert.Equal(reason, item.Reason));
    }

    [Fact]
    public void ResolveWithDerivations_ConflictingSupplementalLinks_PreserveCompleteDirectResult()
    {
        var direct = Row("A", 100);
        var parent = Parent();
        parent = parent with { Fact = parent.Fact with { DocumentId = "document-1" } };
        var cut = Leg("B", "X", 100);
        cut = cut with { Fact = cut.Fact with { DocumentId = "document-2" } };
        var corroborating = Leg("B", "Y", 100);
        corroborating = corroborating with
        {
            Fact = corroborating.Fact with { DocumentId = "document-1" },
        };

        var result = Resolve([direct], [cut, corroborating], [parent]);

        var scheme = Assert.Single(result.Schemes);
        Assert.Same(direct, Assert.Single(scheme.Members).Direct);
        Assert.Same(parent, Assert.Single(scheme.Parents));
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
        Assert.Equal(2, result.CrossCutDiagnostics.Count);
        Assert.Contains(new(cut, ConflictingFilingIdentity), result.CrossCutDiagnostics);
        Assert.Contains(new(corroborating, ConflictingFilingIdentity), result.CrossCutDiagnostics);
    }

    [Fact]
    public void ResolveWithDerivations_NewLinkToInvalidDirectSibling_PreservesCompleteDirectResult()
    {
        var direct = Row("A", 100);
        var invalid = Row("B", 50);
        invalid = invalid with
        {
            Fact = invalid.Fact with { AccessionNumber = " ", DocumentId = "document-1" },
        };
        var cut = Leg("B", "X", 50);
        cut = cut with { Fact = cut.Fact with { DocumentId = "document-1" } };

        var result = Resolve([direct, invalid], [cut], [Parent()]);

        Assert.Same(direct, Assert.Single(Assert.Single(result.Schemes).Members).Direct);
        Assert.Equal(new(invalid, InvalidFilingIdentity), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(new(cut, SuppressedByDirect), Assert.Single(result.CrossCutDiagnostics));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveWithDerivations_LinkedDirectMembers_RejectDuplicates(bool bothHadCovers)
    {
        var first = Row("A", 100);
        var second = Row("A", bothHadCovers ? 100 : 95);
        second = second with
        {
            Fact = second.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var parent = Parent();
        var linked = parent with
        {
            Fact = parent.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var unrelated = Row("B", 100);
        unrelated = unrelated with { Fact = unrelated.Fact with { AccessionNumber = "filing-2" } };
        var unrelatedParent = parent with
        {
            Fact = parent.Fact with { AccessionNumber = "filing-2" },
        };
        var link = Leg("A", "X", 100);
        link = link with { Fact = link.Fact with { DocumentId = "document-1" } };
        var direct = new[] { first, second, unrelated };
        var parents = bothHadCovers
            ? new[] { parent, linked, unrelatedParent }
            : new[] { parent, unrelatedParent };

        var result = Resolve(direct, [link], parents);

        var scheme = Assert.Single(result.Schemes);
        Assert.Same(unrelated, Assert.Single(scheme.Members).Direct);
        Assert.Same(unrelatedParent, Assert.Single(scheme.Parents));
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.Contains(new(first, DuplicateMember), result.DirectDiagnostics);
        Assert.Contains(new(second, DuplicateMember), result.DirectDiagnostics);
        Assert.Equal(new(link, DuplicateMember), Assert.Single(result.CrossCutDiagnostics));
        Assert.Equal(parents.Length - 1, result.ParentDiagnostics.Count);
        Assert.Contains(new(parent, UnusedParent), result.ParentDiagnostics);
        if (bothHadCovers)
            Assert.Contains(new(linked, UnusedParent), result.ParentDiagnostics);
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve(direct.Reverse(), [link], parents.Reverse()))
        );
    }

    [Theory]
    [InlineData(90, int.MaxValue)]
    [InlineData(100, 0)]
    public void ResolveWithDerivations_LinkedParents_RejectConflictingValueOrPrecision(
        int linkedValue,
        int linkedDecimals
    )
    {
        var direct = Row("A", 100);
        var parent = Parent();
        var linked = Parent(linkedValue, linkedDecimals);
        linked = linked with
        {
            Fact = linked.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var link = Leg("B", "X", 100);
        link = link with { Fact = link.Fact with { DocumentId = "document-1" } };

        var result = Resolve([direct], [link], [parent, linked]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(direct, ConflictingParents), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(new(link, ConflictingParents), Assert.Single(result.CrossCutDiagnostics));
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.Contains(new(parent, ConflictingParents), result.ParentDiagnostics);
        Assert.Contains(new(linked, ConflictingParents), result.ParentDiagnostics);
        Assert.Equal(
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(Resolve([direct], [link], [linked, parent]))
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveWithDerivations_LinkedParents_ContributeAllAgreeingOccurrences(
        bool bothHadCovers
    )
    {
        var direct = Row("A", 100);
        var parent = Parent();
        var linked = parent with
        {
            Fact = parent.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var link = Leg("A", "X", 95);
        link = link with { Fact = link.Fact with { DocumentId = "document-1" } };
        var separate = Row("B", 100);
        separate = separate with
        {
            Fact = separate.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var observations = bothHadCovers ? new[] { direct, separate } : new[] { direct };

        var result = Resolve(observations, [link], [parent, linked, linked]);

        Assert.Equal(observations, result.Schemes.Select(s => Assert.Single(s.Members).Direct));
        Assert.All(result.Schemes, s => Assert.Equal(new[] { linked, linked, parent }, s.Parents));
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
        Assert.Equal(new(link, SuppressedByDirect), Assert.Single(result.CrossCutDiagnostics));
        var reordered = Resolve(observations.Reverse(), [link], [linked, parent, linked]);
        Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(reordered));
    }

    [Fact]
    public void ResolveWithDerivations_SameDayLinkedFilings_PreserveOccurrencesUnderPermutation()
    {
        var parent = Parent();
        var other = parent with { Fact = parent.Fact with { AccessionNumber = "filing-2" } };
        var unused = parent with { Fact = parent.Fact with { AccessionNumber = "filing-3" } };
        var a = Row("A", 60);
        a = a with { Fact = a.Fact with { AccessionNumber = null, DocumentId = "document-1" } };
        var b = Leg("B", "X", 40);
        b = b with { Fact = b.Fact with { DocumentId = "document-1" } };
        var second = Leg("A", "X", 100);
        second = second with { Fact = second.Fact with { AccessionNumber = "filing-2" } };
        var suppressed = Leg("A", "Y", 1);
        var malformed = Leg("A", "Z", 5, Geography) with { DimensionIndexA = 1 };
        var cuts = new[] { b, second, malformed, malformed, suppressed };
        var parents = new[] { parent, other, parent, unused };

        var result = Resolve([a], cuts, parents);

        Assert.Collection(
            result.Schemes,
            first =>
            {
                Assert.Same(a, first.Members[0].Direct);
                Assert.Same(b, Assert.Single(first.Members[1].CrossCuts));
                Assert.Equal(new[] { parent, parent }, first.Parents);
            },
            secondFiling =>
            {
                Assert.Same(second, Assert.Single(Assert.Single(secondFiling.Members).CrossCuts));
                Assert.Same(other, Assert.Single(secondFiling.Parents));
            }
        );
        Assert.Equal(new(unused, UnusedParent), Assert.Single(result.ParentDiagnostics));
        Assert.Equal(3, result.CrossCutDiagnostics.Count);
        Assert.Equal(2, result.CrossCutDiagnostics.Count(d => d.Evidence == malformed));
        Assert.Contains(new(suppressed, SuppressedByDirect), result.CrossCutDiagnostics);
        Assert.Empty(result.DirectDiagnostics);

        var expected = JsonSerializer.Serialize(result);
        var random = new Random(429);
        Assert.Equal(
            expected,
            JsonSerializer.Serialize(Resolve([a], cuts.Reverse(), parents.Reverse()))
        );
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(
                expected,
                JsonSerializer.Serialize(
                    Resolve(
                        [a],
                        cuts.OrderBy(_ => random.Next()),
                        parents.OrderBy(_ => random.Next())
                    )
                )
            );
        }
    }

    private static RevenueAxisResolution Resolve(
        IEnumerable<DimensionalRevenueEvidence> direct,
        IEnumerable<CrossCutRevenueEvidence> cuts,
        IEnumerable<RevenueParentEvidence> parents
    ) => RevenueBreakdownResolver.ResolveWithDerivations(Segment, direct, cuts, parents);

    private static DimensionalRevenueEvidence Row(string member, decimal value) =>
        new(Fact(member, value, int.MaxValue, Dim(Segment, member)));

    private static CrossCutRevenueEvidence Leg(
        string member,
        string partnerMember,
        decimal value,
        string partnerAxis = Product,
        int decimals = int.MaxValue
    ) =>
        new(
            Fact(
                $"{member}-{partnerMember}",
                value,
                decimals,
                Dim(Segment, member),
                Dim(partnerAxis, partnerMember)
            )
        );

    private static RevenueParentEvidence Parent(
        decimal value = 100m,
        int decimals = int.MaxValue
    ) => new(Fact("total", value, decimals), RevenueParentScope.Consolidated);

    private static ParsedXbrlDimension Dim(string axis, string member) =>
        new() { Axis = axis, Member = $"example:{member}" };

    private static RevenueFactEvidence Fact(
        string id,
        decimal value,
        int decimals,
        params ParsedXbrlDimension[] dimensions
    ) =>
        new(
            id,
            "example-issuer",
            "example:Revenue",
            RevenueBreakdownMeasure.Revenue,
            dimensions,
            "USD",
            value,
            End,
            Filed,
            AccessionNumber: "filing-1",
            ConceptNamespace: "https://example.com/taxonomy",
            PeriodStart: Start,
            Decimals: decimals
        );
}
